using System.Globalization;
using QControl.Core.Localization;

namespace QControl.Tests;

/// <summary>
/// 界面语言解析与英文词典查询。
/// 不改进程级 <see cref="Loc.Current"/>（避免并行测试里的 Humanize 等中文断言被带偏），
/// 一律走纯函数 <see cref="Loc.Resolve"/> / <see cref="Loc.TranslateIn"/>。
/// </summary>
public class LocalizationTests
{
    [Theory]
    [InlineData("快捷控制", "Quick controls")]
    [InlineData("电池与供电", "Battery & power")]
    [InlineData("曲线编辑器", "Curve editor")]
    [InlineData("系统性能模式", "System performance mode")]
    [InlineData("自动熄灭", "Auto-off")]
    [InlineData("EC 状态", "EC status")]
    [InlineData("诊断中心", "Diagnostics")]
    [InlineData("简体中文", "Simplified Chinese")]
    [InlineData("界面语言 / Interface language", "Interface language")]
    [InlineData("1 块硬盘", "1 drive")]
    [InlineData("3 块硬盘", "3 drives")]
    [InlineData("Fn 键锁", "Fn Lock")]
    [InlineData("本机已标定，可采集报告用于对照。", "This device is calibrated. Collect a report for comparison.")]
    [InlineData("原厂控制中心没在运行，跳过引导（抓不到写命令）…", "Vendor software is not running. Skipping the walkthrough because no writes can be captured…")]
    [InlineData("CPU 温度：没能高置信确认", "Could not reliably identify the CPU temperature.")]
    [InlineData("已锁定（F1~F12 优先）", "Locked (F1–F12 first)")]
    [InlineData("已解锁（多媒体键优先）", "Unlocked (media keys first)")]
    [InlineData("已解锁", "Unlocked")]
    [InlineData("独立显卡 驱动", "Discrete GPU driver")]
    [InlineData("MAC ABC · DHCP 自动获取", "MAC ABC · Automatic (DHCP)")]
    [InlineData("日志总开关已关闭", "Logging is turned off")]
    [InlineData("60 次 / 10 秒，超限拦截", "60 writes per 10 s, excess writes blocked")]
    [InlineData("可读温度（CPU 62 ℃ / GPU 48 ℃）", "Temperature readings available (CPU 62 ℃ / GPU 48 ℃)")]
    public void EnglishInterfaceLabels(string source, string expected)
    {
        Assert.Equal(expected, Loc.TranslateIn(UiLanguage.En, source));
        Assert.Equal(source, Loc.TranslateIn(UiLanguage.Zh, source));
    }

    [Fact]
    public void StableKeysRemainAvailableAlongsideEnglishTemplates()
    {
        var label = Loc.TKey("X0151");
        Assert.NotEmpty(label);
        Assert.NotEqual("X0151", label);
        Assert.Equal("Dashboard", Loc.TranslateIn(UiLanguage.En, "总览"));
        Assert.Equal(label, Loc.TKey("X0151"));
        Assert.Equal("X_UNKNOWN", Loc.TKey("X_UNKNOWN"));
    }

    [Theory]
    [InlineData("zh-CN", UiLanguage.Zh)]
    [InlineData("zh-TW", UiLanguage.Zh)]
    [InlineData("zh-HK", UiLanguage.Zh)]
    [InlineData("zh-Hans", UiLanguage.Zh)]
    [InlineData("zh-Hant", UiLanguage.Zh)]
    [InlineData("zh-SG", UiLanguage.Zh)]
    [InlineData("en-US", UiLanguage.En)]
    [InlineData("en-GB", UiLanguage.En)]
    [InlineData("ja-JP", UiLanguage.En)]
    [InlineData("de-DE", UiLanguage.En)]
    [InlineData("fr-FR", UiLanguage.En)]
    [InlineData("", UiLanguage.En)]
    public void 自动语言_中文和繁中用中文_其余用英文(string cultureName, UiLanguage want)
    {
        var culture = cultureName.Length == 0 ? CultureInfo.InvariantCulture : new CultureInfo(cultureName);
        Assert.Equal(want, Loc.Resolve(Loc.SettingAuto, culture));
    }

    [Theory]
    [InlineData("zh", "en-US", UiLanguage.Zh)]
    [InlineData("en", "zh-CN", UiLanguage.En)]
    [InlineData("en", "zh-TW", UiLanguage.En)]
    public void 手动设置优先于系统语言(string setting, string cultureName, UiLanguage want)
        => Assert.Equal(want, Loc.Resolve(setting, new CultureInfo(cultureName)));

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("fr", "auto")]
    [InlineData("zh", "zh")]
    [InlineData("en", "en")]
    [InlineData("auto", "auto")]
    public void 配置值归一(string? raw, string want)
        => Assert.Equal(want, Loc.NormalizeSetting(raw));

    [Fact]
    public void 中文模式原样返回_英文模式查词典()
    {
        Assert.Equal("总览", Loc.TranslateIn(UiLanguage.Zh, "总览"));
        Assert.Equal("Dashboard", Loc.TranslateIn(UiLanguage.En, "总览"));
        Assert.Equal("English stays as is", Loc.TranslateIn(UiLanguage.En, "English stays as is"));
    }

    [Fact]
    public void 插值模板按捕获组回填()
    {
        var zh = "还剩 12 秒 —— 没点的按「没做到」算，要延长就点小窗「再等 60 秒」";
        var en = Loc.TranslateIn(UiLanguage.En, zh);
        Assert.Contains("12", en);
        Assert.Contains("seconds left", en);
        Assert.DoesNotContain("秒", en);
    }

    [Fact]
    public void 模板捕获里的中文会再翻一层()
    {
        var en = Loc.TranslateIn(UiLanguage.En, "已切到狂暴 · 风扇目标 100%");
        Assert.Contains("Beast", en);
        Assert.Contains("100%", en);
        Assert.DoesNotContain("狂暴", en);
    }

    [Fact]
    public void 配置名与不偏移在英文下有词条()
    {
        Assert.Equal("Profile 1", Loc.TranslateIn(UiLanguage.En, "配置 1"));
        Assert.Equal("No offset", Loc.TranslateIn(UiLanguage.En, "不偏移"));
        Assert.Equal("Discrete GPU only", Loc.TranslateIn(UiLanguage.En, "独显直连"));
    }

    [Fact]
    public void 词典没有的文案原样返回_不吞字()
        => Assert.Equal("未收录的自定义文案", Loc.TranslateIn(UiLanguage.En, "未收录的自定义文案"));

    [Fact]
    public void XAML键查不到时原样返回()
        => Assert.Equal("NOPE", Loc.TKey("NOPE"));

    [Fact]
    public void 英文词典已加载_XAML键有中文原文()
    {
        // X0001 = CPU 调校风险提示；中文模式下 TKey 返回原文（不依赖进程当前语言）
        Assert.StartsWith("调校有风险", Loc.TKey("X0001"));
    }
}
