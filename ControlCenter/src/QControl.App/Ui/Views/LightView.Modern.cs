using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace QControl.App.Ui.Views;

public partial class LightView
{
    private LightingSurface _lightingSurface = null!;

    // 只为预览计算颜色，不修改分区配置，也不下发硬件命令。
    internal static Color PreviewInk(long effect,int level,int[]? rgb,int zone,int count,double seconds)
    {
        if (level <= 0 || effect == 0) return Color.FromRgb(84,99,121);
        double brightness = level == 1 ? .53 : 1;
        if (effect == 3) brightness *= .60 + .40*Math.Cos(seconds*Math.PI*2/3);
        if (effect is 6 or 7)
        {
            var hue = effect == 6 ? seconds*75 - zone*360d/Math.Max(1,count)
                : seconds*90 - zone*270d/Math.Max(1,count);
            var (r,g,b) = QControl.Core.Lights.ColorMath.HsvToRgb(hue,.94,brightness);
            return Color.FromRgb((byte)r,(byte)g,(byte)b);
        }
        if (rgb is not {Length:>=3}) return Color.FromRgb(84,99,121);
        byte Scale(int channel) => (byte)Math.Round(channel*brightness);
        return Color.FromRgb(Scale(rgb[0]),Scale(rgb[1]),Scale(rgb[2]));
    }

    private sealed class LightingSurface : FrameworkElement
    {
        private readonly LightView _owner;
        private static readonly string[] Keys = (
            "Esc F1 F2 F3 F4 F5 F6 F7 F8 F9 F10 F11 F12 PrtSc Del " +
            "｀ 1 2 3 4 5 6 7 8 9 0 − + ← Del " +
            "Tab Q W E R T Y U I O P [ ] ＼ Home " +
            "Caps A S D F G H J K L : ” Enter ↑ End " +
            "Shift Z X C V B N M , . / Shift ← ↓ →").Split(' ');
        private static readonly Typeface KeyFont = new("Consolas");
        private const int Columns = 15;
        private const double Inset = 12;

        private readonly System.Windows.Threading.DispatcherTimer _animation = new()
            { Interval=TimeSpan.FromMilliseconds(50) };

        internal LightingSurface(LightView owner)
        {
            _owner = owner;
            _animation.Tick += (_,_) => PaintFrame();
            ConsoleLayout.ObserveVisibility(this,active =>
            {
                _visible = active;
                if (active) Sync();
                else _animation.Stop();
            });
            Height = 251;
            Margin = new Thickness(0,10,0,8);
            ClipToBounds = true;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_owner.ActiveEffect == 7 || _owner._activeExtra != null || _owner._zones.Length == 0) return;
            var x = e.GetPosition(this).X - Inset;
            var col = Math.Clamp((int)(Columns * x / Math.Max(1,ActualWidth-2*Inset)),0,Columns-1);
            _owner.SelectZone(col * _owner._zones.Length / Columns);
            e.Handled = true;
        }

        // 每区共用一套可变画刷。WPF 会直接更新保留的绘图，无需重新排字或绘制键帽。
        private sealed class ZonePaint
        {
            internal readonly SolidColorBrush Ink = new();
            internal readonly SolidColorBrush Face = new();
            private readonly SolidColorBrush _edge = new();
            internal readonly Pen Outline;
            private bool _selected, _lit;
            private Color _base;

            internal ZonePaint() => Outline = new Pen(_edge,1);

            internal void Set(bool power,bool selected,Color color)
            {
                var surface = UiTheme.EffectivePalette.Panel;
                if (Ink.Color == color && _selected == selected && _lit == power && _base == surface) return;
                _base = surface;
                _selected = selected;
                _lit = power;
                Ink.Color = color;
                // 直接合成键面和边线，避免每个键帽分别建立四层透明绘图。
                byte Mix(int dark,byte channel) => (byte)(power ? (dark*4 + channel)/5 : dark);
                Face.Color = Color.FromRgb(Mix(surface.R,color.R),Mix(surface.G,color.G),Mix(surface.B,color.B));
                _edge.Color = Color.FromArgb((byte)(selected ? 230 : 160),color.R,color.G,color.B);
            }
        }

        private ZonePaint[] _paints = [];
        private string? _renderedExtra;

        private bool _visible;

        internal void Sync()
        {
            var extra = _owner._activeExtra;
            var count = extra != null ? 1 : _owner.ActiveEffect == 7 ? Columns : Math.Max(1,_owner._zones.Length);
            if (_paints.Length != count || _renderedExtra != extra)
            {
                _renderedExtra = extra;
                if (_paints.Length != count) _paints = Enumerable.Range(0,count).Select(_ => new ZonePaint()).ToArray();
                InvalidateVisual();
            }
            _animation.IsEnabled = _visible && _owner._power && _owner._level>0 &&
                _owner.ActiveEffect is 3 or 6 or 7;
            PaintFrame();
        }

