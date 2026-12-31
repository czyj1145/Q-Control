using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Devices;
using QControl.Core.Lights;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui.Views;

public partial class LightView
{
    // ================================================================ 每秒刷新

    /// <summary>
    /// 重新加载（重复点击侧栏「背光」时由 MainWindow 调）：颜色 / 灯效是**配置**，
    /// 可能被另一处改过 —— 光靠每秒快照是刷不回来的（EC 读不回颜色）。
    /// 档位来自快照，用最近一份重推；还没有快照时 <see cref="Update"/> 会显示"读取中…"。
    /// </summary>
    public void Refresh()
    {
        if (_syncBusy) return;
        // 灯珠集合只随「识别结果 / 换机」变（没有用户开关），
        // 指纹变了就重建控件，再把颜色补上 —— 顺序不能反。
        LoadFromPresets();
        Update(_status);
    }

    /// <summary>主窗口每秒推一份快照进来。只取「亮度档位」这一项（颜色/灯效 EC 读不回来）。</summary>
    public void Update(StatusDto? status)
    {
        _status = status;
        if (_syncBusy) return;

        // 原厂占用 EC 时禁用整个控制区，保留预览和档案的可读性。
        // 背光不接管的机型（`ec.backlight_mode: none`，例：隐星 G15）走同一套让位，但整页收掉：
        // 那台机器连"翻着看"都不成立（我们一个字节都读不回颜色），留着三区 tab 就是画错。
        var locked = !_lighting.Writable;
        EcBlockUi.Apply(status?.Ec?.Contended == true || locked, EcBlockNote,
                        locked ? EcBlockUi.BacklightNote : EcBlockUi.Note, Ctl);
        Body.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        if (locked) return;

        // 首次加载和换机都以当前快照为准，档案选择与系统当前模式分别显示。
        if (status?.Device?.Caps?.PerfModes is {} modes)
        {
            if (_modeChips.Count == 0 && modes.Count > 0)
            {
                BuildModes(true);
                RenderModes();
            }
            foreach (var (id,chip) in _modeChips)
                chip.Chip.Visibility = id == "custom" || modes.Contains(id) ? Visibility.Visible : Visibility.Collapsed;
            ModeHost.Columns = Math.Max(1,_modeChips.Values.Count(x => x.Chip.Visibility == Visibility.Visible));
            ModeHost.Visibility = modes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- 系统模式：可能是我们在性能页切的，也可能是 Fn 键 / 原厂软件改的 ----
        // 只要它变了，**非自定义接管状态下**就把档案选中态自动带回当前系统档
        // （2026-11-18 用户要求：没有自定义接管时，"当前编辑哪一档"就该等于系统在哪一档；
        //  用户之前手动点过别的档也不钉住 —— 那是临时查看，不是要跟系统脱钩）。
        // 只有自定义接管开着时保持 custom：那是显式接管，切系统档不该把它顶掉。
        if (status?.Perf?.Mode is { } cur && BacklightModes.Key(cur) is { } key && key != _lastCurMode)
        {
            _lastCurMode = key;
            if (!_customOverride && key != _editMode)
            {
                _editMode = key;
                LoadFromPresets();          // 载入新档的配色（后端重放的是同一份，页面不再等快照）
            }
            else RenderModes();
        }

        if (status is null)
        {
            return;
        }

        // 编辑的不是键盘上这一套 ⇒ 亮度条摆**这一档档案里记的值**（LoadFromPresets 已设好），
        // 不拿 EC 覆盖：EC 反映的是键盘现在那一档，照抄过去会让四个档永远看着同一个亮度，
        // 用户也就永远看不到"这一档记的是 50%"（2026-11-19 报的"亮度还是统一的"）。
        if (!EditingLive)
        {
            RenderLevel(_activeExtra is null ? _level : ActiveLevel);
            return;
        }

        // 灯光总开关关着：EC 亮度被锁成 0 是总开关的结果，不能拿它覆盖记忆档位。
        if (!_power)
        {
            RenderLevel(_activeExtra is null ? _level : ActiveLevel);
            return;
        }

        var level = status.Ec?.BacklightLevel is { } v ? (int)v : (int?)null;
        if (level is { } now)
        {
            // 待确认窗口：刚下发的档位在快照追上之前不采纳（见类注释）
            if (_levelWant is { } want && now != want
                && Environment.TickCount64 - _levelWantAt < SettleMs)
            {
                level = (int)want;
            }
            else
            {
                _levelWant = null;
                _level = now;
                if (now > 0) _lastLevel = now;     // 关灯后要恢复回来的那个档位
            }
        }

        RenderLevel(_activeExtra is null ? level : ActiveLevel);
    }

    /// <summary>首帧：颜色 / 灯效 / 分区 / 联动开关从 presets 恢复一次（之后不覆盖用户正在调的值）。</summary>
    /// <remarks>
    /// 真源是**某一档的档案**（`perf.modes[档].light`，共四套含 custom）：
    ///   · 那一档有档案 ⇒ 读它；
    ///   · 还没有（只调过别的档）⇒ 退回当前生效的那套，不自己编一套。
    /// </remarks>
    private void LoadFromPresets(LocalApi.LightingSnapshot? initial = null)
    {
        var previous = _lighting;
        _lighting = initial ?? _api.Lighting(_editMode);
        _customOverride = _lighting.Custom;
        _lastCurMode = _lighting.Current ?? _lastCurMode;
        _editMode = _lighting.Editing;
        var saved = _lighting.Preset;
        if (!previous.Zones.SequenceEqual(_lighting.Zones) ||
            SigOfExtraLights(_lighting.Extras) != _extraSig)
        {
            _tabs.Clear();
            _extraTabs.Clear();
            _extraColors.Clear();
            _extraEffects.Clear();
            _extraLevels.Clear();
            _extraKnown.Clear();
            TabsHost.Children.Clear();
            BuildTabs();
            BuildExtraLights();
        }

        _zones = saved.Zones.Select(x => x.ToArray()).ToArray();
        if (saved.Effect is { } eff && _effects.Any(e => e.Code == eff)) _effect = eff;
        _sync = saved.Sync;
        _syncLights = saved.SyncLights;
        _syncAll = saved.SyncAll;
        _power = saved.Power;

        // 模式按钮由 AppState 就绪时机决定：构造时读不到就等首帧配置加载后再补建一次。
        if (_modeChips.Count == 0 && _lighting.HasModes) BuildModes();

        // 神光同步要求键盘与两颗灯珠同色；流光溢彩只走键盘（原厂边界），
        // 从配置恢复时若仍是 7，界面先切到常亮，避免显示"同步中"却只有键盘在变。
        if (_syncAll && _effect == BacklightModes.EffectAmbilight) _effect = 1;

        // 亮度：**这一档档案里记住的那一档**。
        //   · 编辑的就是键盘上这一套 ⇒ 亮度该跟 EC 走（真状态），交给 Update；
        //   · 编辑的是别的档 ⇒ EC 里的值属于"现在这档"，拿它显示会让四个档看着一模一样
        //     （用户 2026-11-19 报"亮度还是统一的"，根因就在这）。这里直接摆该档记忆值。
        if (!EditingLive && saved.Level is { } savedLevel)
        {
            _level = Math.Clamp((int)savedLevel, 0, 2);
            _levelWant = null;
            RenderLevel(_activeExtra is null ? _level : ActiveLevel);
        }

        // 独立灯珠：档案里没记过就摆白色**占位** —— EC 读不回它现在的颜色。
        // ⚠️ 不能借键盘当前色：那样预览会把键盘的青色画到 Logo 灯上，
        //    和下面那句"软件读不到这盏灯当前的颜色"自相矛盾（2026-12-03 截图发现）。
        foreach (var name in _lighting.Extras.Keys)
        {
            var rgb = name == "logo" ? saved.Logo : saved.Tail;
            _extraColors[name] = rgb?.ToArray() ?? [255, 255, 255];
            // 只有配置里真记过的才算"知道现在的颜色"（见 _extraKnown 的说明）
            if (rgb is not null) _extraKnown.Add(name); else _extraKnown.Remove(name);

            // 这一路自己的灯效（没记过 ⇒ 移除条目，表示"跟键盘那一档"）
            if ((name == "logo" ? saved.LogoEffect : saved.TailEffect) is { } ownEff) _extraEffects[name] = ownEff;
            else _extraEffects.Remove(name);

            // 这一路自己的亮度档（没记过 ⇒ 移除条目，表示"跟键盘那一档"）
            if ((name == "logo" ? saved.LogoLevel : saved.TailLevel) is { } ownLevel)
                _extraLevels[name] = Math.Clamp((int)ownLevel, 0, 2);
            else _extraLevels.Remove(name);
        }
        if (_activeExtra is not null) RenderLevel(ActiveLevel);

        _suppress = true;
        RenderEffectSelection();
        _suppress = false;

        SyncPreview();
        RenderZones();
        RenderSync();
        RenderPower();
        RenderExtras();
        RenderModes();
        SyncAutoOff((_lighting.OwnTimer,_lighting.Minutes,_lighting.OnLock));
    }

    // ================================================================ 渲染

    private void RenderZones()
    {
        // 顶栏那颗联动开关跟着当前编辑目标换。放在两个提前返回之前：
        // 识别变化把 _activeExtra 清空 / 当前目标还没色值时，布局也必须跟着换，
        // 不能停留在上一次的目标上（挂在 RenderMainView 里会被那两个 return 跳过）。
        RenderSyncLayout();

        // 有分区才画分区；没有分区（只有亮度的机型）时只要有一个独立灯珠就继续往下画色值
        if (_zones.Length > 0) _active = Math.Clamp(_active, 0, _zones.Length - 1);
        _lightingSurface.Sync();
        if (_zones.Length == 0 && _activeExtra is null) return;

        if (_zones.Length > 0)
        {
            for (var i = 0; i < _tabs.Count; i++)
                _tabs[i].IsOn = _activeExtra is null && i == _active;
        }
        foreach (var (name, tab) in _extraTabs) tab.IsOn = _activeExtra == name;

        // 色盘/色值跟着"当前在编辑谁"走：键盘分区，或者独立灯珠（Logo / 尾灯）
        int[]? rgb = _activeExtra is not null && _extraColors.TryGetValue(_activeExtra, out var extra)
            ? extra
            : _zones.Length > 0 ? _zones[_active] : null;
        if (_zoneName != null && _colorSample != null)
        {
            _zoneName.Text = _activeExtra switch
            {
                "logo" => "Logo", "tail" => Loc.T("尾灯"),
                _ when _zones.Length == 3 => Loc.T(new[] { "左区","中区","右区" }[_active]),
                _ => ZoneNames(_zones.Length)[_active]
            };
            if (rgb is {Length:>=3})
            {
                var color = Color.FromRgb((byte)rgb[0],(byte)rgb[1],(byte)rgb[2]);
                if (_colorSample.Background is not SolidColorBrush current || current.Color != color)
                    _colorSample.Background = Frozen(color);
            }
            else _colorSample.Background = null;
            if (rgb == null) HexText.Text = "";
        }
        if (rgb is null) return;

        RenderMainView();


        HexText.Text = "#" + rgb[0].ToString("X2") + rgb[1].ToString("X2") + rgb[2].ToString("X2");
        Wheel.SetColor(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));

        // 预设纯色：与当前区颜色相同的那颗标出来
        foreach (var (button, pures) in _pures)
            button.IsOn = pures[0] == rgb[0] && pures[1] == rgb[1] && pures[2] == rgb[2];
    }

