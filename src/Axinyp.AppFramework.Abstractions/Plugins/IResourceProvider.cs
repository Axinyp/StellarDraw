using System.Diagnostics.CodeAnalysis;

namespace Axinyp.AppFramework.Abstractions.Plugins;

/// <summary>
/// 启动期插件资源的受信任访问入口：按清单声明的稳定 key 返回插件目录内资源的 URI 或只读流，
/// 调用方不感知物理路径；插件句柄清理开始后不再提供新的访问。
/// 插件在进程内属于受信任代码，本接口只收敛宿主侧取值方式，不构成安全沙箱。
/// </summary>
/// <remarks>
/// 这是一个查询快照式的入口：<see cref="Keys"/> 来自清单，不表示文件此刻仍可打开；
/// 已交付的 URI 与流不会因后续清理被撤销，流始终由调用方释放。
/// 路径校验为发现阶段的词法检查并拒绝重解析点（符号链接/目录联接），不覆盖校验后发生的文件系统变更。
/// </remarks>
public interface IResourceProvider
{
    /// <summary>
    /// 清单声明的逻辑资源 key 集合；查找时不区分大小写。
    /// </summary>
    IReadOnlyCollection<string> Keys { get; }

    /// <summary>
    /// 尝试把逻辑 key 解析为受信任的本地文件 URI；空白 key、未声明 key 或插件句柄已开始清理时返回 false。
    /// 返回的 URI 不保证目标文件此刻仍存在。
    /// </summary>
    bool TryGetUri(string key, [NotNullWhen(true)] out Uri? uri);

    /// <summary>
    /// 尝试打开资源的只读流；每次调用返回独立流，由调用方负责释放。
    /// 空白 key、未声明 key、文件不可访问（删除、占用、权限不足）或插件句柄已开始清理时返回 false。
    /// </summary>
    bool TryOpenRead(string key, [NotNullWhen(true)] out Stream? stream);
}
