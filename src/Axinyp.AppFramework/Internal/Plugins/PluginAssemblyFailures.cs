using Axinyp.AppFramework.Abstractions.Plugins;

namespace Axinyp.AppFramework.Internal.Plugins;

/// <summary>
/// 插件装配阶段名称与必需插件失败聚合异常的统一文本。
/// 阶段口径：发现 / 清单装载 / 依赖 / 重复 ID / ConfigureServices 注册 / 服务容器构建。
/// </summary>
internal static class PluginAssemblyFailures
{
    public const string DiscoveryStage = "discovery";
    public const string ManifestStage = "manifest";
    public const string DependencyStage = "dependency";
    public const string DuplicateStage = "duplicate-id";
    public const string ConfigureServicesStage = "configure-services";
    public const string ContainerStage = "container";

    public static string StageFor(PluginLoadFailureKind kind) => kind switch
    {
        PluginLoadFailureKind.ManifestMissing
            or PluginLoadFailureKind.ManifestInvalid
            or PluginLoadFailureKind.ManifestUnsupported => ManifestStage,
        PluginLoadFailureKind.DuplicatePluginId => DuplicateStage,
        PluginLoadFailureKind.MissingDependency
            or PluginLoadFailureKind.DependencyCycle
            or PluginLoadFailureKind.DependencyFailed => DependencyStage,
        _ => DiscoveryStage,
    };

    public static string Describe(string pluginId, string stage, string exceptionType, string message)
        => $"插件 '{pluginId}' 在 {stage} 阶段装配失败（{exceptionType}）：{message}";

    public static AggregateException Required(string stage, PluginDescriptor descriptor, Exception exception)
    {
        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        return new AggregateException(
            "必需插件装配失败：" + Describe(descriptor.Id, stage, exceptionType, exception.Message),
            exception);
    }

    public static AggregateException Required(IReadOnlyList<PluginLoadFailure> failures)
    {
        var inners = failures.Select(failure =>
        {
            var pluginId = failure.Id ?? failure.Directory;
            var stage = StageFor(failure.Kind);
            var exceptionType = failure.Metadata?.ExceptionType ?? "无异常";
            return new InvalidOperationException(
                Describe(pluginId, stage, exceptionType, failure.Message));
        }).ToList();
        var details = string.Join(Environment.NewLine, inners.Select(inner => inner.Message));
        return new AggregateException("一个或多个必需插件装配失败：" + Environment.NewLine + details, inners);
    }
}
