namespace Axinyp.AppFramework.Internal;

/// <summary>
/// 记录框架启动阶段（Initialize/StartupTask/Start）的失败归因，供插件状态机区分
/// 「框架阶段失败」与「宿主级失败」；只在进程内使用，不进入公共 API。
/// </summary>
internal sealed class FrameworkStartupResult
{
    private int _failed;
    private string? _stage;
    private string? _exceptionType;

    public bool Failed => Volatile.Read(ref _failed) != 0;

    public string? Stage => Volatile.Read(ref _stage);

    public string? ExceptionType => Volatile.Read(ref _exceptionType);

    public void RecordFailure(string stage, string exceptionType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentException.ThrowIfNullOrWhiteSpace(exceptionType);

        Volatile.Write(ref _exceptionType, exceptionType);
        Volatile.Write(ref _stage, stage);
        Volatile.Write(ref _failed, 1);
    }
}
