using System.Diagnostics.CodeAnalysis;
using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 启动期插件的资源访问实现：key 只能解析为发现阶段校验过的插件目录内绝对路径，
/// 句柄开始清理后拒绝新的访问。
/// </summary>
internal sealed class PluginResourceProvider : IResourceProvider
{
    private readonly IReadOnlyDictionary<string, string> _resources;
    private readonly IReadOnlyCollection<string> _keys;
    private readonly StartupPluginLoadHandle _handle;

    public PluginResourceProvider(IReadOnlyDictionary<string, string> resources, StartupPluginLoadHandle handle)
    {
        _resources = resources;
        _keys = resources.Keys.ToList();
        _handle = handle;
    }

    public IReadOnlyCollection<string> Keys => _keys;

    public bool TryGetUri(string key, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (!_handle.ResourcesAccessible || !TryResolve(key, out var path)) return false;
        uri = new Uri(path);
        return true;
    }

    public bool TryOpenRead(string key, [NotNullWhen(true)] out Stream? stream)
    {
        stream = null;
        if (!_handle.ResourcesAccessible || !TryResolve(key, out var path)) return false;

        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            // 校验通过后文件被删除、独占占用或权限变化：按「不可用」处理，不向调用方抛出。
            stream = null;
            return false;
        }
    }

    private bool TryResolve(string key, out string path)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            path = string.Empty;
            return false;
        }

        return _resources.TryGetValue(key, out path!)
            && PluginPaths.VerifyFile(_handle.Descriptor.Directory, path) == PluginPaths.Verification.Clear
            && File.Exists(path);
    }
}
