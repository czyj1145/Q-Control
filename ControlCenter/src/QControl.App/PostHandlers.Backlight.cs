using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.Core.Model;

namespace QControl.App;

internal static partial class PostHandlers
{
    /// <summary>
    /// 背光。两套形态：
    ///   · `zones: [{addr, rgb:[r,g,b]}]` —— 三分区染色（优先）
    ///   · `level` + `r/g/b` + 可选 `addr` / `effect` —— 整条灯带
    /// 写成功后把用户选的颜色/地址/灯效记进 `presets.backlight`，重启后仍生效。
    /// </summary>
    private static ApiResponse EcBacklight(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["enabled"] is null && body["zones"] is null && !NamesExtraLight(body)
            && body["level"] is null && body["effect"] is null && body["addr"] is null
            && body["brightness"] is null && body["r"] is null && body["g"] is null && body["b"] is null)
            return BadRequest("缺少背光参数");

        // 档案声明"这台机器的键盘背光不接管"（`ec.backlight_mode: none`，现场机型：隐星 G15）
        // ⇒ 一句说清、一个字节都不发。下发口（EcHal.SetBacklight）也会挡，但那已经是在
        // 一次可能致命的写之前 —— 这里挡得早，界面/脚本能直接拿到原因。
        if (!st.Current.BacklightWritable)
            return BadRequest("这台机器的键盘背光不接管（0x0100 会让它的 EC 卡住），"
                              + "控制中心不写背光；键盘亮度请用 Fn 键或原厂控制中心调");

        // 灯光总开关（`enabled`）：关闭时写灯效码 0 锁定（FN+2 亮度键也点不亮），
        // 打开时按当前档位恢复档案里的颜色 / 灯效。与亮度 0 档是两个状态。
        if (BoolOf(body["enabled"]) is { } power)
        {
            var lv = OptRoundInt(body["level"]) ?? (st.EcBacklightLevelNow() is { } cur and > 0 ? cur : 2);
            return Guarded(() =>
            {
                var receipt = new JsonObject { ["ok"] = true, ["enabled"] = power };
                var err = st.SetBacklightPower(power, lv, receipt);
                return err is null ? receipt : FailObj(err);
            }, out _);
        }

        // 总开关关着：其它调色 / 亮度请求一律拒绝，别在锁定时改档案或写半状态。
        if (BoolOf(st.Model.Get("backlight", "enabled")) is false)
            return Ok(FailObj("灯光总开关已关闭，背光已锁定"));

        // ⚠️ 缺 `level` **绝不能当成 0**：0 = 关灯，而且紧接着的 MirrorBacklightProfile
        //    会把这个 0 永久写进该档档案 ⇒ 以后每次切到这档都是黑的（只能手动再拖亮度）。
        //    文档里 `zones` 形态本来就不要求 level，脚本按文档发一次就踩。
        //    没给 ⇒ 沿用 EC 当前亮度；但当前是 0（灯正关着，可能只是自动熄灯）也不算，
        //    退到 2（高亮）—— 否则"改个颜色"会把关灯状态一起固化进档案。
        var level = OptRoundInt(body["level"])
                    ?? (st.EcBacklightLevelNow() is { } now and > 0 ? now : 2);
        var effect = OptInt(body["effect"]);

        // ⚠️ 编辑的不是「键盘上现在这一档」⇒ **只记档案，EC 一个字节都不写**。
        //    2026-11-19 用户报的就是这个：在背光页选「游戏」chip 调色、系统还在「办公」，
        //    键盘当场变色了。切到那一档时由按模式重放负责下发（AppState.BacklightFollow）。
        if (BacklightModes.Key(Str(body["mode"])) is { } editMode && !st.IsLiveBacklightMode(editMode))
            return Ok(StoreBacklightForModeOnly(st, body, editMode, effect));

