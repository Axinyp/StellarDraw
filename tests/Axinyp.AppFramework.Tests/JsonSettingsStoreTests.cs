using System.Text.Json;
using Axinyp.AppFramework.Abstractions.Settings;
using Axinyp.AppFramework.Settings;

namespace Axinyp.AppFramework.Tests;

[Trait("Suite", "PortableFileSystem")]
public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"Axinyp-WpfHosting-Settings-{Guid.NewGuid():N}");

    [Fact]
    public void DefaultPath_IsAbsoluteAndSideEffectFree_AndExplicitDirectoryTakesPrecedence()
    {
        var options = new SettingsStoreOptions { ApplicationName = $"Axinyp-Probe-{Guid.NewGuid():N}" };
        var path = options.GetFilePath();
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), options.ApplicationName, options.FileName), path);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        options.DirectoryPath = _directory;
        Assert.Equal(Path.Combine(_directory, options.FileName), options.GetFilePath());
    }

    [Fact]
    public async Task SetGetAndRemove_RoundTripsPreferenceAcrossStoreInstances()
    {
        var first = CreateStore();
        await first.SetAsync("ui.theme", "dark");
        Assert.Equal("dark", await first.GetAsync("ui.theme", "light"));

        var second = CreateStore();
        Assert.Equal("dark", await second.GetAsync("ui.theme", "light"));
        Assert.True(await second.RemoveAsync("ui.theme"));
        Assert.Equal("light", await second.GetAsync("ui.theme", "light"));
    }

    [Theory]
    [InlineData("api.token")]
    [InlineData("credentials.password")]
    [InlineData("secret.value")]
    public async Task Set_RejectsSensitivePreferenceKeys(string key)
    {
        var store = CreateStore();
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SetAsync(key, "value"));
    }

    [Fact]
    public async Task Get_CorruptFile_FallsBackToDefaultAndQuarantinesFile()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "settings.json"), "{ invalid json");

        var store = CreateStore();
        Assert.Equal("light", await store.GetAsync("ui.theme", "light"));
        Assert.NotEmpty(Directory.GetFiles(_directory, "settings.json.bad.*"));
    }

    [Fact]
    public async Task Get_WhenSettingsFileIsLocked_DegradesToDefaultsInsteadOfThrowing()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        await File.WriteAllTextAsync(path, """{"schemaVersion":1,"values":{"ui.theme":"dark"}}""");

        // 模拟杀软/同步工具锁定：独占打开且不共享读取。
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var store = CreateStore();
            Assert.Equal("light", await store.GetAsync("ui.theme", "light"));
        }
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public async Task Set_WhenPersistFails_RollsBackMemoryAndCleansTempFiles()
    {
        var store = CreateStore();
        await store.SetAsync("ui.theme", "dark");

        var path = Path.Combine(_directory, "settings.json");
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // 目标文件被锁定，原子替换失败：值不得残留在内存中被后续保存顺带写入。
            await Assert.ThrowsAnyAsync<Exception>(async () => await store.SetAsync("ui.theme", "blue"));
            Assert.Equal("dark", await store.GetAsync("ui.theme", "light"));

            await Assert.ThrowsAnyAsync<Exception>(async () => await store.RemoveAsync("ui.theme"));
            Assert.Equal("dark", await store.GetAsync("ui.theme", "light"));
        }

        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));

        // 锁释放后可正常继续持久化。
        await store.SetAsync("ui.theme", "blue");
        Assert.Equal("blue", await CreateStore().GetAsync("ui.theme", "light"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Platform", "Windows")]
    public async Task ReplaceFile_WhenTemporarilyLocked_RetriesOrHonorsCancellation(bool cancel)
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        var tempPath = Path.Combine(_directory, "settings.json.tmp");
        await File.WriteAllTextAsync(path, "old");
        await File.WriteAllTextAsync(tempPath, "new");
        using var cancellation = new CancellationTokenSource();
        Task replacement;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // 第一次 Move 在调用线程上尝试；待它遇锁挂起后再释放，不依赖定时解锁。
            replacement = JsonSettingsStore.ReplaceFileAsync(tempPath, path, cancellation.Token);
            Assert.False(replacement.IsCompleted);
            if (cancel) cancellation.Cancel();
        }

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
        else
            await replacement.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cancel ? "old" : "new", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ConcurrentSetAndGet_AreThreadSafeAndAllValuesPersist()
    {
        var store = CreateStore();

        await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
        {
            for (var round = 0; round < 5; round++)
            {
                await store.SetAsync($"key-{index}", $"value-{index}-{round}");
                _ = await store.GetAsync($"key-{index}", string.Empty);
            }
        })));

        var reloaded = CreateStore();
        for (var index = 0; index < 16; index++)
            Assert.Equal($"value-{index}-4", await reloaded.GetAsync($"key-{index}", string.Empty));
    }

    [Fact]
    public async Task Set_PreCancelledToken_ThrowsWithoutTouchingDisk()
    {
        var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await store.SetAsync("ui.theme", "dark", cancellation.Token));

        Assert.False(File.Exists(Path.Combine(_directory, "settings.json")));
    }

    [Fact]
    public async Task Migrations_ExecuteInVersionOrderOnce_AndPreserveUnrelatedValues()
    {
        var original = CreateStore();
        await original.SetAsync("old", 12);
        await original.SetAsync("other", true);
        var calls = new List<int>();
        var first = new Migration(1, values =>
        {
            calls.Add(1);
            values["new"] = values["old"];
            values.Remove("old");
        });
        var second = new Migration(2, values =>
        {
            calls.Add(2);
            values["new"] = JsonSerializer.SerializeToElement(values["new"].GetInt32() + 1);
        });
        var store = Versioned(3, second, first);
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.GetAsync("new", 0).AsTask()));
        Assert.All(reads, value => Assert.Equal(13, value));
        Assert.True(await Versioned(3).GetAsync("other", false));
        Assert.Equal(13, await Versioned(3, first, second).GetAsync("new", 0));
        Assert.Equal([1, 2], calls);
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().SetAsync("old", 99).AsTask());
        Assert.Equal(13, await Versioned(3).GetAsync("new", 0));
    }

    [Fact]
    public async Task Migrations_MissingFailingOrUnsafeStepNeverPublishesPartialChanges()
    {
        await CreateStore().SetAsync("theme", "dark");
        var path = Path.Combine(_directory, "settings.json");
        var original = await File.ReadAllBytesAsync(path);
        var step = new Migration(1, values => values.Remove("theme"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Versioned(3, step).GetAsync("theme", "").AsTask());
        var broken = Versioned(3, step, new Migration(2, _ => throw new JsonException()));
        await Assert.ThrowsAsync<JsonException>(() => broken.GetAsync("theme", "").AsTask());
        await Assert.ThrowsAsync<JsonException>(() => broken.SetAsync("x", true).AsTask());
        var unsafeStore = Versioned(2, new Migration(1, values => values["secret"] = values["theme"]));
        await Assert.ThrowsAsync<ArgumentException>(() => unsafeStore.GetAsync("theme", "").AsTask());
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task UnreadablePath_DoesNotCacheEmptySettingsOrOverwriteRecoveredPreferences()
    {
        var store = CreateStore();
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(path); // 同名目录不是不存在的文件，也不能作为设置文件读写。
        Assert.Equal("default", await store.GetAsync("theme", "default"));
        var failure = await Record.ExceptionAsync(() => store.SetAsync("language", "zh").AsTask());
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));

        Directory.Delete(path);
        await CreateStore().SetAsync("theme", "dark");
        await store.SetAsync("language", "en");
        var reloaded = CreateStore();
        Assert.Equal("dark", await reloaded.GetAsync("theme", "default"));
        Assert.Equal("en", await reloaded.GetAsync("language", ""));
    }

    [Fact]
    public async Task Migration_WhenReplaceFails_RetriesFromOriginalFileAndCleansTempFiles()
    {
        var path = Path.Combine(_directory, "settings.json");
        var backup = path + ".original";
        await CreateStore().SetAsync("count", 10);
        var original = await File.ReadAllBytesAsync(path);
        var attempts = 0;
        var store = Versioned(2, new Migration(1, values =>
        {
            values["count"] = JsonSerializer.SerializeToElement(values["count"].GetInt32() + 1);
            if (++attempts != 1) return;
            // 在读取成功后制造替换冲突，不假定独占打开文件在所有平台都能阻止 rename。
            File.Move(path, backup);
            Directory.CreateDirectory(path);
        }));
        var error = await Record.ExceptionAsync(() => store.GetAsync("count", 0).AsTask());
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(original, await File.ReadAllBytesAsync(backup));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        Directory.Delete(path);
        File.Move(backup, path);
        Assert.Equal(11, await store.GetAsync("count", 0));
        Assert.Equal(2, attempts);
        Assert.Equal(11, await Versioned(2).GetAsync("count", 0));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task Save_WhenTargetIsDirectory_RollsBackChangesBeforeRetry()
    {
        var store = CreateStore();
        await store.SetAsync("theme", "dark");
        var path = Path.Combine(_directory, "settings.json");
        var backup = path + ".original";
        File.Move(path, backup);
        Directory.CreateDirectory(path);
        var update = await Record.ExceptionAsync(() => store.SetAsync("theme", "blue").AsTask());
        Assert.True(update is IOException or UnauthorizedAccessException);
        Assert.Equal("dark", await store.GetAsync("theme", "default"));
        var remove = await Record.ExceptionAsync(() => store.RemoveAsync("theme").AsTask());
        Assert.True(remove is IOException or UnauthorizedAccessException);
        Assert.Equal("dark", await store.GetAsync("theme", "default"));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));

        Directory.Delete(path);
        File.Move(backup, path);
        await store.SetAsync("other", true);
        Assert.Equal("dark", await CreateStore().GetAsync("theme", "default"));
    }

    private ISettingsStore Versioned(int version, params ISettingsMigration[] migrations)
    {
        var services = new ServiceCollection();
        foreach (var step in migrations) services.AddSingleton(step);
        services.AddJsonSettings(options => { options.DirectoryPath = _directory; options.SchemaVersion = version; });
        return services.BuildServiceProvider().GetRequiredService<ISettingsStore>();
    }

    private sealed class Migration(int version, Action<IDictionary<string, JsonElement>> migrate) : ISettingsMigration
    {
        public int FromVersion => version;
        public void Migrate(IDictionary<string, JsonElement> values) => migrate(values);
    }

    private ISettingsStore CreateStore()
    {
        var services = new ServiceCollection();
        services.AddJsonSettings(options => options.DirectoryPath = _directory);
        return services.BuildServiceProvider().GetRequiredService<ISettingsStore>();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
