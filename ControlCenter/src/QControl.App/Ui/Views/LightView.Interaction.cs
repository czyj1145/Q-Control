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
    // ================================================================ 交互

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        // 无分区机型：tab 的 Tag 是灯珠名字（logo / tail）
        if (sender is CardButton { Tag: string name } && _extraColors.ContainsKey(name))
        {
            _activeExtra = name;
            // 灯效行跟着这颗灯**自己**的灯效走（流光溢彩对灯珠不生效，这里只摆三颗）
            RenderZones();
            SyncPreview();
            RenderEffectSelection();
            RenderExtras();
            RenderLevel(ActiveLevel);
            return;
        }
        if (sender is not CardButton { Tag: int index }) return;
        SelectZone(index);
    }

    /// <summary>
    /// 切"色盘接下来改哪一区"。**只改界面状态，不写 EC** —— 真正调色才写（见 <see cref="SetZoneColor"/>）。
    /// 两个入口共用：上方分区 tab、键盘示意图上点击分区。
    /// 顺带把色盘从独立灯珠（Logo / 尾灯）切回键盘分区 —— 用户点了键盘，意图已经很明显了。
    /// </summary>
    private void SelectZone(int index)
    {
        if (_zones.Length == 0) return;
        index = Math.Clamp(index, 0, _zones.Length - 1);
        if (_activeExtra is null && index == _active) return;

        _active = index;
        _activeExtra = null;
        RenderZones();
        SyncPreview();
        RenderEffectSelection();
        RenderExtras();
        RenderLevel(ActiveLevel);
    }

    /// <summary>点 Logo / 尾灯色块：色盘接下来改这一路，不写 EC（真正调色才写）。</summary>
    private void Extra_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !_extraColors.ContainsKey(name)) return;
        _activeExtra = name;
        RenderZones();
        SyncPreview();
        RenderEffectSelection();
        RenderExtras();
        RenderLevel(ActiveLevel);
    }

    private void Effect_Click(object sender, RoutedEventArgs e)
    {
        if ((_busy && !_acceptNextKeyboardEdit) || _syncBusy) return;
        if (sender is not CardButton { Tag: long code }) return;

        // 色盘指着某颗独立灯珠 ⇒ 这次只改**那一颗**的灯效：
        // 键盘三区与另一颗灯一个字节都不碰（共用一份灯效就是"改 Logo 带动尾灯"）。
        if (_activeExtra is { } extra)
        {
            _extraEffects[extra] = code;
            SyncPreview();
            RenderEffectSelection();
            RenderExtras();
            var label = extra == "logo" ? Loc.T("Logo 灯") : Loc.T("尾灯");
            var name = _effects.FirstOrDefault(x => x.Code == code).Name ?? code.ToString();
            _ = ApplyLightsAsync(Loc.T($"{label}灯效「{name}」已下发"), extra);
            return;
        }

        _effect = code;
        SyncPreview();
        RenderEffectSelection();
        SubmitKeyboardEdit(Loc.T($"灯效「{_effects.FirstOrDefault(x => x.Code == code).Name}」已下发"),
            force: _lighting.Extras.Count > 0);
    }

    private void SubmitKeyboardEdit(string message, bool force = false, int? address = null)
    {
        if (!_busy) _ = ApplyAsync(message, force: force, address: address);
        else if (_acceptNextKeyboardEdit && !force)
        {
            var edit = new BacklightEdit(message, address);
            _nextKeyboardEdit = _nextKeyboardEdit?.Merge(edit) ?? edit;
        }
    }

    private void Pure_Click(object sender, RoutedEventArgs e)
    {
        if (_busy && !_acceptNextKeyboardEdit) return;
        var match = _pures.FirstOrDefault(p => ReferenceEquals(p.Button, sender));
        if (match.Rgb is null) return;
        SetZoneColor(match.Rgb, commit: true);
    }

    private void OnWheelPicked(int r, int g, int b, bool commit)
        => SetZoneColor([r, g, b], commit);

    private void PreviewColor(int[] rgb,bool commit)
    {
        if (commit)
        {
            RenderZones();
            RenderExtras();
            return;
        }
        _lightingSurface.Sync();
        _colorSample!.Background = Frozen(Color.FromRgb((byte)rgb[0],(byte)rgb[1],(byte)rgb[2]));
        HexText.Text = $"#{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}";
    }

    /// <summary>改「当前区」的颜色。commit=false 只改本地预览（拖动中），true 才写 EC。</summary>
    private void SetZoneColor(int[] rgb, bool commit)
    {
        if (_syncBusy) return;
        // 没有分区、也没有独立灯珠 ⇒ 这台机器根本没有可调的颜色
        if (_zones.Length == 0 && _activeExtra is null) return;

        // 色盘正在改独立灯珠：神光同步关着时只动这一路（或灯珠联动两颗），键盘表不碰；
        // 神光同步开着时键盘分区、Logo 与尾灯全部同色并一起下发。
        if (_activeExtra is { } extra)
        {
            _extraColors[extra] = [rgb[0], rgb[1], rgb[2]];
            // 灯珠联动：两颗灯同色（**不是**键盘的「分区联动」：键盘那一档可能是流光溢彩，
            // 灯珠没有这档灯效，混用一个开关会把键盘色硬塞给不可彩的那两颗）
            if (_syncLights || _syncAll)
                foreach (var name in _extraColors.Keys.ToList())
                {
                    _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
                    _extraKnown.Add(name);
                }
            if (_syncAll)
                for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
            PreviewColor(rgb,commit);
            if (!commit || _busy) return;
            // 用户亲手给这一路选过色 ⇒ 从此它就是"我们知道的那个颜色"，
            // 后面的亮度 / 灯效批量下发可以带着它一起走（见 _extraKnown）。
            _extraKnown.Add(extra);
            if (_syncAll)
            {
                _ = ApplyAsync(Loc.T($"神光同步为 {HexText.Text}"));
                return;
            }
            // ⚠️ 联动关着时只写这一颗（连它自己的灯效一起带下去）：走键盘那条下发会把
            //    三区 + 另一颗灯重新写一遍，而 `effect` 又是键盘那一档的 —— 那正是
            //    "改 Logo 带动尾灯"的来源。联动开着则两颗都要发：上面已把两颗都预览成新色，
            //    后端"点哪颗只写哪颗"，漏发一颗就是"开关说同色、灯却不同色"。
            var targets = BacklightLink.WriteTargets(_syncLights, extra, _extraColors.Keys);
            _ = ApplyLightsAsync(Loc.T($"{(extra == "logo" ? "Logo 灯" : "尾灯")}颜色 {HexText.Text}"), targets);
            return;
        }

        if (_sync || _syncAll)
        {
            // 联动：拖色盘时**所有分区一起预览**（松手才写 EC），松手后一次三区连发。
            // 预览不同步的话，用户会以为只有当前区在变，直到松手才"跳"成全色。
            for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
            if (_syncAll)
                foreach (var name in _extraColors.Keys.ToList())
                {
                    _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
                    _extraKnown.Add(name);
                }
        }
        else
        {
            _zones[_active] = [rgb[0], rgb[1], rgb[2]];
        }

        PreviewColor(rgb,commit);
        if (!commit) return;
        // 记录松手时的硬件地址，等上一笔完成时用户可能已经选中了另一区。
        int? target = !_sync && !_syncAll && _lighting.Zones.Length == _zones.Length
            ? _lighting.Zones[_active] : null;
        SubmitKeyboardEdit(_syncAll
            ? Loc.T($"神光同步为 {HexText.Text}")
            : _sync
                ? Loc.T($"{_zones.Length} 个分区联动为 {HexText.Text}")
                : Loc.T($"背光颜色 {HexText.Text}"), address: target);
    }

    /// <summary>
    /// 切"编辑哪一套"：前三颗系统档**只载入配色，不写 EC**；
    /// 第四颗「自定义」就是接管开关 —— 点它 = 三个系统档都用这一套（原厂 CustomOverride）。
    /// ⚠️ 接管时重放的是 **custom 档案本身**，不拿当前灯色覆盖它（原厂点 Custom 的语义，见 SetCustomAsync）。
    /// 反过来点任一系统档 = 退出接管，后端立刻把当前系统档自己的灯效写回来。
    ///
    /// 与 CCLite 的差别：它点哪个档案按钮就当场写键盘；我们给前三档留了"只换编辑目标"，
    /// 没人要求的写一条都不发。
    /// </summary>
    private void ModeChip_Click(object sender, RoutedEventArgs e)
    {
        if (_customBusy || _busy || _syncBusy) return;
        if (sender is not CardButton { Tag: string key }) return;

        if (key == "custom")
        {
            if (_customOverride && _editMode == "custom") return;
            _ = SetCustomAsync(true);
            return;
        }

        if (_customOverride)
        {
            // 退出接管是**业务动作**（要重放当前系统档），不能只改本地编辑目标
            _ = SetCustomAsync(false, editAfter: key);
            return;
        }

        if (key == _editMode) return;

        _editMode = key;
        LoadFromPresets();

        Toast(key == _lastCurMode
                ? Loc.T($"正在编辑「{BacklightModes.Label(key)}」档（当前档）：改动会直接下发到键盘")
                : Loc.T($"正在编辑「{BacklightModes.Label(key)}」档：改动会记进这一档，切到该档时才用上"), true);
    }

    /// <summary>
    /// 接管开关的后端动作（由「自定义」按钮 / 点回系统档触发；写路径与按模式重放同源）。
    /// ⚠️ 原厂行为：点 Custom = 加载 Custom 自己的档案（出厂默认白/常亮/50%），
    /// **不是**把当前键盘灯色存进 Custom。后端只在 Custom 档案从来没建过时补一份原厂默认值，
    /// 绝不读当前配色播种。关闭时立刻回到当前系统档。
    /// </summary>
    /// <param name="want">true=接管（三档同一套）/ false=退出接管。</param>
    /// <param name="editAfter">退出接管后要把编辑目标放在哪一档；null=跟随当前系统档。</param>
    private async Task SetCustomAsync(bool want, string? editAfter = null)
    {
        _customBusy = true;
        _customOverride = want;              // 先按用户意图显示，失败再拨回去
        RenderModes();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/backlight/custom-override",
                new JsonObject { ["on"] = want }));
            // ⚠️ 两种失败要分开（2026-11-26 审查）：
            //   · `ok:false`   = 配置没保存（model.json 写不进去）⇒ 开关拨回去；
            //   · `applied:false` = 配置**已保存**，只是这次没下发（EC 写总闸关着 /
            //     这一档还没有档案）⇒ 开关必须留在用户选的位置，把原因说清就行。
            //   以前一律按失败拨回去，于是配置 true、界面 false，下次读配置又变 true。
            var saved = result.Raw?["ok"] is not JsonValue ov || !ov.TryGetValue<bool>(out var b) || b;
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue<string>(out var s) ? s : null;
            if (!result.Ok || !saved)
            {
                _customOverride = !want;
                RenderModes();
                Toast(!result.Ok ? result.Why(Loc.T("自定义接管没保存")) : note ?? Loc.T("「自定义」这一档没能切换"), false);
                return;
            }
            var applied = result.Raw?["applied"] is not JsonValue av
                          || !av.TryGetValue<bool>(out var ap) || ap;

            _customOverride = want;
            _editMode = want ? "custom" : editAfter;
            LoadFromPresets();

            if (!applied)
            {
                // 开关照留（配置已经是用户要的值），但别装作键盘已经变了
                Toast((note ?? Loc.T("已保存，但这次没能下发到键盘"))
                      + Loc.T("；重开「EC 控制」总闸时会补一次"), false);
                return;
            }

            Toast(want
                ? Loc.T("已接管：办公 / 游戏 / 狂暴三个系统档都用「自定义」档案这一套")
                : editAfter is not null
                    ? Loc.T($"已退出接管：三档恢复各自灯效，正在编辑「{BacklightModes.Label(editAfter)}」档案")
                    : Loc.T("已退出接管：切系统档恢复各档自己的灯效"), true);
        }
        finally
        {
            _customBusy = false;
        }
    }

    /// <summary>
    /// 灯光总开关（原厂「灯光」）：不是把亮度档位设成 0，而是写灯效码 0 锁定整条灯路。
    /// 关闭后 Fn+2 亮度键也点不亮；再打开时恢复关灯前记住的亮度档位与配色。
    /// 关闭期间右栏其它控件置灰（原厂行为）。
    /// </summary>
    private void Light_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncBusy || _suppress) return;
        var want = !_power;

        if (want)
        {
            // 非当前档时 _level 是这一档的记忆值，亮着就直接用它；关着才退回"关灯前那档"
            _level = _level > 0 ? _level : (_lastLevel > 0 ? _lastLevel : 2);
        }
        else if (EditingLive)
        {
            // 「关灯前记住的档位」只属于键盘上这一套：给别的档设开关不该污染它
            _lastLevel = _level > 0 ? _level : 2;
        }

        _power = want;
        _suppress = true;
        LightSwitch.IsOn = want;
        _suppress = false;
        RenderLevel(ActiveLevel);
        _ = TogglePowerAsync(want);
    }

    private async Task TogglePowerAsync(bool want)
    {
        _busy = true;
        try
        {
            var body = new JsonObject { ["enabled"] = want };
            if (want) body["level"] = _level;
            var res = await Task.Run(() => _api.Post("/api/ec/backlight", body));
            if (!res.Ok)
            {
                _power = !want;
                _suppress = true;
                LightSwitch.IsOn = _power;
                _suppress = false;
                RenderLevel(ActiveLevel);
                Toast(res.Why(Loc.T("背光写入失败")), false);
                return;
            }
            if (want)
            {
                _levelWant = _level;
                _levelWantAt = Environment.TickCount64;
            }
            RenderLevel(ActiveLevel);
            Toast(want ? Loc.T("灯光总开关已打开") : Loc.T("灯光总开关已关闭，背光已锁定"), true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Bright_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        var value = (int)Math.Round(BrightSlider.Value);
        _lightingSurface.Sync();
        BrightValue.Text = value switch { 0 => Loc.T("关闭"), 1 => "50%", _ => "100%" };

        if (_activeExtra is { } name)
        {
            // 正在编辑 Logo / 尾灯：改的是这一颗自己的档位，键盘档不动
            _extraLevels[name] = value;
            _brightTarget = name;
            ScheduleBrightWrite();
            return;
        }

        _level = value;
        if (EditingLive && _level > 0) _lastLevel = _level;
        _brightTarget = null;

        // ⚠️ **立刻**占住"待确认"窗口，不能等 ApplyAsync。
        //    等待期间只要来一拍快照（500ms 一拍），Update() 就会把 _level 改回 EC 里的旧档位，
        //    滑块自己跳回 100%，随后那次写又用被改过的 _level 发出去 —— 实测就是
        //    「拨到 50% 会回弹成 100%」，而且还是**有时候**（看快照是否正好落在窗口里）。
        //    占住之后 Update() 会拿 _levelWant 覆盖显示，且**不会**改 _level。
        _levelWant = _level;
        _levelWantAt = Environment.TickCount64;

        ScheduleBrightWrite();
    }

    /// <summary>
    /// 拖滑块时不要每一格都下发（一条背光命令 ~46ms 且 0.2s 节流），
    /// 停手 100ms 再写一次。用 DispatcherTimer 而不是 Task.Delay：它在 UI 线程上跑，
    /// 页面关掉后自然不再触发。
    /// </summary>
    private void ScheduleBrightWrite()
    {
        _brightTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _brightTimer.Stop();
        _brightTimer.Tick -= BrightTimer_Tick;
        _brightTimer.Tick += BrightTimer_Tick;
        _brightTimer.Start();
    }

    private void BrightTimer_Tick(object? sender, EventArgs e)
    {
        _brightTimer?.Stop();
        if (!IsLoaded) return;
        if (BrightSlider.IsMouseCaptureWithin || _busy || _syncBusy)
        {
            // 上一次写还没回来：别把这一格的拖动丢掉，忙完再提交一次
            //（与关于页触发温度滑块的 debounce 同一个处理）。
            _brightTimer?.Start();
            return;
        }
        if (_brightTarget is { } name)
        {
            // 只写点名的那颗灯（带它自己的档位），键盘三区与另一颗灯不碰
            _ = ApplyLightsAsync(Loc.T($"背光档位 {LevelFor(name)}"), name);
            return;
        }
        _ = ApplyAsync(Loc.T($"背光档位 {_level}"), force: true, brightnessOnly: true);
    }

    /// <summary>
    /// **键盘分区联动**（原厂「神光同步」）。只管键盘三区 —— Logo / 尾灯是另一颗开关
    /// （<see cref="LightSync_Click"/>）：键盘有流光溢彩、灯珠没有，两条灯路的语义不一样。
    ///
    /// 打开 = 立刻把当前区的颜色铺到所有分区并下发一次，然后才把 `sync` 落盘 ——
    /// 顺序不能反：先落盘的话，EC 写失败会留下"配置说联动、灯还是各是各的"，
    /// 下次进页面开关是亮的、灯却不同色。写失败就拨回去并说明。
    /// 关闭 = 只落盘（灯保持现状，各区从这里开始各自独立）。
    /// </summary>
    private void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy || _zones.Length < 2 || _activeExtra is not null) return;
        var want = !_sync;
        if (!want)
        {
            // 全同步时两路联动都会打开；关掉任一路时全同步不再成立，一并关掉。
            _ = ChangeSyncAsync("sync", false,
                extraFlags: _syncAll ? new Dictionary<string, bool> { ["sync_all"] = false } : null);
            return;
        }

        // 写失败要把本地铺色退回去，否则开关关着、色盘却显示全体同色。
        var before = _zones.Select(z => (int[])z.Clone()).ToArray();
        var rgb = _zones[_active];
        for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
        RenderZones();
        _ = ChangeSyncAsync("sync", true, () => ApplyAsync(null, force: true, zonesOnly: true),
            () => _zones = before);
    }

    /// <summary>
    /// **灯珠联动**（`presets.backlight.sync_lights`）：Logo 与尾灯同色。
    ///
    /// 与键盘那条完全独立：键盘在流光溢彩时它的颜色本来就不该被拖到灯珠上
    /// （那颗灯效灯珠不支持，写下去只会"点了没反应"）；反过来灯珠同色也不该改键盘。
    /// 打开时以**当前正在编辑的那颗灯**为准（没选就取第一颗）铺给两颗。
    /// </summary>
    private void LightSync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy || _extraColors.Count < 2 || _activeExtra is null) return;
        var want = !_syncLights;
        if (!want)
        {
            _ = ChangeSyncAsync("sync_lights", false,
                extraFlags: _syncAll ? new Dictionary<string, bool> { ["sync_all"] = false } : null);
            return;
        }

        // 同上：写失败时颜色 / "已知颜色"标记都要退回，不能只拨回开关。
        var before = _extraColors.ToDictionary(kv => kv.Key, kv => (int[])kv.Value.Clone(), StringComparer.Ordinal);
        var beforeKnown = new HashSet<string>(_extraKnown, StringComparer.Ordinal);
        var beforeEffects = new Dictionary<string, long>(_extraEffects, StringComparer.Ordinal);
        var rgb = _activeExtra is { } cur && _extraColors.TryGetValue(cur, out var pick)
            ? pick
            : _extraColors.Values.First();
        foreach (var name in _extraColors.Keys.ToList())
        {
            _extraColors[name] = rgb.ToArray();
            _extraKnown.Add(name);       // 用户按了联动 ⇒ 两路都按这个颜色写
        }
        RenderZones();
        RenderExtras();
        _ = ChangeSyncAsync("sync_lights", true, () => ApplyLightsAsync(null, _extraColors.Keys.ToArray()),
            () =>
            {
                foreach (var (name, color) in before) _extraColors[name] = color;
                _extraKnown.Clear();
                foreach (var name in beforeKnown) _extraKnown.Add(name);
                _extraEffects.Clear();
                foreach (var (name, effect) in beforeEffects) _extraEffects[name] = effect;
            });
    }

    /// <summary>
    /// **神光同步**（全同步总开关，`presets.backlight.sync_all`）：在原有分区联动 / 灯珠联动之外，
    /// 再提供一颗统一开关 —— 开启后调任意一路颜色，键盘分区、Logo 灯与尾灯全部同色。
    /// 开启时以当前正在编辑那一路的颜色铺满全部目标并一次下发，然后才落盘；失败退回预览。
    /// 关闭只落盘（灯保持现状，回到各分区 / 灯珠联动各自的开关状态）。
    /// </summary>
    private void FullSync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy) return;
        if (_zones.Length + _extraColors.Count < 2) return;
        var want = !_syncAll;
        if (!want)
        {
            // 关闭全同步只关总开关：两路联动保持开启，仍是各自范围内的持续联动。
            _ = ChangeSyncAsync("sync_all", false,
                extraFlags: new Dictionary<string, bool> { ["sync"] = true, ["sync_lights"] = true });
            return;
        }

        // 原厂对流光溢彩只写键盘三区，对 Logo / 尾灯一个字节都不发；
        // 全同步期间把它换成灯珠也能用的常亮，关闭后用户可再选回流光溢彩。
        var effectBefore = _effect;
        if (effectBefore == BacklightModes.EffectAmbilight) _effect = 1;

        var rgb = _activeExtra is { } cur && _extraColors.TryGetValue(cur, out var picked)
            ? picked
            : _zones.Length > 0 ? _zones[_active] : _extraColors.Values.FirstOrDefault();
        if (rgb is null) return;

        var beforeZones = _zones.Select(z => (int[])z.Clone()).ToArray();
        var beforeExtras = _extraColors.ToDictionary(kv => kv.Key, kv => (int[])kv.Value.Clone(), StringComparer.Ordinal);
        var beforeKnown = new HashSet<string>(_extraKnown, StringComparer.Ordinal);

        for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
        foreach (var name in _extraColors.Keys.ToList())
        {
            _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
            _extraKnown.Add(name);
        }
        RenderZones();
        RenderExtras();
        _ = ChangeSyncAsync("sync_all", true, () => ApplyAsync(null, force: true, syncAll: true),
            extraFlags: new Dictionary<string, bool> { ["sync"] = true, ["sync_lights"] = true },
            restorePreview: () =>
            {
                _zones = beforeZones;
                foreach (var (name, color) in beforeExtras) _extraColors[name] = color;
                _extraKnown.Clear();
                foreach (var name in beforeKnown) _extraKnown.Add(name);
                _effect = effectBefore;
            });
    }

    /// <summary>
    /// 只把联动开关落盘（`presets.backlight.&lt;key&gt;`，按节合并写，不碰 zones / effect）。
    /// 失败一律把开关拨回真值 —— 停在用户点出来的样子等于告诉他"设置成功了"。
    /// </summary>
    private async Task ChangeSyncAsync(string key, bool on, Func<Task<bool>>? applyColor = null,
        Action? restorePreview = null, IReadOnlyDictionary<string, bool>? extraFlags = null)
    {
        var label = key switch
        {
            "sync_all" => Loc.T("神光同步"),
            "sync_lights" => Loc.T("灯珠联动"),
            _ => Loc.T("分区联动"),
        };
        // 一次落盘整节：全同步开启时把两路联动一起打开；关掉任一路时把全同步一起关掉。
        var patch = new JsonObject { [key] = on };
        if (extraFlags is not null)
            foreach (var (flag, value) in extraFlags) patch[flag] = value;
        var body = new JsonObject
        {
            ["path"] = new JsonArray("backlight"),
            ["value"] = patch,
        };

        _syncBusy = true;
        RenderSync();
        try
        {
            ActResult saved = default;
            var outcome = await BacklightLink.ChangeAsync(applyColor, async () =>
            {
                saved = await Task.Run(() => _api.Post("/api/model/preset", body));
                return saved.Ok;
            });
            switch (outcome)
            {
                case LinkOutcome.Saved:
                    foreach (var (flag, value) in patch)
                    {
                        if (value is not JsonValue jv || !jv.TryGetValue<bool>(out var enabled)) continue;
                        switch (flag)
                        {
                            case "sync_all": _syncAll = enabled; break;
                            case "sync_lights": _syncLights = enabled; break;
                            case "sync": _sync = enabled; break;
                        }
                    }
                    Toast(label + (on ? Loc.T("已开启") : Loc.T("已关闭")), true);
                    break;
                case LinkOutcome.ColorFailed:
                    restorePreview?.Invoke(); // 下发函数已经说明错误
                    break;
                case LinkOutcome.SettingFailed:
                    var reason = saved.Why(Loc.T("联动开关保存失败"));
                    Toast(applyColor is null ? Loc.T($"{label}设置未更改：{reason}")
                        : Loc.T($"本次配色已应用到所选档位，{label}未开启：{reason}"), false);
                    break;
            }
        }
        finally
        {
            _syncBusy = false;
            Update(_status);
            RenderZones();
            RenderExtras();
            RenderEffectSelection();
            SyncPreview();
            LayoutEffects();
            RenderSync();
            RenderPower();
        }
    }

    /// <summary>
    /// 自动熄灭下拉改了：写进**当前编辑这一档**的灯效档案（`perf.modes[档].light` 的两个键，
    /// 一次落盘）。四个 chip 各有自己的一份策略 —— 切到哪一档就按哪一档的来，
    /// 与配色档案完全同一套口径（2026-11-19 用户要求）。
    /// </summary>
    private void AutoOff_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_autoOffSyncing || _autoOffBusy) return;
        if (AutoOffCombo.SelectedItem is not ComboBoxItem item || item.Tag is not int code) return;

        var onLock = code == LockCode;
        var minutes = code > 0 ? code : 0;

        var body = new JsonObject
        {
            ["mode"] = _editMode,
            ["minutes"] = minutes,
            ["on_lock"] = onLock,
        };

        var label = BacklightModes.Label(_editMode);
        var message = code switch
        {
            0 => Loc.T($"已关闭「{label}」档的背光自动熄灭"),
            LockCode => Loc.T($"「{label}」档：锁屏 / 睡眠时熄背光，解锁后恢复"),
            _ => Loc.T($"「{label}」档：键鼠闲置 {minutes} 分钟后熄背光，一动就恢复"),
        };
        _ = SaveAutoOffAsync(body, message);
    }

    /// <summary>
    /// 写某一档的自动熄灭策略（`/api/backlight/auto-off`）。
    /// 失败必须把下拉拨回真值 —— 停在用户点出来的样子等于告诉他"设置成功了"。
    /// </summary>
    private async Task SaveAutoOffAsync(JsonObject body, string okMessage)
    {
        _autoOffBusy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/backlight/auto-off", body));
            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("自动熄灭没保存")), false);
                return;
            }

            // 改的是别的档 ⇒ 说明这次只记进那一档，现在的行为不变（免得用户以为立刻就生效了）
            var live = result.Raw?["live"] is JsonValue lv && lv.TryGetValue<bool>(out var b) && b;
            Toast(live ? okMessage : okMessage + Loc.T("（切到该档才生效）"), true);
        }
        finally
        {
            _autoOffBusy = false;
            SyncAutoOff();
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncBusy) return;
        var mode = _editMode ?? LiveKey;
        if (_lighting.Extras.Count == 0 && _zones.Length == _lighting.Zones.Length &&
            OemLedFormat.ResetProfile(_status?.Device?.Id, mode, _lighting.Zones) is { } profile &&
            _effects.Any(e => e.Code == profile.Effect))
        {
            _brightTimer?.Stop();
            _zones = _lighting.Zones.Select(addr => profile.Zones.Single(z => z.Addr == addr).Rgb).ToArray();
            _effect = profile.Effect;
            _level = profile.Level;
            if (_level > 0) _lastLevel = _level;
            RenderEffectSelection();
            RenderZones();
            RenderLevel(_level);
            SyncPreview();

            var effect = _effects.First(e => e.Code == _effect).Name;
            var message = $"{Loc.T("恢复默认")} · {BacklightModes.Label(mode)} · {effect} · {_level * 50}%";
            Task<bool> ApplyDefault() => ApplyAsync(message, force: true, zonesOnly: true);
            // 原厂恢复后清除 SltAll。先下发成功再取消联动，避免失败时误改开关。
            if (_sync || _syncAll)
                _ = ChangeSyncAsync("sync", false, ApplyDefault,
                    extraFlags: _syncAll ? new Dictionary<string, bool> { ["sync_all"] = false } : null);
            else
                _ = ApplyDefault();
            return;
        }
        // 没有分区的机型（只有亮度）别凭空造一条分区出来
        if (_zones.Length > 0)
            _zones = Enumerable.Repeat(new[] { 255, 255, 255 }, _zones.Length).ToArray();
        foreach (var name in _extraColors.Keys.ToList()) _extraColors[name] = [255, 255, 255];
        // 「恢复默认」= 用户明确要求把这盏灯变白 ⇒ 从此算"知道颜色"，可以跟着批量下发
        foreach (var name in _extraColors.Keys.ToList()) _extraKnown.Add(name);
        // 灯效也回常亮（每颗灯自己的那份一起清成 1，别留下别的档的呼吸/循环）
        foreach (var name in _extraColors.Keys.ToList()) _extraEffects[name] = 1;
        // 亮度也回 100%（灯珠各自的档位一起回到 2；不删条目：删了后端会沿用配置里旧的 logo_level）
        foreach (var name in _extraColors.Keys.ToList()) _extraLevels[name] = 2;
        _effect = 1;
        _level = 2;
        _lastLevel = 2;
        foreach (var (code, button) in _effButtons) button.IsOn = code == _effect;
        RenderZones();
        RenderExtras();
        RenderLevel(ActiveLevel);
        SyncPreview();
        _ = ApplyAsync(Loc.T($"已恢复默认（{_zones.Length} 个分区白色")
                       + (_extraColors.Count > 0 ? Loc.T(" + 独立灯珠白") : "") + Loc.T(" · 常亮 · 100%）"), force: true);
    }
}