        // 键盘没有分区、只有独立灯珠的机型（`ec.backlight_mode: brightness`，例：ZERO NLZE 退路）：
        // 请求里不会带 `zones`（界面没有分区可发），能写的只有 logo / 尾灯两路。
        // 亮度 / 灯效随这两条写下去（0x0100 的 level 与 effect 是 LED 引擎的全局参数）。
        // ⚠️ 必须排在老形态之前：老形态要求 body 里带 addr/r/g/b，界面根本不会给。
        // 三区机型在背光页点了 LOGO / 尾灯那颗 tab 调色也一样走这里：只写点名的那一颗，
        // 键盘三区与另一颗灯一个字节都不碰（改 Logo 不该带跑尾灯，2026-12-04）。
        if (body["zones"] is not JsonArray givenZones || givenZones.Count == 0)
        {
            if (st.Current.ExtraLightAddrs.Count > 0
                && (st.Current.BacklightBrightnessOnly || NamesExtraLight(body)))
                return EcBacklightLightsOnly(st, body, level, effect);

            // 点名了灯珠但这台机器没声明（别的机型的脚本 / 手搓请求）⇒ 明说一句。
            // ⚠️ 不许掉进下面那条"整条灯带"老路径：那会拿 addr 6 去写，改的是键盘。
            if (NamesExtraLight(body))
                return BadRequest("这台机器没有声明 Logo / 尾灯（ec.kb_extra_lights）");
        }

        if (body["zones"] is JsonArray zarr && zarr.Count > 0)
        {
            var zones = new List<(int Addr, int[] Rgb)>();
            foreach (var z in zarr)
            {
                if (z is not JsonObject zo) continue;
                if (Num(zo["addr"]) is not { } addr) continue;
                var rgb = (zo["rgb"] as JsonArray)?.Select(x => (int)(Num(x) ?? 0)).ToArray()
                          ?? [255, 255, 255];
                zones.Add(((int)addr, rgb));
            }
            if (zones.Count == 0) return BadRequest("zones 里没有合法的 {addr, rgb}");

            // 界面日常调色：**只写颜色真的变了的区**（一次单区调色 = 1 条命令 ≈ 46ms，
            // 直接变；写三条会让 EC 重刷三次 LED 引擎，肉眼看到"闪几下"）。
            // `force: true` = 全写：恢复默认 / 全部同色 / 采集探针这类"要绝对对齐"的动作，
            // 以及在别的进程动过灯之后手动刷一遍。
            var force = Flag(body, "force");

            // 独立灯珠（Logo / 尾灯）：只有机型档案声明了才存在。显式带了颜色就写；
            // force（灯效/亮度变化、恢复默认）则用已存的颜色一起重写，
            // 否则改了 effect/level 后只有键盘变、独立灯珠还停在旧灯效上。
            // ⚠️ 每一路都带上**它自己的**灯效（`logo_effect` / `tail_effect`），
            //    别拿键盘那一档的顶上去 —— 那正是"改 Logo 带动尾灯"的来源。
            var extraBody = new JsonObject();
            var zonesOnly = Flag(body, "zones_only");
            foreach (var name in zonesOnly ? Enumerable.Empty<string>() : st.Current.ExtraLightAddrs.Keys)
                CopyLight(st, body, name, extraBody, allowSaved: force);

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var res2 = Guarded(() =>
            {
                var brightnessOnly = force && Flag(body, "brightness_only")
                    && st.CanWriteBrightnessOnly(level, effect, zones);
                var z = st.Ec.SetBacklightZones(
                    level, zones, effect, skipUnchanged: !force, systemProduct: st.SystemProduct,
                    brightnessOnly: brightnessOnly);
                // 独立灯珠同一条规矩：颜色/档位/灯效没变的**一条都不发**
                //（一次键盘调色原本要连发三条 0x0100，多出来的两条只是在挤 EC 的 LED 握手）。
                st.ApplyExtraLights(extraBody, level, effect, force);
                // 我们自己写了 EC ⇒ 接下来一两拍的亮度变化不认成 FN 键（见 BacklightLevelWatch）
                st.MarkBacklightEcWrite();
                return z;
            }, out var zout);
            if (OkOf(zout))
            {
                // ⚠️ 重建 zones 的规矩（两个坑都踩过）：
                //   ① **保留 name**（A/B/C）—— 旧实现每下发一次颜色就丢掉 name；
                //   ② **以旧表打底**，只改请求里点名的地址。以前是"拿请求的 zones 整表重建"，
                //      于是只发一个地址就把三区配置砍成一区 —— 2026-11-14 采集事故是这个症状，
                //      2026-11-15 我自己用探针发单区请求又踩了一次。
                //   合并规则在 BacklightZones.Apply（纯函数，有单测）。
                //   ③ **追加受机型声明的分区数约束**：表已经装满（`caps.kb_zones`）时，
                //      请求里没见过的地址一律忽略 —— 否则一次探针试色就能把三区表撑成五区。
                var written = System.Diagnostics.Stopwatch.GetTimestamp();
                st.NotifyBacklightUserWrite();
                st.NoteBacklightUserLevel(level);
                var mode = BacklightModes.Key(Str(body["mode"])) ?? st.LiveBacklightKey() ?? st.CurrentPerfKey();
                var maxZones = BacklightZones.Sanitize(st.Current.KbZones);
                var saved = st.Model.UpdateAtomic(presets =>
                {
                    BacklightModes.ApplyZoneEdit(presets, mode, level, effect, zones, maxZones, extraBody);
                    return true;
                });
                if (!saved.Ok) return Ok(FailObj(saved.Error ?? "背光配置保存失败"));
                st.MirrorOemLedAll(st.LiveBacklightKey());
                zout!["write_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(started, written).TotalMilliseconds, 2);
                zout["save_ms"] = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(written).TotalMilliseconds, 2);
                return Ok(zout);
            }
            return res2;
        }

