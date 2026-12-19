using System.Collections;
using System.Reflection;
using System.Text.Json;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Settings;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利雷达设置的默认值、旧设置文件兼容与 <c>UserSetting.Clone()</c> 完整性：
/// 设置页草稿模式依赖 Clone，漏拷任何一个字段都会让用户保存设置时静默丢失该项。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ArbitrageRadarSettingTest
{
    [TestMethod]
    public void Defaults_AreOffAndConservative()
    {
        var setting = new UserSetting().ArbitrageRadar;

        Assert.IsFalse(setting.Enabled, "雷达默认关闭：关闭时不产生任何后台请求");
        Assert.IsTrue(setting.AlertsEnabled);
        Assert.AreEqual(10_000m, setting.CapitalUsd);
        Assert.AreEqual(2m, setting.Leverage);
        Assert.AreEqual(5.5m, setting.PerpTakerFeeBps, "取三个场所 VIP0 档中最高的永续吃单费率（OKX 0.05%）");
        Assert.AreEqual(10m, setting.SpotTakerFeeBps, "币安现货 VIP0 吃单费率 0.1%");
        Assert.AreEqual(10m, setting.MinNetAnnualizedPercent);
        Assert.AreEqual(20m, setting.MinCexDexNetBps);
        Assert.AreEqual(0.5m, setting.DepegThresholdPercent);
    }

    [TestMethod]
    public void OldSettingsFileWithoutRadarNode_LoadsWithRadarOff()
    {
        var setting = JsonSerializer.Deserialize<UserSetting>("{}");

        Assert.IsNotNull(setting);
        Assert.IsFalse(setting.ArbitrageRadar.Enabled, "升级前的设置文件没有雷达节点，升级后雷达必须仍是关闭状态");
        Assert.AreEqual(10_000m, setting.ArbitrageRadar.CapitalUsd);
    }

    [TestMethod]
    public void RadarSetting_RoundTripsThroughJson()
    {
        var original = new UserSetting();
        original.ArbitrageRadar.Enabled = true;
        original.ArbitrageRadar.CapitalUsd = 50_000m;
        original.ArbitrageRadar.MinCexDexNetBps = 35m;

        var restored = JsonSerializer.Deserialize<UserSetting>(JsonSerializer.Serialize(original));

        Assert.IsNotNull(restored);
        Assert.IsTrue(restored.ArbitrageRadar.Enabled);
        Assert.AreEqual(50_000m, restored.ArbitrageRadar.CapitalUsd);
        Assert.AreEqual(35m, restored.ArbitrageRadar.MinCexDexNetBps);
    }

    [TestMethod]
    public void UserSettingClone_CopiesEveryWritableProperty_IncludingNestedSettings()
    {
        var source = new UserSetting();
        var pristine = new UserSetting();
        foreach (var property in WritableProperties(typeof(UserSetting)))
            property.SetValue(source, CreateSample(property.PropertyType, property.GetValue(pristine), property.Name));

        var clone = source.Clone();

        foreach (var property in WritableProperties(typeof(UserSetting)))
        {
            var sourceValue = property.GetValue(source);
            var cloneValue = property.GetValue(clone);
            Assert.AreNotEqual(Serialize(property.GetValue(pristine)), Serialize(sourceValue), $"{property.Name} 的样本值不应等于默认值，否则测不出漏拷");
            Assert.AreEqual(Serialize(sourceValue), Serialize(cloneValue), $"UserSetting.Clone() 漏拷或改写了 {property.Name}");
            if (sourceValue is not (string or ValueType))
                Assert.AreNotSame(sourceValue, cloneValue, $"{property.Name} 必须深拷贝，草稿修改不能写穿到原设置");
        }
    }

    [TestMethod]
    public void RadarSettingClone_CopiesEveryWritableProperty()
    {
        var source = (ArbitrageRadarSetting)CreateSample(typeof(ArbitrageRadarSetting), null, nameof(ArbitrageRadarSetting));

        var clone = source.Clone();

        foreach (var property in WritableProperties(typeof(ArbitrageRadarSetting)))
            Assert.AreEqual(property.GetValue(source), property.GetValue(clone), $"ArbitrageRadarSetting.Clone() 漏拷了 {property.Name}");
        Assert.AreNotSame(source, clone);
    }

    [TestMethod]
    public void AlertSourceValues_ArePersistedAsIntegers_SoOpportunityMustStayAppendedLast()
    {
        var persisted = Enum.GetValues<AlertSource>().Select(source => (source.ToString(), (int)source)).ToList();

        Assert.AreSequenceEqual(
            [("PriceAlert", 0), ("Risk", 1), ("Signal", 2), ("System", 3), ("Opportunity", 4)],
            persisted,
            "AlertSource 以整数持久化到 alert_events.source，新成员只能追加在末尾，既有成员的数值不能变");
    }

    private static IEnumerable<PropertyInfo> WritableProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanWrite && property.GetIndexParameters().Length == 0);

    private static string Serialize(object? value) => JsonSerializer.Serialize(value);

    /// <summary>为任意设置属性构造一个与默认值不同的样本值；遇到不认识的类型直接失败，提醒维护者补充这里。</summary>
    private static object CreateSample(Type type, object? defaultValue, string name)
    {
        if (type == typeof(string))
            return "sample-" + name;
        if (type == typeof(bool))
            return !(bool)defaultValue!;
        if (type == typeof(int))
            return (int)defaultValue! == 5 ? 6 : 5; // 免打扰小时类属性被限制在 0-23
        if (type == typeof(decimal))
            return (decimal)defaultValue! + 1.25m;
        if (type.IsEnum)
            return Enum.GetValues(type).Cast<object>().First(value => !value.Equals(defaultValue));

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            var valueType = type.GetGenericArguments()[1];
            var dictionary = (IDictionary)Activator.CreateInstance(type)!;
            dictionary["key-" + name] = CreateSample(valueType, valueType.IsValueType ? Activator.CreateInstance(valueType) : null, name);
            return dictionary;
        }

        if (type.IsClass)
        {
            var instance = Activator.CreateInstance(type)!;
            foreach (var property in WritableProperties(type))
                property.SetValue(instance, CreateSample(property.PropertyType, property.GetValue(instance), property.Name));
            return instance;
        }

        throw new NotSupportedException($"CreateSample 不支持属性类型 {type}（属性 {name}），请补充样本构造");
    }
}
