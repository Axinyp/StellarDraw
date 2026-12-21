namespace Axinyp.AppFramework.Abstractions.Settings;

/// <summary>
/// 本地 JSON 偏好存储选项。
/// 默认应用名改为中性名称，避免将业务产品名泄漏到通用框架消费者目录结构中。
/// </summary>
public sealed class SettingsStoreOptions
{
    /// <summary>目标文件版本，默认 1。升级已存在的旧文件需要连续的 ISettingsMigration。</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// 应用名；默认用于拼接 LocalApplicationData 下的设置目录。
    /// </summary>
    public string ApplicationName { get; set; } = "Axinyp.AppFramework.App";

    /// <summary>
    /// 显式指定设置目录；为 null 时回退到基于 <see cref="ApplicationName"/> 的默认目录。
    /// </summary>
    public string? DirectoryPath { get; set; }

    /// <summary>
    /// 设置文件名。
    /// </summary>
    public string FileName { get; set; } = "settings.json";

    /// <summary>
    /// 解析当前配置对应的设置文件完整路径。
    /// </summary>
    public string GetFilePath()
    {
        if (DirectoryPath is not null) return Path.Combine(DirectoryPath, FileName);

        // 首次启动时 XDG_DATA_HOME 可能尚未创建。只解析路径，实际创建交给写入操作。
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(data))
            throw new InvalidOperationException("无法确定本地应用数据目录，请显式指定 DirectoryPath。");
        return Path.Combine(data, ApplicationName, FileName);
    }
}
