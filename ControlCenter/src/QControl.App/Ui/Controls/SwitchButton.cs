using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace QControl.App.Ui.Controls;

/// <summary>
/// 药丸开关：40×22 圆角胶囊 + 滑点。
///
/// 与 <see cref="CardButton"/> 同一个纪律：**点击不改状态**，只有
/// <see cref="IsOn"/> 被渲染逻辑设置时才亮。用 ToggleButton 的话，点下去会先自己翻
/// IsChecked，写失败再弹回来 —— 就是"先亮一秒再弹回"「开关乱跳」。
///
/// 可访问性：继承 Button 的键盘激活（Space/Enter 触发 Click），并额外向 UIA 暴露
/// Toggle 模式（读屏可以念出开/关并直接切换）。
/// </summary>
public class SwitchButton : Button
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(SwitchButton), new PropertyMetadata(false));

    public SwitchButton()
    {
        Focusable = true;
        IsTabStop = true;
    }

    /// <summary>真值：后端确认"已开启"才为 true。</summary>
    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    internal void ToggleFromAutomation() => OnClick();

    protected override AutomationPeer OnCreateAutomationPeer() => new SwitchButtonAutomationPeer(this);

    private sealed class SwitchButtonAutomationPeer(SwitchButton owner)
        : ButtonAutomationPeer(owner), IToggleProvider
    {
        private SwitchButton Switch => (SwitchButton)Owner;

        public ToggleState ToggleState => Switch.IsOn ? ToggleState.On : ToggleState.Off;

        public void Toggle()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            Switch.ToggleFromAutomation();
        }

        protected override string GetClassNameCore() => "SwitchButton";

        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            if (!string.IsNullOrWhiteSpace(name)) return name;
            if (AutomationProperties.GetName(Switch) is { Length: > 0 } explicitName) return explicitName;
            if (Switch.Tag is string tag && tag.Length > 0) return tag;
            return Switch.ToolTip?.ToString() ?? "Switch";
        }
    }
}