    private bool? _renderedPower;

    private void RenderLevel(int? level)
    {
        _lightingSurface.Sync();
        _suppress = true;
        try
        {
            if (level is { } lv)
            {
                BrightValue.Text = lv switch { 0 => Loc.T("关闭"), 1 => "50%", 2 => "100%", _ => lv + "/2" };
                // 手指还按在滑块上时别回写（否则拖到一半被拽回去）
                if (!BrightSlider.IsMouseCaptureWithin) BrightSlider.Value = Math.Clamp(lv, 0, 2);
            }
            else
            {
                BrightValue.Text = Loc.T("读取中…");
            }
            if (LightSwitch.IsOn != _power) LightSwitch.IsOn = _power;
            if (_renderedPower != _power) RenderPower();
        }
        finally
        {
            _suppress = false;
        }
    }

    private void SyncPreview()
    {
        _lightingSurface.Sync();
    }

    /// <summary>
    /// 某颗独立灯珠此刻的灯效：自己设过就用自己那份；没设过跟键盘那一档 ——
    /// 但键盘是「流光溢彩」时不能跟（这一档 EC 不对灯珠实现），退回常亮。
    /// </summary>
    private long EffectForLight(string name) => BacklightLink.ActiveEffect(name, _effect, _extraEffects);

    /// <summary>色盘现在改的那个目标用哪个灯效（键盘分区 tab = 键盘那一档的灯效）。</summary>
    private long ActiveEffect => BacklightLink.ActiveEffect(_activeExtra, _effect, _extraEffects);