        private void PaintFrame()
        {
            var extra = _owner._activeExtra;
            var effect = _owner.ActiveEffect;
            var level = _owner._power ? _owner._level : 0;
            double seconds = Environment.TickCount64 / 1000d;
            for (int i=0;i<_paints.Length;i++)
            {
                var rgb = extra != null ? _owner._extraColors.GetValueOrDefault(extra)
                    : i < _owner._zones.Length ? _owner._zones[i] : null;
                var color = PreviewInk(effect,level,rgb,i,_paints.Length,seconds);
                _paints[i].Set(level>0 && effect!=0,effect != 7 && i==_owner._active,color);
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var radius = UiTheme.Rounded ? 10 : 0;
            dc.DrawRoundedRectangle((Brush)FindResource("BgBrush"), new Pen((Brush)FindResource("LineBrush"),1),
                new Rect(RenderSize),radius,radius);
            if (_paints.Length == 0) return;
            if (_owner._activeExtra is { } name)
            {
                var lamp = _paints[0].Ink;
                var scale = Math.Min(ActualWidth/860,ActualHeight/190);
                dc.PushTransform(new TranslateTransform((ActualWidth-860*scale)/2,(ActualHeight-190*scale)/2));
                dc.PushTransform(new ScaleTransform(scale,scale));
                if (name == "tail") DrawRear(dc,lamp);
                else DrawLid(dc,lamp);
                dc.Pop();
                dc.Pop();
                return;
            }
            var dx = (ActualWidth - 2*Inset + 5)/Columns;
            var dy = (ActualHeight - 2*Inset + 5)/5;
            if (dx <= 5 || dy <= 5) return;
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            for (var i=0; i<Keys.Length; i++)
            {
                var zone = i%Columns * _paints.Length / Columns;
                var paint = _paints[zone];
                var rect = new Rect(Inset+i%Columns*dx,Inset+i/Columns*dy,dx-5,dy-5);
                var text = new FormattedText(Keys[i],CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    KeyFont,Math.Clamp(dx/4,10,13),UiTheme.Palette == UiPalette.Light ? (Brush)FindResource("TxtBrush") : paint.Ink,dpi);
                dc.DrawRoundedRectangle(paint.Face,paint.Outline,rect,radius * .4,radius * .4);
                dc.DrawText(text,new Point(rect.X+(rect.Width-text.Width)/2,rect.Y+(rect.Height-text.Height)/2));
            }
        }

        private static void DrawLid(DrawingContext dc,Brush lamp)
        {
            var shell = UiTheme.Palette == UiPalette.Light
                ? new LinearGradientBrush(UiTheme.EffectivePalette.Panel,UiTheme.EffectivePalette.RingTrack,90)
                : new LinearGradientBrush(Color.FromRgb(48,58,73),Color.FromRgb(16,21,30),90);
            dc.DrawGeometry(shell,new Pen(Brushes.SlateGray,1),Geometry.Parse("M266 16H594L606 28V174H254V28Z"));
            var pen = new Pen(lamp,22) { StartLineCap=PenLineCap.Round, EndLineCap=PenLineCap.Round };
            dc.DrawEllipse(null,pen,new Point(425,87),44,44);
            dc.DrawLine(pen,new Point(444,106),new Point(480,142));
        }

        private static void DrawRear(DrawingContext dc,Brush lamp)
        {
            var edge = new Pen(Brushes.DimGray,1);
            var port = UiTheme.Palette == UiPalette.Light ? Brushes.SlateGray : Brushes.Black;
            var shell = UiTheme.Palette == UiPalette.Light
                ? new LinearGradientBrush(UiTheme.EffectivePalette.Panel,UiTheme.EffectivePalette.RingTrack,90)
                : new LinearGradientBrush(Color.FromRgb(63,65,71),Color.FromRgb(20,21,25),90);
            dc.DrawGeometry(shell,edge,Geometry.Parse("M14 87Q10 71 28 71H832Q850 71 846 87L830 125Q827 131 816 131H44Q33 131 30 125Z"));
            dc.DrawGeometry(shell,edge,Geometry.Parse("M295 84H565L609 128H251Z"));
            var vent = Geometry.Parse("M29 92H258L227 122H48Q40 122 38 116Z");
            var strip = Geometry.Parse("M267 86H27Q17 86 21 94L34 119Q37 126 49 126H228");
            var mesh = new Pen(new SolidColorBrush(Color.FromRgb(56,59,68)),1.8);
            foreach (var direction in new[] { 1,-1 })
            {
                dc.PushTransform(new ScaleTransform(direction,1,430,0));
                dc.DrawGeometry(port,edge,vent);
                dc.PushClip(vent);
                for (int x=14; x<260; x+=29)
                {
                    dc.DrawLine(mesh,new Point(x,92),new Point(x+29,122));
                    dc.DrawLine(mesh,new Point(x,122),new Point(x+29,92));
                }
                dc.Pop();
                dc.PushOpacity(.18);
                dc.DrawGeometry(null,new Pen(lamp,9),strip);
                dc.Pop();
                dc.DrawGeometry(null,new Pen(lamp,3.6),strip);
                dc.Pop();
            }
            dc.DrawEllipse(port,edge,new Point(317,106),9,9);
            dc.DrawEllipse(Brushes.Gray,null,new Point(317,106),3,3);
            dc.DrawGeometry(port,edge,Geometry.Parse("M358 97H389V116H381V121H366V116H358Z M415 100H447V108L442 113H420L415 108Z"));
            dc.DrawRoundedRectangle(port,edge,new Rect(473,103,21,7),3,3);
            dc.DrawRoundedRectangle(port,edge,new Rect(518,100,20,13),2,2);
        }
    }
}
