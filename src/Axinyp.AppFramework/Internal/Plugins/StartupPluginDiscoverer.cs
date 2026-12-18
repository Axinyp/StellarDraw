using System.Reflection;
using System.Text.Json;
using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>启动期插件发现器：先验证清单和依赖，再隔离加载每个插件程序集。</summary>
internal static class StartupPluginDiscoverer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        // 完全同名的重复属性在字典里会被静默覆盖；资源 key 唯一性要求必须让这种清单显式失败。
        AllowDuplicateProperties = false,
    };

    // schema v1 的顶层字段白名单：拼写错误的扩展字段不得被静默忽略。
    private static readonly HashSet<string> AllowedTopLevelFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "Version", "EntryAssembly", "Dependencies", "Resources",
        "SchemaVersion", "Runtime", "ProtocolVersion", "Required",
    };

    public static (PluginCatalog Catalog, StartupPluginRuntime Runtime, IReadOnlyList<StartupPluginDiagnostic> Diagnostics)
        Discover(PluginDiscoveryOptions options)
    {
        var diagnostics = new List<StartupPluginDiagnostic>();
        var candidates = ReadCandidates(options.PluginDirectories, diagnostics);
        var failures = new List<PluginLoadFailure>();
        var valid = candidates.Where(candidate => candidate.Manifest is not null).ToList();
        failures.AddRange(candidates.Where(candidate => candidate.Failure is not null).Select(candidate => candidate.Failure!));

        RemoveDuplicateIds(valid, failures);
        var ordered = SortValidCandidates(valid, failures);
        var handles = new List<StartupPluginLoadHandle>();

        foreach (var candidate in ordered)
        {
            var failedDependency = candidate.Manifest!.Dependencies.FirstOrDefault(dependency =>
                failures.Any(failure => string.Equals(failure.Id, dependency, StringComparison.OrdinalIgnoreCase)));
            if (failedDependency is not null)
            {
                failures.Add(CreateFailure(candidate.Directory, candidate.Manifest.Id,
                    PluginLoadFailureKind.DependencyFailed, "插件的依赖项未能成功加载。",
                    entryAssembly: candidate.Manifest.EntryAssembly, dependencyId: failedDependency,
                    required: candidate.Required));
                continue;
            }

            try { handles.Add(Load(candidate, options.AdditionalSharedAssemblies)); }
            catch (Exception exception)
            {
                var failure = DescribeLoadFailure(candidate, exception);
                failures.Add(failure);
                diagnostics.Add(new StartupPluginDiagnostic(failure, exception));
            }
        }

        var descriptors = handles.Select(handle => handle.Descriptor).ToList();
        return (
            new PluginCatalog(descriptors, failures),
            new StartupPluginRuntime(handles),
            diagnostics);
    }

    /// <summary>
    /// 运行期沿用启动期清单校验。对同一份已解析清单先执行宿主准入检查，再创建 ALC 和模块实例。
    /// </summary>
    public static (StartupPluginLoadHandle? Handle, PluginOperationResult? Failure) LoadSingle(
        string directory,
        PluginDiscoveryOptions options,
        Func<PluginManifest, PluginOperationResult?> validate)
    {
        var candidate = ReadCandidate(directory, []);
        if (candidate.Failure is not null)
            return (null, Failure(candidate.Failure));

        var rejection = validate(candidate.Manifest!);
        if (rejection is not null) return (null, rejection);

        try { return (Load(candidate, options.AdditionalSharedAssemblies), null); }
        catch (Exception exception) { return (null, Failure(DescribeLoadFailure(candidate, exception))); }

        static PluginOperationResult Failure(PluginLoadFailure failure)
            => new(failure.Id, false, null, "manifest", failure.Metadata?.ExceptionType, failure.Message);
    }

    private static PluginLoadFailure DescribeLoadFailure(Candidate candidate, Exception exception)
    {
        var (kind, message) = exception switch
        {
            PluginEntryAssemblyMissingException => (PluginLoadFailureKind.EntryAssemblyMissing, "插件入口程序集无法加载。"),
            PluginModuleDiscoveryException => (PluginLoadFailureKind.ModuleDiscoveryFailed, "无法在入口程序集中发现 IModule 实现。"),
            PluginModuleActivationException => (PluginLoadFailureKind.ModuleActivationFailed, "插件模块实例化失败。"),
            _ => (PluginLoadFailureKind.AssemblyLoadFailed, "插件入口程序集无法加载。"),
        };
        return CreateFailure(candidate.Directory, candidate.Manifest!.Id, kind,
            message, candidate.Manifest.EntryAssembly, exception: exception, required: candidate.Required);
    }

    private static List<Candidate> ReadCandidates(
        IEnumerable<string> roots,
        ICollection<StartupPluginDiagnostic> diagnostics)
    {
        var result = new List<Candidate>();
        foreach (var root in roots.Where(Directory.Exists).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                result.Add(ReadCandidate(directory, diagnostics));
        }
        return result;
    }

    private static Candidate ReadCandidate(string directory, ICollection<StartupPluginDiagnostic> diagnostics)
    {
        var manifestPath = Path.Combine(directory, "plugin.json");
        if (!File.Exists(manifestPath))
            return Candidate.Fail(directory, PluginLoadFailureKind.ManifestMissing, "未找到 plugin.json。");

        var required = true;
        try
        {
            var text = File.ReadAllText(manifestPath);
            using (var document = JsonDocument.Parse(text))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid, "plugin.json 顶层必须是 JSON 对象。");

                // 清单解析失败时仍尽量尊重显式声明的 required=false：其余字段无效但失败可跳过。
                required = ReadRequiredFlag(document.RootElement);

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!AllowedTopLevelFields.Contains(property.Name))
                        return Candidate.Fail(directory, PluginLoadFailureKind.ManifestUnsupported,
                            $"plugin.json 包含未知顶层字段 '{property.Name}'。", required: required);
                }

                // schema 必须在按 v1 强类型反序列化之前判定：未来 schema 可能改变既有字段结构，
                // 先绑定 v1 模型会把「未知 schema」误报成 ManifestInvalid。
                if (ReadSchemaVersion(document.RootElement) is { } schemaVersion && schemaVersion != 1)
                    return Candidate.Fail(directory, PluginLoadFailureKind.ManifestUnsupported,
                        $"不支持 schemaVersion {schemaVersion}。", required: required);
            }

            var manifest = JsonSerializer.Deserialize<PluginManifest>(text, JsonOptions);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id) || string.IsNullOrWhiteSpace(manifest.Version)
                || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "plugin.json 缺少 Id、Version 或 EntryAssembly。", required: required);
            required = manifest.Required;
            if (string.IsNullOrWhiteSpace(manifest.Runtime))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "runtime 不能为空。", manifest.Id, manifest.EntryAssembly, required);
            if (!string.Equals(manifest.Runtime.Trim(), PluginManifest.DotNetInProcessRuntime, StringComparison.OrdinalIgnoreCase))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestUnsupported,
                    $"runtime 必须是 {PluginManifest.DotNetInProcessRuntime}。", manifest.Id, manifest.EntryAssembly, required);
            if (manifest.ProtocolVersion is { } protocolVersion && protocolVersion < 1)
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "protocolVersion 必须是正整数。", manifest.Id, manifest.EntryAssembly, required);
            if (Path.IsPathRooted(manifest.EntryAssembly) || manifest.EntryAssembly.Contains("..")
                || !string.Equals(Path.GetExtension(manifest.EntryAssembly), ".dll", StringComparison.OrdinalIgnoreCase))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "EntryAssembly 必须是插件目录内的 .dll 文件。", manifest.Id, manifest.EntryAssembly, required);

            var assemblyPath = Path.GetFullPath(Path.Combine(directory, manifest.EntryAssembly));
            var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            if (!assemblyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "EntryAssembly 越出了插件目录。", manifest.Id, manifest.EntryAssembly, required);
            if (manifest.Dependencies is null || manifest.Dependencies.Any(string.IsNullOrWhiteSpace)
                || manifest.Dependencies.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid,
                    "Dependencies 包含空值或自依赖。", manifest.Id, manifest.EntryAssembly, required);

            if (!TryReadResources(directory, manifest, out var resources, out var resourceError))
                return Candidate.Fail(directory, PluginLoadFailureKind.ManifestInvalid, resourceError!,
                    manifest.Id, manifest.EntryAssembly, required);

            return new Candidate(directory, assemblyPath, manifest, null, resources, required);
        }
        catch (JsonException exception)
        {
            // JsonReaderException 等派生类型是实现细节：公共诊断统一归到 JsonException，原始异常保留为内部异常。
            var normalized = new JsonException("plugin.json 格式无效。", exception);
            var failure = CreateFailure(directory, null, PluginLoadFailureKind.ManifestInvalid,
                "plugin.json 格式无效。", exception: normalized, required: required);
            diagnostics.Add(new StartupPluginDiagnostic(failure, normalized));
            return new Candidate(directory, "", null, failure,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), required);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 合法 JSON 里仍可能带非法路径字符；只拒绝该插件，不能让异常中断其余插件的发现。
            var failure = CreateFailure(directory, null, PluginLoadFailureKind.ManifestInvalid,
                "plugin.json 包含非法的文件路径。", exception: exception, required: required);
            diagnostics.Add(new StartupPluginDiagnostic(failure, exception));
            return new Candidate(directory, "", null, failure,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), required);
        }
    }

    private static bool ReadRequiredFlag(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "required", StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind != JsonValueKind.False;
        }

        return true;
    }

    private static int? ReadSchemaVersion(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            // 非整数或类型错误的 schemaVersion 交由强类型反序列化判为 ManifestInvalid；
            // 这里只负责识别「结构可读但版本不受支持」。
            if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out var version))
                return version;
        }

        return null;
    }

    private static bool TryReadResources(
        string directory,
        PluginManifest manifest,
        out IReadOnlyDictionary<string, string> resources,
        out string? error)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        resources = resolved;
        error = null;
        // JSON 显式 null 会绕过属性初始值：按「未声明」处理，避免发现流程抛出非 JsonException。
        if (manifest.Resources is null || manifest.Resources.Count == 0) return true;

        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        foreach (var (key, relativePath) in manifest.Resources)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(relativePath))
            {
                error = "Resources 包含空 key 或空路径。";
                return false;
            }

            if (resolved.ContainsKey(key))
            {
                error = $"Resources 的 key '{key}' 重复（不区分大小写）。";
                return false;
            }

            if (!TryResolveResource(directory, root, key, relativePath, out var path, out error))
                return false;

            resolved[key] = path;
        }

        return true;
    }

    private static bool TryResolveResource(
        string directory,
        string root,
        string key,
        string relativePath,
        out string path,
        out string? error)
    {
        error = null;
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(".."))
        {
            path = string.Empty;
            error = $"Resources 的路径 '{key}' 必须位于插件目录内。";
            return false;
        }

        if (!TryResolveResourcePath(directory, relativePath, out path))
        {
            error = $"Resources 的路径 '{key}' 无效。";
            return false;
        }

        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Resources 的路径 '{key}' 越出了插件目录。";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"Resources 声明的资源文件 '{key}' 不存在。";
            return false;
        }

        switch (VerifyNoReparsePoint(directory, path))
        {
            // 词法路径在目录内不代表物理归属：符号链接或目录联接可能把读取引到目录外。
            case PathVerification.ReparsePoint:
                error = $"Resources 的路径 '{key}' 不能经过符号链接或目录联接。";
                return false;
            // 「无法验证」不能当作「验证通过」：按清单非法拒绝，避免把不确定的归属交给运行时。
            case PathVerification.Unverifiable:
                error = $"Resources 的路径 '{key}' 无法验证归属。";
                return false;
        }

        return true;
    }

    private static bool TryResolveResourcePath(string directory, string relativePath, out string path)
    {
        try
        {
            path = Path.GetFullPath(Path.Combine(directory, relativePath));
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            path = string.Empty;
            return false;
        }
    }

    private enum PathVerification
    {
        Clear,
        ReparsePoint,
        Unverifiable,
    }

    private static PathVerification VerifyNoReparsePoint(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        var current = directory;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return PathVerification.ReparsePoint;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or System.Security.SecurityException)
            {
                // 校验期间被删除或属性不可读：结论不可信，交由调用方拒绝该插件而非静默放行。
                return PathVerification.Unverifiable;
            }
        }

        return PathVerification.Clear;
    }

    private static void RemoveDuplicateIds(List<Candidate> candidates, List<PluginLoadFailure> failures)
    {
        // 同一物理目录被重叠的根目录重复扫到时只保留第一份：这是配置冗余而非 ID 冲突。
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        candidates.RemoveAll(candidate => !seenDirectories.Add(Path.GetFullPath(candidate.Directory)));

        // 真正不同目录声明同一 ID 属于无法自动仲裁的冲突：整组拒绝并逐一记录，避免静默偏袒任一方。
        foreach (var group in candidates.GroupBy(c => c.Manifest!.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var candidate in group)
                failures.Add(CreateFailure(candidate.Directory, candidate.Manifest!.Id,
                    PluginLoadFailureKind.DuplicatePluginId, "插件 Id 重复。", candidate.Manifest.EntryAssembly,
                    required: candidate.Required));
            candidates.RemoveAll(candidate => group.Contains(candidate));
        }
    }

    private static IReadOnlyList<Candidate> SortValidCandidates(List<Candidate> candidates, List<PluginLoadFailure> failures)
    {
        var byId = candidates.ToDictionary(candidate => candidate.Manifest!.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates.ToList())
        {
            var missing = candidate.Manifest!.Dependencies.FirstOrDefault(dependency => !byId.ContainsKey(dependency));
            if (missing is null) continue;
            failures.Add(CreateFailure(candidate.Directory, candidate.Manifest.Id,
                PluginLoadFailureKind.MissingDependency, $"缺少插件依赖 '{missing}'。",
                candidate.Manifest.EntryAssembly, missing, required: candidate.Required));
            candidates.Remove(candidate);
        }

        var result = new List<Candidate>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates.ToList()) Visit(candidate);
        return result;

        void Visit(Candidate candidate)
        {
            var id = candidate.Manifest!.Id;
            if (done.Contains(id)) return;
            if (!visiting.Add(id))
            {
                failures.Add(CreateFailure(candidate.Directory, id, PluginLoadFailureKind.DependencyCycle,
                    "检测到插件依赖循环。", candidate.Manifest.EntryAssembly, required: candidate.Required));
                return;
            }

            foreach (var dependency in candidate.Manifest.Dependencies)
                if (byId.TryGetValue(dependency, out var dependencyCandidate)) Visit(dependencyCandidate);
            visiting.Remove(id);
            done.Add(id);
            if (!failures.Any(failure => string.Equals(failure.Id, id, StringComparison.OrdinalIgnoreCase))) result.Add(candidate);
        }
    }

    private static StartupPluginLoadHandle Load(Candidate candidate, IEnumerable<Assembly> shared)
    {
        if (!File.Exists(candidate.AssemblyPath))
            throw new PluginEntryAssemblyMissingException("找不到入口程序集。");

        var context = new StartupPluginLoadContext(candidate.AssemblyPath, shared);
        try
        {
            var assembly = context.LoadFromAssemblyPath(candidate.AssemblyPath);

            Type[] exportedTypes;
            try
            {
                exportedTypes = assembly.GetExportedTypes();
            }
            catch (Exception exception)
            {
                throw new PluginModuleDiscoveryException("无法枚举入口程序集的导出类型。", exception);
            }

            var moduleTypes = exportedTypes
                .Where(type => !type.IsAbstract && typeof(IModule).IsAssignableFrom(type))
                .ToList();
            if (moduleTypes.Count == 0)
                throw new PluginModuleDiscoveryException("入口程序集没有公开 IModule 实现。");

            var modules = new List<IModule>(moduleTypes.Count);
            foreach (var type in moduleTypes)
            {
                try
                {
                    modules.Add((IModule)(Activator.CreateInstance(type)
                        ?? throw new InvalidOperationException($"无法创建模块 {type.FullName}。")));
                }
                catch (Exception exception) when (exception is not PluginModuleActivationException)
                {
                    throw new PluginModuleActivationException($"无法创建模块 {type.FullName}。", exception);
                }
            }

            var descriptor = new PluginDescriptor(candidate.Manifest!.Id, candidate.Manifest.Version, candidate.Directory,
                candidate.Manifest.EntryAssembly, candidate.Manifest.Dependencies.ToList().AsReadOnly(),
                modules.Select(module => module.GetType().FullName ?? module.GetType().Name).ToList().AsReadOnly())
            {
                Runtime = PluginManifest.DotNetInProcessRuntime,
                ProtocolVersion = candidate.Manifest.ProtocolVersion,
                Required = candidate.Manifest.Required,
            };
            var handle = new StartupPluginLoadHandle(descriptor, context, modules,
                new PluginLifecycleStateMachine(candidate.Manifest.Id));
            if (candidate.Resources.Count > 0)
                handle.AttachResourceProvider(new PluginResourceProvider(candidate.Resources, handle));
            return handle;
        }
        catch { context.Unload(); throw; }
    }

    private static PluginLoadFailure CreateFailure(
        string directory,
        string? id,
        PluginLoadFailureKind kind,
        string message,
        string? entryAssembly = null,
        string? dependencyId = null,
        Exception? exception = null,
        bool required = true)
        => new PluginLoadFailure(directory, id, kind, message)
        {
            Required = required,
            Metadata = new PluginLoadFailureMetadata(
                $"plugin.discovery.{kind}",
                PluginDiscoveryEventIds.DiscoveryFailure.Id,
                entryAssembly,
                dependencyId,
                exception?.GetType().FullName)
        };

    private sealed class PluginEntryAssemblyMissingException(string message) : InvalidOperationException(message);

    private sealed class PluginModuleDiscoveryException(string message, Exception? inner = null)
        : InvalidOperationException(message, inner);

    private sealed class PluginModuleActivationException(string message, Exception inner)
        : InvalidOperationException(message, inner);

    private sealed record Candidate(
        string Directory,
        string AssemblyPath,
        PluginManifest? Manifest,
        PluginLoadFailure? Failure,
        IReadOnlyDictionary<string, string> Resources,
        bool Required)
    {
        public static Candidate Fail(
            string directory,
            PluginLoadFailureKind kind,
            string message,
            string? id = null,
            string? entryAssembly = null,
            bool required = true)
            => new(directory, "", null, CreateFailure(directory, id, kind, message, entryAssembly, required: required),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), required);
    }
}
