using Axinyp.AppFramework.Abstractions.Diagnostics;

namespace Axinyp.AppFramework.Internal;

/// <summary>启动编排只有一个写入方。整条记录一次发布，避免采集到不同阶段的计数和失败信息。</summary>
internal sealed class FrameworkStartupResult
{
    private FrameworkStartupSnapshot _snapshot = new("Pending", 0, null);

    internal FrameworkStartupSnapshot Snapshot => Volatile.Read(ref _snapshot);

    internal void Begin() => Volatile.Write(ref _snapshot, new("Initialize", 0, null));

    internal void Enter(string stage) => Volatile.Write(ref _snapshot, Snapshot with { Stage = stage });

    internal void TaskCompleted()
    {
        var current = Snapshot;
        Volatile.Write(ref _snapshot, current with { CompletedTaskCount = current.CompletedTaskCount + 1 });
    }

    internal void RecordFailure(string exceptionType)
        => Volatile.Write(ref _snapshot, Snapshot with { ExceptionType = exceptionType });
}