        var res = Guarded(() =>
        {
            var r = st.Ec.SetBacklight(
                level,
                (int)(Num(body["r"]) ?? 255),
                (int)(Num(body["g"]) ?? 255),
                (int)(Num(body["b"]) ?? 255),
                OptInt(body["addr"]) ?? OptInt(body["brightness"]),
                effect);
            st.MarkBacklightEcWrite();
            return r;
        }, out var bout);

        if (OkOf(bout))
        {
            // 用**返回**里的 rgb：那是钳制后的值，直接存配置才不会把越界值写进去
            if (bout!["rgb"] is JsonArray rgb && rgb.Count == 3)
                st.Model.Set(["backlight", "rgb"], rgb.DeepClone());
            if (effect is not null) st.Model.Set(["backlight", "effect"], JsonValue.Create(effect.Value));
            if (OptInt(body["addr"]) is { } addr) st.Model.Set(["backlight", "addr"], JsonValue.Create(addr));
            SaveBacklightState(st, body, level, effect);
        }
        return res;
    }

    /// <summary>
    /// 只写独立灯珠（Logo / 尾灯）的背光下发。
    ///
    /// 两种场景共用：
    ///   · 键盘没有分区、只有灯珠的机型（`caps.kb_zones = 0` + `ec.backlight_mode = brightness`）——
    ///     界面不发 `zones`，亮度只能跟着这两条命令带下去（EC 的 level 是 LED 引擎的全局档位，
    ///     采集实证：写 addr 5 的 0→2 档、`status@20` 跟着变）；
    ///   · 三区机型在背光页点了 LOGO / 尾灯 tab 调色 —— 只动点名的那一颗。
    ///
    /// ⚠️ **点哪一颗只写哪一颗**：灯效是每条 `0x0100` 命令自带的（`dt3d`），以前共用键盘那一份，
    ///    于是"改 Logo 的灯效，尾灯跟着一起变"（2026-12-04 报的 bug）。没点名 = 亮度 / 灯效这类
    ///    全局动作，两颗都按各自的颜色与灯效重发一遍。
    /// ⚠️ 不要退化成"发一条默认地址的整条写"：`addr 6` 只在 NL5 上标定过是整条，
    ///    在别的板子上写它等于赌固件怎么解释。
    /// </summary>
    private static ApiResponse EcBacklightLightsOnly(AppState st, JsonObject body, int level, int? effect)
    {
        var addrs = st.Current.ExtraLightAddrs;

        // 这台机器没有的灯效不要发：界面上不会摆，脚本可能硬塞，
        // 发下去就是"点了没反应"（例如本机没有流光溢彩 7）。
        if (effect is { } wantEff && !st.Current.KbEffects.Contains(wantEff))
            return Ok(FailObj($"本机没有灯效 {wantEff}（支持：{string.Join(" / ", st.Current.KbEffects)}）"));
        if (EffectOfLight(body, "logo") is { } le && !st.Current.KbEffects.Contains(le))
            return Ok(FailObj($"Logo 灯没有灯效 {le}"));
        if (EffectOfLight(body, "tail") is { } te && !st.Current.KbEffects.Contains(te))
            return Ok(FailObj($"尾灯没有灯效 {te}"));

        // 点名了哪一颗就只写哪一颗；一颗都没点名（亮度 / 灯效）才两颗都发
        var named = addrs.Keys.Where(n => body[n] is JsonArray).ToList();
        var targets = named.Count > 0 ? named : addrs.Keys.ToList();
        var lightForce = Flag(body, "force");

        var extras = new JsonObject();
        foreach (var name in targets)
            CopyLight(st, body, name, extras, allowSaved: true);
        if (extras.Count == 0)
            // 不是"配置坏了"，而是 EC 读不回灯的颜色：这一笔要是硬发，
            // 就会拿界面上的预览色（白）改掉用户那颗灯现在的颜色。
            return Ok(FailObj("软件还不知道 Logo / 尾灯现在的颜色（EC 读不回来）："
                              + "先在色盘上给它们各选一次颜色，之后亮度与灯效就能直接下发"));

        var res = Guarded(() =>
        {
            st.ApplyExtraLights(extras, level, effect, lightForce);
            st.MarkBacklightEcWrite();
            return new JsonObject
            {
                ["ok"] = true,
                ["level"] = level,
                ["effect"] = effect,
                ["lights"] = new JsonArray(extras
                    .Where(kv => !kv.Key.EndsWith("_effect", StringComparison.Ordinal)
                                 && !kv.Key.EndsWith("_level", StringComparison.Ordinal))
                    .Select(kv => (JsonNode?)JsonValue.Create(kv.Key)).ToArray()),
            };
        }, out var lout);

        if (OkOf(lout))
        {
            // 与分区路径同一套落盘口径：颜色写进 `presets.backlight`，灯效也记上，
            // 否则下次进背光页显示的是旧色 / 旧灯效（EC 读不回颜色）。
            // `logo_effect` / `tail_effect` 也走这里（键名带后缀），只动被点名的那些。
            SaveBacklightState(st, body, level, effect, extras);
        }
        return res;
    }

    /// <summary>
    /// 把某颗独立灯珠（`logo` / `tail`）从请求拷进 <paramref name="target"/>：
    /// 请求给了颜色就用请求的，没给且允许沿用配置时用档案里的旧色；两者都没有返回 false。
    /// 灯效同理各自独立（`logo_effect` / `tail_effect`），两处都没有 ⇒ 键不出现，
    /// `ApplyExtraLights` 退回键盘那一档，老配置行为不变。
    /// </summary>
    private static bool CopyLight(AppState st, JsonObject body, string name, JsonObject target, bool allowSaved)
    {
        if (body[name] is JsonArray given) target[name] = given.DeepClone();
        else if (allowSaved && st.Model.Get("backlight", name) is JsonArray saved) target[name] = saved.DeepClone();
        else return false;

        if (body[name + "_effect"] is JsonNode reqEff) target[name + "_effect"] = reqEff.DeepClone();
        else if (st.Model.Get("backlight", name + "_effect") is JsonNode savedEff)
            target[name + "_effect"] = savedEff.DeepClone();
        // 每颗灯自己的亮度档同理：请求给了用请求的，没给沿用配置里的（都没有 = 跟键盘那一档）
        if (body[name + "_level"] is JsonNode reqLv) target[name + "_level"] = reqLv.DeepClone();
        else if (st.Model.Get("backlight", name + "_level") is JsonNode savedLv)
            target[name + "_level"] = savedLv.DeepClone();
        return true;
    }

    /// <summary>
    /// 一次成功的背光下发之后统一的落盘与收尾：先写本次涉及的独立灯珠颜色与灯效，
    /// 再落盘并作废熄灯状态、同步用户亮度选择、记进当前档档案、镜像原厂 LED 注册表
    /// （daemon 开机按那边的值重放）。
    /// </summary>
    private static void SaveBacklightState(AppState st, JsonObject body, int level, int? effect,
                                           JsonObject? extras = null)
    {
        if (extras is not null)
        {
            foreach (var (name, node) in extras)
                st.Model.Set(["backlight", name], node?.DeepClone());
            if (effect is not null) st.Model.Set(["backlight", "effect"], JsonValue.Create(effect.Value));
        }
        st.Model.Save();

        // 用户亲自写了一次背光 ⇒ 作废"自动熄灯"的状态与在飞的熄灯/恢复写入
        // （否则下一次有输入时会把用户刚点亮的灯按旧档位再写一遍）
        st.NotifyBacklightUserWrite();
        // 把「用户关灯」标记与跨进程「上次亮度」同步成这次明确选择
        // （自己的写进静默期，采样拍不会替它补记；缺了这笔试就停在旧值）
        st.NoteBacklightUserLevel(level);
        MirrorBacklightProfile(st, body, level);
        // 同一套颜色同步进原厂 LED 注册表：原厂 daemon 开机按那边的值重放灯效，
        // 不镜像的话下一次它启动就把刚调的颜色盖回注册表里的旧色（本机是纯红）。
        st.MirrorOemLedAll(st.LiveBacklightKey());
    }

    /// <summary>请求里点名了哪颗独立灯珠（`logo` / `tail` 数组，或它们的灯效 / 亮度键）。</summary>
    private static bool NamesExtraLight(JsonObject body)
        => body["logo"] is JsonArray || body["tail"] is JsonArray
           || body["logo_effect"] is not null || body["tail_effect"] is not null
           || body["logo_level"] is not null || body["tail_level"] is not null;

    /// <summary>请求里某颗灯的灯效码（没有 / 不是数字 ⇒ null）。</summary>
    private static int? EffectOfLight(JsonObject body, string name)
        => Num(body[name + "_effect"]) is { } v ? (int)Math.Clamp(Math.Round(v), 0, 15) : null;

    /// <summary>
    /// 只把这一笔改动记进「某一档」的档案 —— **不写 EC、不碰 `presets.backlight`**。
    ///
    /// 键盘上现在是别的档，当场下发就是"改了 A 档却动了当前这盏灯"；这一步只落盘，
    /// 等用户真的切到那一档，按模式重放会把这份档案写到 EC（见 `AppState.ScheduleBacklightApply`）。
    /// 以该档**原有档案打底**，只覆盖请求里点名的项：分区 / 灯效 / 亮度 / 独立灯珠 ——
    /// 否则"只改了个 Logo 颜色"会把这一档的键盘配色抹掉。
    /// </summary>
    private static JsonObject StoreBacklightForModeOnly(AppState st, JsonObject body, string mode,
                                                        int? effect)
    {
        var maxZones = BacklightZones.Sanitize(st.Current.KbZones);
        var existing = BacklightModes.ForMode(st.Model.Presets, mode, maxZones);

        var draft = existing is null ? new JsonObject() : BacklightModes.ToJson(existing);

        // ⚠️ **默认不吃请求里的 level**（2026-11-19）：界面亮度滑块的值来自 EC，也就是
        //    "键盘上现在这一档有多亮"，跟被编辑的那一档无关。以前照抄进来，在「办公」tab 上
        //    只调了个颜色就把办公档的亮度记忆改成了当前这档的亮度 —— 切回办公时亮度就"自己变"。
        //    那一档还没档案时，用它出生时的键盘亮度做初值（读不到就 100%）。
        //
        //    例外：界面在**非当前档**的 tab 上把滑块显示成"这一档档案里记的亮度"，用户拖它
        //    就是对这一档的明确设定 ⇒ 请求带 `level_explicit: true` 时才采信 body.level
        //    （不带的话仍是上面那条防串档规则）。
        var explicitLevel = Flag(body, "level_explicit");
        if (BacklightModes.DraftLevel(
                explicitLevel,
                OptRoundInt(body["level"]),
                existing is not null,
                st.EcBacklightLevelNow()) is { } draftLevel)
            draft["level"] = draftLevel;
        if (effect is { } eff) draft["effect"] = Math.Clamp(eff, 0, 15);

        if (body["zones"] is JsonArray zarr && zarr.Count > 0)
        {
            // ⚠️ 与 live 路径同一套规则：**以该档原有分区表打底，只覆盖请求点名的地址**。
            //    旧写法 `draft["zones"] = zarr.DeepClone()` 会整表替换 —— 在别的档只改一个区，
            //    这一档的三区就被砍成一区；切过去时其余区还留着上一档颜色（混色），
            //    而且以后每次切到这档都这样。
            var incoming = new List<(int Addr, int[] Rgb)>();
            foreach (var z in zarr)
            {
                if (z is not JsonObject zo || Num(zo["addr"]) is not { } za) continue;
                var rgb = (zo["rgb"] as JsonArray)?.Select(x => (int)(Num(x) ?? 255)).ToArray()
                          ?? [255, 255, 255];
                incoming.Add(((int)za, rgb));
            }
            if (incoming.Count > 0)
                draft["zones"] = BacklightZones.Apply(draft["zones"] as JsonArray, incoming, maxZones);
        }
        else if (Num(body["addr"]) is { } addr && Num(body["r"]) is { } r
                 && Num(body["g"]) is { } g && Num(body["b"]) is { } b)
            // 老形态（整条灯带单色）：一条分区也算档案
            draft["zones"] = new JsonArray(new JsonObject
            {
                ["addr"] = (int)addr,
                ["rgb"] = new JsonArray((int)r, (int)g, (int)b),
            });

        // 独立灯珠：带了就换，没带就保留这一档原来的（解析会沿用 draft 里的旧值）
        // 灯效同理，`logo_effect` / `tail_effect` 各自独立
        foreach (var name in st.Current.ExtraLightAddrs.Keys)
        {
            if (body[name] is JsonArray given) draft[name] = given.DeepClone();
            if (body[name + "_effect"] is JsonNode givenEff) draft[name + "_effect"] = givenEff.DeepClone();
            if (body[name + "_level"] is JsonNode givenLv) draft[name + "_level"] = givenLv.DeepClone();
        }

        var profile = BacklightModes.Parse(draft, maxZones);
        if (profile is null)
            return new JsonObject
            {
                ["ok"] = false,
                ["mode"] = mode,
                // 三区机型是"还没有分区地址"，无分区机型是"还没有灯的颜色" —— 一句话覆盖两种
                ["error"] = "这一档还没有配色信息，先在色盘上给它选一次颜色再存",
            };

        st.WriteProfileForMode(mode, profile);
        // 只记档案也要同步原厂那一档的键：否则 daemon 用旧值重放这一档时，
        // 用户在这个 tab 里设的颜色从来没出现在键盘上过。LEDModule 不动（现在显示的不是它）。
        st.MirrorOemLed(mode, setModule: false);

        Console.WriteLine(Loc.T($"[light] 背光页在「{BacklightModes.Label(mode)}」档调色（系统现在不在这一档）：")
                          + Loc.T("只记进这一档的档案，不下发键盘"));

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = mode,
            ["stored"] = mode,
            ["deferred"] = true,
            ["level"] = profile.Level,
            ["effect"] = profile.Effect,
        };
    }

    /// <summary>
    /// 把这次下发的背光**记进「某一档」的档案**（`presets.perf.modes[档].light`）。
    ///
    /// 按模式是常驻行为，每次有效下发都要记。目标档位的判定：
    ///   · 请求里带 `mode`（背光页切到某个档的 tab 在调色）⇒ 就记那一档；
    ///   · 没带（FN 热键 / 托盘 / 老接口）⇒ 记当前系统模式那一档（= 键盘上正在显示的这套）。
    ///
    /// 这样用户在「办公」档的页面里调色、而系统正在跑游戏档时，改的是**办公档的记忆**，
    /// 不会被下一次切档覆盖掉。读取用的是刚写进 `presets.backlight` 的整张分区表
    /// （不是请求里那几个地址）—— EC 里三个区现在就是这个样子。
    /// </summary>
    private static void MirrorBacklightProfile(AppState st, JsonObject body, int level)
    {
        // ⚠️ 没带 `mode` 时记的是**键盘上正在显示的那一套**（`LiveBacklightKey` = 过 ReplayKey），
        //    不是系统档：接管开着时系统档是 game、键盘上显示的是 custom，记进 game 会让
        //    "刚调的颜色"落进一个没在用的档案，而紧接着的 `MirrorOemLedAll` 又把 LEDModule
        //    指到 custom ⇒ daemon 下次重放的是 custom 的旧色，用户刚调的颜色白调。
        var mode = BacklightModes.Key(Str(body["mode"])) ?? st.LiveBacklightKey() ?? st.CurrentPerfKey();
        st.StoreProfileForMode(mode, level);
    }

    /// <summary>「自定义接管」开关（`body: {"on": true}`）。语义见 AppState.SetBacklightCustomOverride。</summary>
    private static ApiResponse BacklightCustomOverride(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (!TryBool(body, "on", out var on))
            return BadRequest("缺少 on（true / false）");

        return Ok(st.SetBacklightCustomOverride(on));
    }

    /// <summary>
    /// 某一档的**自动熄灭策略**（`body: {"mode":"office","minutes":5,"on_lock":false}`）。
    ///
    /// 跟着四套灯效档案走：写进 `perf.modes[档].light` 的 `auto_off_min` / `auto_off_on_lock`，
    /// **不写 EC**（它只是策略，真正的熄灯由采样拍里的状态机做）。`mode` 缺省 = 当前这一档。
    /// 写别的档不影响现在的行为；写当前这一档才会立刻按新策略走（灯正黑着而改成"不熄"时当场恢复）。
    /// </summary>
    private static ApiResponse BacklightAutoOff(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (OptRoundInt(body["minutes"]) is not { } minutes)
            return BadRequest("缺少或非法 minutes（0 = 不自动熄灭）");

        var onLock = body["on_lock"] is JsonNode n && Device.Truthy(n);
        return Ok(st.SetAutoOffForMode(Str(body["mode"]), minutes, onLock));
    }
}
