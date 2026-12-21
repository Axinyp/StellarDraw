using System.Reflection;
using Axinyp.AppFramework.Internal.Plugins;

namespace Axinyp.AppFramework.Tests;

/// <summary>PR3 稳定性验收：运行时事件 ID 与名称唯一，且不与既有区间相交。</summary>
public sealed class PluginRuntimeEventIdsTests
{
    private static readonly Dictionary<int, string> ExpectedRuntimeIds = new()
    {
        // 名称使用字面量而非 nameof：重命名符号不得悄悄改写日志契约。
        [1041] = "PluginLoaded",
        [1042] = "PluginActivated",
        [1043] = "PluginStopRequested",
        [1044] = "PluginStopped",
        [1045] = "PluginDisposed",
        [1046] = "PluginUnloaded",
        [1047] = "PluginFaulted",
        [1048] = "PluginResidualReference",
        [1049] = "PluginUnloadCompleted"
    };

    // docs/plugin-lifecycle-state-machine.md §7 已核对占用的区间。
    private static readonly HashSet<int> ReservedIds =
        [1000, 1001, 1002, 1003, 1010, 1011, 1012, 1020, 1030, 1031, 1032, 1033, 1040, 1051, 1060, 1061];

    [Fact]
    public void RuntimeEventIds_MatchApprovedIdAndNameMapping()
    {
        var actual = ReadEventIds()
            .Where(entry => entry.DeclaringType == typeof(PluginRuntimeEventIds))
            .ToDictionary(entry => entry.EventId.Id, entry => entry.EventId.Name ?? string.Empty);

        Assert.Equal(ExpectedRuntimeIds.Count, actual.Count);
        foreach (var (id, name) in ExpectedRuntimeIds)
            Assert.Equal(name, actual[id]);
    }

    [Fact]
    public void RuntimeEventIds_DoNotIntersectReservedFrameworkIds()
    {
        var runtimeIds = ReadEventIds()
            .Where(entry => entry.DeclaringType == typeof(PluginRuntimeEventIds))
            .Select(entry => entry.EventId.Id)
            .ToHashSet();

        Assert.Empty(runtimeIds.Intersect(ReservedIds));
    }

    [Fact]
    public void AllFrameworkEventIds_AreUniqueByIdAndName()
    {
        var entries = ReadEventIds();

        var duplicateIds = entries
            .GroupBy(entry => entry.EventId.Id)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(entry => entry.Label))}")
            .ToList();
        Assert.Empty(duplicateIds);

        var duplicateNames = entries
            .GroupBy(entry => entry.EventId.Name ?? string.Empty, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(entry => entry.Label))}")
            .ToList();
        Assert.Empty(duplicateNames);
    }

    private static List<EventIdEntry> ReadEventIds()
    {
        // 只扫描 Axinyp.AppFramework 程序集；WPF 契约事件（WpfHostingEventIds，1100+）
        // 位于 Axinyp.AppFramework.Wpf，由该程序集自身的测试覆盖，不在此项目引用范围内。
        return typeof(PluginRuntimeEventIds).Assembly.GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(field => field.FieldType == typeof(EventId))
            .Select(field => new EventIdEntry(
                field.DeclaringType,
                (EventId)field.GetValue(null)!,
                $"{field.DeclaringType?.Name}.{field.Name}"))
            .ToList();
    }

    private sealed record EventIdEntry(Type? DeclaringType, EventId EventId, string Label);
}
