using System.Text.Json;

namespace Axinyp.AppFramework.Abstractions.Settings;

/// <summary>单步升级 JSON 用户设置。迁移在存储锁内操作临时副本，不能重入 ISettingsStore。</summary>
public interface ISettingsMigration
{
    /// <summary>源版本，目标版本固定为源版本加一。</summary>
    int FromVersion { get; }

    /// <summary>仅修改给出的键值，不应产生外部副作用；抛错时不发布本轮升级。</summary>
    void Migrate(IDictionary<string, JsonElement> values);
}