    /// <summary>
    /// 截图专用：`--ui-shot-target logo|tail` 让背光页开局就停在某颗独立灯珠上。
    ///
    /// 为什么需要：顶栏那颗联动开关是"选键盘 → 分区联动 / 选灯珠 → 灯珠联动"二选一的，
    /// 只拍键盘 tab 永远看不到灯珠那一格。截图实例本来就把写入口关着（`--device` 预览），
    /// 这里只改渲染状态，不写 EC。
    /// </summary>
    internal static string? ShotTarget;

    /// <summary>
    /// 三颗/四颗灯效按钮的选中态：跟着**当前编辑目标**走。
    /// 选 Logo 时显示 Logo 自己的那档，选尾灯显示尾灯的，回键盘再显示键盘的 ——
    /// 共用一份选中态的话，用户会以为"改了灯珠就是改了键盘"。
    /// </summary>
    private void RenderEffectSelection()
    {
        _lightingSurface.Sync();
        var on = ActiveEffect;
        foreach (var (code, button) in _effButtons) button.IsOn = code == on;
    }

    /// <summary>联动开关的显示。真值只来自 `presets.backlight.sync` / `sync_lights` / `sync_all`（写失败会拨回去）。</summary>
    private void RenderSync()
    {
        SyncSwitch.IsOn = _sync;
        LightSyncSwitch.IsOn = _syncLights;
        FullSyncSwitch.IsOn = _syncAll;
        // 全同步开启时两路联动也保持开启；仍允许单独关掉其中一路（会连带关闭全同步）
        SyncSwitch.IsEnabled = LightSyncSwitch.IsEnabled = !_syncBusy && _power;
        FullSyncSwitch.IsEnabled = !_syncBusy && _power;
    }

