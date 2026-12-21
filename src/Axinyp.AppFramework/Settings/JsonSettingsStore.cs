using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Axinyp.AppFramework.Settings;

/// <summary>线程安全的单文件 JSON 偏好存储；以临时文件替换避免半写入损坏。</summary>
internal sealed class JsonSettingsStore(SettingsStoreOptions options, IEnumerable<ISettingsMigration> migrations,
    ILogger<JsonSettingsStore>? logger = null) : ISettingsStore
{
    private static readonly EventId SettingsLoadFailed = new(1060, nameof(SettingsLoadFailed));
    private static readonly EventId SettingsQuarantineFailed = new(1061, nameof(SettingsQuarantineFailed));

    private static readonly string[] ForbiddenSegments = ["secret", "password", "passwd", "pwd", "token", "jwt", "cookie", "apikey", "api-key", "credential", "privatekey", "private-key"];
    private readonly ILogger _logger = logger ?? NullLogger<JsonSettingsStore>.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private volatile bool _loaded;
    private readonly int _version = options.SchemaVersion > 0 ? options.SchemaVersion
        : throw new ArgumentOutOfRangeException(nameof(options), "设置版本必须为正数。");

    public async ValueTask<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
    {
        ValidateKey(key); await EnsureLoadedAsync(cancellationToken, writing: false).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _values.TryGetValue(key, out var value)
                ? value.Deserialize<T>() ?? defaultValue
                : defaultValue;
        }
        catch (JsonException) { return defaultValue; }
        finally { _gate.Release(); }
    }

    public async ValueTask SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        ValidateKey(key); await EnsureLoadedAsync(cancellationToken, writing: true).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 先提交内存再落盘会在保存失败时留下「从未持久化的值」，
            // 并被下一次任意键的成功保存顺带写入；因此失败时回滚内存，保持内存与磁盘一致。
            var hadPrevious = _values.TryGetValue(key, out var previous);
            _values[key] = JsonSerializer.SerializeToElement(value);
            try
            {
                await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (hadPrevious) _values[key] = previous;
                else _values.Remove(key);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ValidateKey(key); await EnsureLoadedAsync(cancellationToken, writing: true).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_values.TryGetValue(key, out var previous)) return false;
            _values.Remove(key);
            try
            {
                await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _values[key] = previous;
                throw;
            }
            return true;
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken, bool writing)
    {
        if (_loaded) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            var path = options.GetFilePath();
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var version = 1;
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
                if (root.TryGetProperty("schemaVersion", out var schema) &&
                    (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out version) || version < 1))
                    throw new InvalidDataException("无效的设置文件版本。");
                if (version > _version) throw new InvalidDataException("设置文件来自更高版本，拒绝降级覆盖。");
                if (!root.TryGetProperty("values", out var items) || items.ValueKind != JsonValueKind.Object)
                    throw new JsonException();
                foreach (var item in items.EnumerateObject()) values[item.Name] = item.Value.Clone();
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // File.Exists 也会为无权限或目录冲突返回 false。只有明确缺失才可初始化为空。
                _loaded = true;
                return;
            }
            catch (JsonException)
            {
                QuarantineCorruptFile(path);
                _loaded = true;
                return;
            }
            catch (Exception exception) when (!writing && exception is IOException or UnauthorizedAccessException)
            {
                // 暂时读不到时允许读取默认值，但不能把空数据标为已加载并覆盖原文件。
                _logger.LogWarning(SettingsLoadFailed, exception, "无法读取设置文件，暂用默认值，下次访问重试。");
                return;
            }

            // 仅在完整升级链验证、执行和原子替换全部成功后才发布内存状态。
            if (version < _version)
            {
                var steps = migrations.ToDictionary(step => step.FromVersion);
                for (var next = version; next < _version; next++)
                    if (!steps.ContainsKey(next)) throw new InvalidOperationException($"缺少从版本 {next} 开始的设置迁移。");
                while (version < _version)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    steps[version++].Migrate(values);
                }
                foreach (var key in values.Keys) ValidateKey(key);
                await SaveLockedAsync(cancellationToken, values).ConfigureAwait(false);
            }
            foreach (var pair in values) _values.Add(pair.Key, pair.Value);
            _loaded = true;
        }
        finally { _gate.Release(); }
    }

    private void QuarantineCorruptFile(string path)
    {
        try
        {
            File.Move(path, $"{path}.bad.{DateTime.UtcNow:yyyyMMddHHmmss}", overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(SettingsQuarantineFailed, exception, "隔离损坏的设置文件失败，已忽略其内容。");
        }
    }

    private async Task SaveLockedAsync(CancellationToken cancellationToken, Dictionary<string, JsonElement>? upgraded = null)
    {
        var path = options.GetFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // GUID 临时名避免多进程共用固定 .tmp 冲突；WriteThrough 确保 rename 前数据真正落盘，
        // 否则断电仍可能留下空文件——这正是原子替换要防的事。
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = _version, values = upgraded ?? _values });
        try
        {
            await using (var stream = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await ReplaceFileAsync(tempPath, path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    internal static async Task ReplaceFileAsync(string tempPath, string path, CancellationToken cancellationToken)
    {
        // Windows 上目标文件被短暂独占时，覆盖式重命名会报访问被拒绝。
        // 只重试最后的原子替换，不重写内容；持续失败原样上抛，由调用方回滚并清理临时文件。
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, path, overwrite: true);
                return;
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && retry < 3 && File.Exists(path))
            {
                await Task.Delay(25 << retry, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '_' or '-')))
            throw new ArgumentException("设置键必须为不超过 128 个字符的字母、数字、点、下划线或连字符。", nameof(key));
        if (ForbiddenSegments.Any(segment => key.Contains(segment, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("ISettingsStore 仅用于用户偏好，禁止保存凭据或敏感值。", nameof(key));
    }
}
