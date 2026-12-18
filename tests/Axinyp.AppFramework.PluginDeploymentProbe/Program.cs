using Axinyp.AppFramework.Abstractions.Modules;
using Axinyp.AppFramework.Abstractions.Plugins;
using Axinyp.AppFramework.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: <plugin-directory> <probe-output>");
    return 2;
}

var pluginDirectory = Path.GetFullPath(args[0]);
var outputPath = Path.GetFullPath(args[1]);
Environment.SetEnvironmentVariable("AXINYP_DEPLOYMENT_PROBE_OUTPUT", outputPath);
if (File.Exists(outputPath)) File.Delete(outputPath);

var builder = Host.CreateApplicationBuilder();
// 发现器扫描的是根目录下的子目录，脚本把插件发布到 <out>/plugin。
builder.AddModularHosting().AddStartupPluginsFromDirectory(Path.GetDirectoryName(pluginDirectory)!);

using var host = builder.BuildModularHost();
await host.StartAsync();
await host.StopAsync();

if (!File.Exists(outputPath))
{
    var catalog = host.Services.GetService<IPluginCatalog>();
    if (catalog is not null)
    {
        foreach (var failure in catalog.Failures)
            Console.Error.WriteLine($"deployment-probe-failed: plugin {failure.Directory}: {failure.Kind} {failure.Message}");
    }

    Console.Error.WriteLine("deployment-probe-failed: plugin module did not run");
    return 1;
}

var actual = File.ReadAllLines(outputPath)
    .Select(line => line.Split('=', 2))
    .Where(parts => parts.Length == 2)
    .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

var failures = new List<string>();

void Expect(string key, string expected)
{
    if (!actual.TryGetValue(key, out var value))
    {
        failures.Add($"{key}: missing");
        return;
    }

    if (!string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))
        failures.Add($"{key}: {value} != {expected}");
}

// 共享契约必须解析到宿主已加载的实例，而不是发布包内的同名副本。
// Abstractions 不在共享框架里，插件包会带本地副本，因此它才是共享表真正生效的证据。
Expect("module", typeof(IModule).Assembly.Location);
Expect("logging", typeof(ILogger).Assembly.Location);
Expect("hosting", typeof(IHostEnvironment).Assembly.Location);
Expect("di", typeof(IServiceCollection).Assembly.Location);
Expect("configuration", typeof(IConfiguration).Assembly.Location);

// 私有依赖与入口程序集必须从插件目录解析（共享表只覆盖宿主契约）。
foreach (var key in new[] { "private", "entry" })
{
    if (!actual.TryGetValue(key, out var value))
        failures.Add($"{key}: missing");
    else if (!value.StartsWith(pluginDirectory, StringComparison.OrdinalIgnoreCase))
        failures.Add($"{key}: {value} 不在插件目录");
}

if (!actual.TryGetValue("private-value", out var privateValue) || privateValue != "plugin-deployment-private")
    failures.Add("private-value: 私有依赖未成功调用");

// 发布包必须真的携带本地程序集副本，否则本用例没有覆盖「共享表优先于目录解析」。
// .NET 11 起 Microsoft.Extensions.* 属于共享框架，不会被复制进插件包。
foreach (var fileName in new[]
{
    "Axinyp.AppFramework.Abstractions.dll",
    "PluginDeployment.Private.dll",
    "PluginDeployment.deps.json",
    "plugin.json"
})
{
    if (!File.Exists(Path.Combine(pluginDirectory, fileName)))
        failures.Add($"missing package file: {fileName}");
}

if (failures.Count > 0)
{
    foreach (var failure in failures)
        Console.Error.WriteLine($"deployment-probe-failed: {failure}");
    return 1;
}

Console.WriteLine($"deployment-ok: shared logging={Path.GetFileName(typeof(ILogger).Assembly.Location)}");
return 0;