    /// <summary>
    /// 灯光总开关关闭时右栏可编辑部分置灰（原厂行为）：灯效、色盘、纯色、亮度滑块、
    /// 独立灯珠与联动开关全部禁用；只有灯光总开关本身可操作。
    /// </summary>
    private void RenderPower()
    {
        _renderedPower = _power;
        AutoOffCombo.IsEnabled = _power;
        var on = _power;
        foreach (var el in new UIElement[]
                 {
                     EffHost, Wheel, _swatchRow, BrightSlider, SecExtraLights,
                     ResetButton, SecSync, SecLightSync, SecAllSync,
                 })
            el.IsEnabled = on;
        RenderSync();
    }

    /// <summary>独立灯珠色块：颜色是真值，边框表示色盘当前在改哪一路。</summary>
    /// <remarks>
    /// ⚠️ 不再因为"键盘选了流光溢彩"而把灯珠置灰：每颗灯有**自己的灯效**
    /// （`logo_effect` / `tail_effect`），键盘那一档是什么都不影响这两颗能不能调。
    /// 只有这一路自己的灯效恰好是 7（老配置直接跟键盘）时 EC 才收不到命令，
    /// 那种情况由 <see cref="ApplyExtraLights"/> 那边跳过并记日志，不在界面上假装不能点。
    /// </remarks>
    private void RenderExtras()
    {
        foreach (var (name, tab) in _extraTabs)
        {
            tab.IsEnabled = true;
            tab.Opacity = 1;
        }
        foreach (var (name, button) in _extraButtons)
        {
            button.IsEnabled = true;
            button.Opacity = 1;
            if (!_extraColors.TryGetValue(name, out var rgb) || rgb.Length < 3) continue;
            button.Background = Frozen(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));
            button.BorderBrush = (Brush)FindResource(name == _activeExtra ? "AccBrush" : "LineBrush");
            var effectName = _effects.FirstOrDefault(e => e.Code == EffectForLight(name)).Name;
            button.ToolTip = $"{Loc.T(name == "logo" ? "Logo 灯" : "尾灯")} #{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}"
                             + (effectName is null ? "" : Loc.T(" · 灯效 ") + effectName)
                             + Loc.T(" · 点这里再用下方色盘改色");
        }
    }

    /// <summary>
    /// 底部那四颗模式按钮的显示（常驻，没有开关）：
    /// <b>● 当前</b> 只标系统现在所在的三档之一；<b>◆ 接管中</b> 表示"三个系统档都用这一套"。
    /// 选中态标出正在编辑的档案 —— 和系统当前档可以不同（给没在用的那档调色就是这种场景）。
    /// </summary>
    private void RenderModes()
    {
        foreach (var (key, chip) in _modeChips)
        {
            var isCurrent = key != "custom" && key == _lastCurMode;
            chip.State.Text = key == "custom"
                ? (_customOverride ? Loc.T("◆ 接管中") : " ")
                : (isCurrent ? Loc.T("● 当前") : " ");
            chip.Chip.IsOn = key == _editMode;
            chip.Chip.ToolTip = key == "custom"
                ? (_customOverride
                    ? Loc.T("正在接管：办公 / 游戏 / 狂暴三个系统档都用这一套（点任一系统档退出）")
                    : Loc.T("点它 = 三个系统档都用这一套灯效（等同原厂 CustomOverride）"))
                : isCurrent
                    ? Loc.T($"系统现在就在「{BacklightModes.Label(key)}」档 —— 点它编辑这一档的灯效")
                    : Loc.T($"编辑「{BacklightModes.Label(key)}」档的灯效（切到该档时才会用上）");
        }
    }

    /// <summary>
    /// 把**当前编辑这一档**的自动熄灭策略画到下拉上（`perf.modes[档].light`）。
    /// 这一档还没单独设过时显示「不自动熄灭」—— 默认就不该自己灭灯
    /// （2026-11-19 用户定），也不拿任何别的档 / 全局配置顶替。
    /// 配置里出现下拉没有的组合（手改 model.json，比如"闲置 7 分钟"）时**不硬塞一个最接近的档**：
    /// 清空选中并给 tooltip 让用户自己重选 —— 显示成"闲置 5 分钟"而实际跑 7 分钟，
    /// 是这一页最不该有的假信息。
    /// </summary>
    private void SyncAutoOff((bool Own,int Minutes,bool OnLock)? snapshot = null)
    {
        if (!_api.HasState) return;

        var (own, minutes, onLock) = snapshot ?? _api.ModeAutoOff(_editMode);
        var want = onLock ? LockCode : minutes;
        var scope = own
            ? Loc.T($"「{BacklightModes.Label(_editMode)}」档自己的设置")
            : Loc.T($"「{BacklightModes.Label(_editMode)}」档还没设过：默认不自动熄灭");

        _autoOffSyncing = true;
        try
        {
            ComboBoxItem? match = null;
            foreach (var item in AutoOffCombo.Items.OfType<ComboBoxItem>())
                if (item.Tag is int code && code == want) { match = item; break; }

            if (match is not null)
            {
                AutoOffCombo.SelectedItem = match;
                AutoOffCombo.ToolTip = Loc.T("不动键鼠就关掉背光，一有输入立刻恢复（不改亮度档位与配色）\n") + scope;
            }
            else
            {
                AutoOffCombo.SelectedIndex = -1;
                AutoOffCombo.ToolTip =
                    Loc.T($"配置里是「闲置 {minutes} 分钟」+ 锁屏{(onLock ? "熄" : "不熄")}（不在选项里），从上面选一个即可覆盖\n") + scope;
            }
        }
        finally
        {
            _autoOffSyncing = false;
        }
    }

    /// <summary>
    /// 主题变了（由 <see cref="MainWindow"/> 统一转发，页面自己不订 <see cref="UiTheme.Changed"/>，
    /// 原因见 <see cref="MainWindow.OnThemeChanged"/> 的注释）。
    /// </summary>
    public void ApplyTheme()
    {
        _lightingSurface.InvalidateVisual();
        RenderZones();
    }
}
