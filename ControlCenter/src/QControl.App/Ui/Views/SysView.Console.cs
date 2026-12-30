using System.Windows;
using System.Windows.Controls;
using QControl.App.Http.Contract;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class SysView
{
    internal ScrollViewer Scroll = null!;
    internal Border RwTagHost = null!;
    internal TextBlock RwTagText = null!;
    internal Border ModelTagHost = null!;
    internal TextBlock ModelTag = null!;
    internal Grid SliderGrid = null!;

    internal void UpdateProtection(StatusDto? status, FanCurveStateDto? fan)
    {
        // 优先复用散热页刚取过的完整配置，缺测时仍走原来的读取路径。
        if (++_tick % 5 == 0) LoadFanConfig(fan);
        SliderGrid.IsEnabled = status != null;
        if (status != null) RenderWritable(status);
    }

    private void InitializeConsole(ConsoleLayout layout, Button fanReset)
    {
        Scroll = layout.Scroll;
        RwTagHost = new() { Style = layout.Style("CardTag"), ToolTip = Loc.TKey("X0213") };
        RwTagText = Note(Loc.TKey("X0212"));
        ModelTagHost = new() { Style = layout.Style("CardTag"), Visibility = Visibility.Collapsed };
        ModelTag = Note(Loc.TKey("X0211"));
        SliderGrid = new() { IsEnabled = false };
        RwTagHost.Child = RwTagText;
        IsEnabledChanged += (_,_) =>
        {
            RwTagHost.Visibility = IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        };
        ModelTagHost.Child = ModelTag;
        SliderGrid.ColumnDefinitions.Add(new ColumnDefinition());
        SliderGrid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i=0;i<2;i++) SliderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var policy = layout.Section(Loc.T("温控保护"),Icons.Shield,RwTagHost,ModelTagHost,SliderGrid,fanReset);
        EcBlockUi.ShadeCard(policy,this);
        SliderGrid.Margin = new Thickness(0,6,0,6);
        Scroll.Content = policy;
    }
}
