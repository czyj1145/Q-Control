using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QControl.Core.Lights;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class LightView
{
    internal static bool ParseHex(string text, out Color color)
    {
        color = default;
        var digits = text.Trim();
        if (digits.StartsWith('#')) digits = digits[1..];
        if (digits.Length != 6 || !int.TryParse(digits,NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,out var number)) return false;
        color = Color.FromRgb((byte)(number >> 16),(byte)(number >> 8),(byte)number);
        return true;
    }

    private void OpenColorPicker()
    {
        if (_busy || _syncBusy || !Wheel.IsEnabled || Window.GetWindow(this) is not Window owner) return;
        var target = (_activeExtra,_active,_editMode,LiveKey);
        var selected = ParseHex(HexText.Text,out var current) ? current : Colors.White;
        var (h,s,v) = ColorMath.RgbToHsv(selected.R,selected.G,selected.B);
        var dialog = new Window
        {
            Owner=owner,WindowStartupLocation=WindowStartupLocation.Manual,
            SizeToContent=SizeToContent.WidthAndHeight,WindowStyle=WindowStyle.None,
            ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false,Title=Loc.T("选择颜色")
        };
        const double width=356, height=180;
        var field = new Grid { Width=width,Height=height,ClipToBounds=true,Cursor=Cursors.Cross };
        field.Children.Add(new Border { Background=new LinearGradientBrush(Colors.White,Colors.Transparent,0) });
        field.Children.Add(new Border { Background=new LinearGradientBrush(Color.FromArgb(0,0,0,0),Colors.Black,90) });
        var ring = new Border { Width=14,Height=14,CornerRadius=new CornerRadius(7),
            BorderThickness=new Thickness(2),BorderBrush=Brushes.White,IsHitTestVisible=false,
            Child=new Border { BorderBrush=Brushes.Black,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6) } };
        field.Children.Add(new Canvas { IsHitTestVisible=false,Children={ring} });
        var spectrum = new LinearGradientBrush { EndPoint=new Point(1,0) };
        static Color Hsv(double hue,double sat,double val)
        {
            var (r,g,b) = ColorMath.HsvToRgb(hue,sat,val);
            return Color.FromRgb((byte)r,(byte)g,(byte)b);
        }
        for (int i=0;i<=6;i++) spectrum.GradientStops.Add(new GradientStop(Hsv(i*60,1,1),i/6d));
        var tick = new Border { Width=5,Height=20,BorderThickness=new Thickness(1),BorderBrush=Brushes.Black,
            Background=Brushes.White,IsHitTestVisible=false };
        var hue = new Canvas { Width=width,Height=20,Background=spectrum,Margin=new Thickness(0,10,0,10),
            Cursor=Cursors.Hand,Children={tick} };
        var sample = new Border { Width=62,Height=30,Margin=new Thickness(0,0,5,0) };
        TextBox Input(int length,int size) => new() { Style=(Style)FindResource("PointInput"),
            MaxLength=length,Width=size,Height=30,FontSize=14 };
        var hex=Input(7,103);
        var red=Input(3,54);
        var green=Input(3,54);
        var blue=Input(3,54);
        var ok = new Button { Content=Loc.T("应用"),IsDefault=true,Style=(Style)FindResource("MiniButtonAccent"),Width=80,Height=32 };
        var cancel = new Button { Content=Loc.T("取消"),IsCancel=true,Style=(Style)FindResource("MiniButton"),Width=72,Height=32 };
        ok.Click += (_,_) => dialog.DialogResult=true;
        var info=Note("");
        info.SetResourceReference(TextBlock.ForegroundProperty,"HotBrush");
        bool updating=false;
        void Render(TextBox? source=null)
        {
            updating=true;
            ok.IsEnabled=true;
            info.Text="";
            field.Background=Frozen(Hsv(h,1,1));
            Canvas.SetLeft(ring,s*width-7);
            Canvas.SetTop(ring,(1-v)*height-7);
            Canvas.SetLeft(tick,h/360*(width-5));
            sample.Background=Frozen(selected);
            if (source!=hex) hex.Text=$"#{selected.R:X2}{selected.G:X2}{selected.B:X2}";
            if (source!=red) red.Text=selected.R.ToString();
            if (source!=green) green.Text=selected.G.ToString();
            if (source!=blue) blue.Text=selected.B.ToString();
            updating=false;
        }
        void Edit(object sender,TextChangedEventArgs args)
        {
            if (updating) return;
            Color next;
            if (sender==hex && ParseHex(hex.Text,out var parsed)) next=parsed;
            else if (sender!=hex && byte.TryParse(red.Text,out var r) && byte.TryParse(green.Text,out var g)
                     && byte.TryParse(blue.Text,out var b)) next=Color.FromRgb(r,g,b);
            else
            {
                ok.IsEnabled=false;
                info.Text=sender==hex ? Loc.T("请输入六位色值") : Loc.T("RGB 范围为 0–255");
                return;
            }
            selected=next;
            var hsv=ColorMath.RgbToHsv(next.R,next.G,next.B);
            if (hsv.S>0) h=hsv.H;
            s=hsv.S;
            v=hsv.V;
            Render((TextBox)sender);
        }
        foreach (var input in new[]{hex,red,green,blue}) input.TextChanged+=Edit;
        void Drag(FrameworkElement area)
        {
            void Pick(MouseEventArgs e)
            {
                var p=e.GetPosition(area);
                if (area==hue) h=Math.Clamp(p.X/width,0,1)*360;
                else
                {
                    s=Math.Clamp(p.X/width,0,1);
                    v=1-Math.Clamp(p.Y/height,0,1);
                }
                selected=Hsv(h,s,v);
                Render();
            }
            area.MouseLeftButtonDown+=(_,e)=> { area.CaptureMouse(); Pick(e); };
            area.MouseMove+=(_,e)=> { if (area.IsMouseCaptured && e.LeftButton==MouseButtonState.Pressed) Pick(e); };
            area.MouseLeftButtonUp+=(_,_)=>area.ReleaseMouseCapture();
        }
        Drag(field);
        Drag(hue);
        Render();
        var title=Value(dialog.Title);
        title.Margin=new Thickness(0,0,0,10);
        title.MouseLeftButtonDown+=(_,e)=> { if (e.LeftButton==MouseButtonState.Pressed) dialog.DragMove(); };
        var inputs=Inline(Column(Note(Loc.T("预览")),sample),Column(Note("HEX"),hex),
            Column(Note("R"),red),Column(Note("G"),green),Column(Note("B"),blue));
        var actions=Pair(info,Inline(cancel,ok));
        actions.Margin=new Thickness(0,14,0,0);
        var frame=new Border { Child=Column(title,field,hue,inputs,actions),Padding=new Thickness(16),
            BorderThickness=new Thickness(1),Background=(Brush)FindResource("Panel2Brush"),BorderBrush=(Brush)FindResource("LineBrush") };
        UiTheme.AttachPalette(dialog);
        frame.SetResourceReference(Border.CornerRadiusProperty,"PanelRadius");
        sample.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        tick.SetResourceReference(Border.CornerRadiusProperty,"SmallRadius");
        if (UiTheme.Rounded)
        {
            dialog.AllowsTransparency = true;
            dialog.Background = Brushes.Transparent;
            field.Clip = new RectangleGeometry(new Rect(0,0,width,height),10,10);
            hue.Clip = new RectangleGeometry(new Rect(0,0,width,20),6,6);
        }
        dialog.Content=frame;
        ok.Template=(ControlTemplate)FindResource("ConsolePrimary");
        cancel.Template=(ControlTemplate)FindResource("ConsoleButton");
        cancel.HorizontalContentAlignment=HorizontalAlignment.Center;
        var anchor = _colorSample!;
        var device = anchor.PointToScreen(new Point(0,0));
        var transform = PresentationSource.FromVisual(anchor)!.CompositionTarget.TransformFromDevice;
        var origin = transform.Transform(device);
        var work = owner is MainWindow main ? main.WorkAreaDip(device) : SystemParameters.WorkArea;
        frame.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        var size = frame.DesiredSize;
        var below = origin.Y + anchor.ActualHeight + 6;
        dialog.Left=Math.Clamp(origin.X,work.Left,Math.Max(work.Left,work.Right-size.Width));
        dialog.Top=below+size.Height<=work.Bottom ? below : Math.Max(work.Top,origin.Y-size.Height-6);
        dialog.Loaded+=(_,_)=> { hex.Focus(); hex.SelectAll(); };
        if (dialog.ShowDialog()!=true || _busy || _syncBusy || !Wheel.IsEnabled) return;
        if (target!=(_activeExtra,_active,_editMode,LiveKey))
        {
            Toast(Loc.T("档案或分区已切换，请重新选色"),false);
            return;
        }
        SetZoneColor([selected.R,selected.G,selected.B],commit:true);
    }
}
