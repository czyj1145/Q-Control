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
    // ================================================================ EC 直写

    /// <summary>高危命令的二次确认授权。`cmd` 接受 768 / "768" / "0x0300"。</summary>
    private static ApiResponse EcArm(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 小数一律拒绝：arm 一条命令却授权另一条，比直接报错难查得多。
        if (!JsonNumbers.TryUInt16(body["cmd"], out var cmd))
            return BadRequest("非法 cmd（0~65535 的整数）");
        return Ok(st.Ec.Arm(cmd));
    }

    private static ApiResponse EcFan(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // 手动风扇控制**必须先开软件曲线**（2026-11-18 用户定的规则）。
        // 曲线关着的时候 EC 里一个字节都没写过、固件正按自己的曲线调速，
        // 这里写一脚就是"偷偷接管"：转速被钉死在滑块值上，而且关掉程序也回不去。
        if (!st.Fan.CurveEnabled)
            return Ok(FailObj("手动风扇控制需要先开启「自定义风扇」（散热页卡头那颗开关）"));

        // 三个槽都可以单独给；缺省 = **只有我们记得上一笔写过它时**才沿用上一笔的值。
        // ⚠️ 一个都不给必须直接拒：`SetFans(null,null,null)` 会走 EcHal.Pick 的兜底
        //    （lo = 30%）⇒ 一个空 body 的请求就把控制权从固件抢走、还顺手把没点名的
        //    风扇钉到 30%。EC 拿到非零 UFA 就不再接管，这类"看起来成功"的写入最难排查。
        // ⚠️ 只给一路同理（2026-11-26 审查）：CPU / GPU 两路如果**从没写过**，
        //    `Pick` 同样给 min_duty —— "缺省不动那个槽"是错的，缺省是"钉住它"。
        //    所以这两路必须要么给出值、要么我们确实记着上一次的值，否则 400。
        var cpuDuty = OptInt(body["cpu"]);
        var gpuDuty = OptInt(body["gpu"]);
        var sysDuty = OptInt(body["sys"]);
        if (cpuDuty is null && gpuDuty is null && sysDuty is null)
            return BadRequest("至少要给一路占空比（cpu / gpu / sys）");

        if (cpuDuty is null && st.Ec.AppliedDutyAt(0) is null)
            return BadRequest("缺 cpu：这一路没有记录过目标值，写下去会把它钉在最低转速；"
                              + "请把 cpu / gpu 一起给（sys 可以单独给）");
        if (gpuDuty is null && st.Ec.AppliedDutyAt(1) is null)
            return BadRequest("缺 gpu：这一路没有记录过目标值，写下去会把它钉在最低转速；"
                              + "请把 cpu / gpu 一起给（sys 可以单独给）");

        return Guarded(() => st.Ec.SetFans(cpuDuty, gpuDuty, sysDuty), out _);
    }

    /// <summary>
    /// 「最大转速」——**一颗按钮，两种语义**（2026-11-25 用户定）：
    ///
    /// <list type="bullet">
    /// <item><b>自定义风扇开着</b>：跟她原来一样，切手动模式 + UFA=100。
    /// 之后由手动/曲线保持，界面滑块跳 100。</item>
    /// <item><b>自定义风扇关着</b>（风扇在固件手里）：临时接管拉满，**不改曲线开关、
    /// 不改 `presets.fan.mode`、不动滑块**；再点一次走 `ReleaseToEc`
    /// （`0x0206=0` + UFA=`0xFF`）交回固件。</item>
    /// </list>
    ///
    /// <para>
    /// 为什么"关着"这一半也非得接管：2026-11-25 本机实测，固件模式下
    /// 只写 `0x0205=0xFF` 转速完全不动、只写 `0x0205=100` 冲 8 秒就回落，
    /// 只有 `0x0206=1` + UFA 才持久满转（详见 <c>EcHal.SetOemFanMax</c> 的实测表）。
    /// 也就是说"不接管就拉不到满转"是个硬件事实，不是实现偷懒。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 曲线开着时这里**不再接受 body**（不需要 cpu/gpu 参数）：满转没有第二种取值，
    /// 收一个 80 反而会让人以为"最大转速可以调"。
    /// </para>
    /// </summary>
    private static ApiResponse EcFanMax(AppState st)
    {
        // FN+1 强冷期间不许从接口接管：此刻 EC 强冷曲线在生效，一旦这里切手动写 UFA=100，
        // 采样线程重放 ApplyHwMax(true) 会把它交回，退出 FN+1 时又按 _dutyBeforeMax=100
        // 写回，把用户原先的手动转速永久覆盖成满转。
        if (st.Fan.EcHurricane)
            return Conflict("FN+1 一键强冷中，强冷结束后再操作最大转速");

        // **先认状态**：临时满转还在 ⇒ 这一下就是「恢复自动」，不管曲线开关后来变成了什么。
        // 为什么要排在曲线开关前面（2026-11-25 审查）：曲线"开着但没接上"（非管理员 / 写入被拒 /
        // 刚开启还没写第一笔）时，EC 里仍是这一半钉的 100，若先按曲线分支走，用户点
        // 「恢复自动」会被当成"手动满转"再写一次 100 —— 越点越满，永远回不去。
        if (st.Ec.OemFanMax)
        {
            return Guarded(() =>
            {
                var r = st.Ec.ReleaseToEc();
                r["mode"] = "oem-released";
                return r;
            }, out _);
        }

        if (st.Fan.CurveEnabled)
        {
            // 手动模式下写入，不会被曲线几秒内盖回去（与界面原来的 EnsureManualAsync 同序）
            if (st.Fan.FanMode != "manual")
            {
                var m = st.Fan.SetMode("manual");
                if (m["ok"]?.GetValue<bool>() != true) return Ok(m);
            }
            return Guarded(() =>
            {
                var r = st.Ec.SetFans(100, 100);
                r["mode"] = "manual-max";
                return r;
            }, out _);
        }

        return Guarded(() => st.Ec.SetOemFanMax(), out _);
    }

    /// <summary>性能模式（高危，需先 arm；写成功记 `presets.perf.last_mode`）。</summary>
    private static ApiResponse EcPerf(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // ⚠️ 缺 mode 曾经被当成 0，再由边界表夹到 1（办公）—— 一个畸形请求就真的切了档，
        //    还把 `last_mode` 记成"用户选了办公"。缺参数必须当场拒。
        if (OptRoundInt(body["mode"]) is not { } mode)
            return BadRequest("缺少或非法 mode（1=办公 / 2=游戏 / 3=狂暴）");

        var r = Guarded(() => st.Ec.SetPerfMode(mode), out var pout);

        // ⚠️ 落 `last_mode` 要用**返回里的 apmd**，不能拿 `mode` 去翻档位键：
        //    `mode` 是界面索引（1/2/3），而 APMD 的三档值是 0/1/2 —— 混用会整体错位一档
        //    （切「游戏」记成 office，切「狂暴」记成 game）。2026-10-31 实测抓到。
        // ⚠️ 取值走 Num()（按 JSON 数字解析），别用 `TryGetValue<uint>`：EcHal 塞进去的是
        //    **int**，JsonValue 的强类型读取不做有符号→无符号转换，会静默 false（同一天踩过）。
        if (OkOf(pout) && Num(pout?["apmd"]) is { } apmd
            && st.Ec.PerfModeKey((uint)apmd).Key is { } key)
        {
            // APMD 不跨重启保持 ⇒ last_mode 只由**用户动作**更新（这里就是）。
            // ⚠️ 开机固定按它重放一次 APMD（见 AppState.PowerMode.RestoreLastModeOnBoot）。
            //    所以自动切档一律不许写它 —— 否则下次开机恢复的是自动切过去的档，
            //    不是用户自己选的那一档。
            st.Model.Set(["perf", "last_mode"], JsonValue.Create(key));
            st.Model.Save();
        }
        return r;
    }

    /// <summary>显卡模式（高危，需先 arm；写组 0xFB00，**重启后生效**）。</summary>
    private static ApiResponse EcGfx(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 同上：缺 mode 会被夹成 1（混合输出）并写进 EC —— 而那要重启才生效，
        // 用户只会觉得"我就发了个空请求，重启后显卡模式变了"。
        if (Num(body["mode"]) is not { } gfx) return BadRequest("缺少 mode（1=混合 / 2=独显直连 / 3=集显）");
        // 越界/小数同样拒绝：以前交给 Bounds.Clamp，0/9 会被改成 1/3 真写进 EC（重启后生效）。
        if (gfx != Math.Round(gfx) || gfx is < 1 or > 3)
            return BadRequest("mode 只接受整数 1（混合）/ 2（独显直连）/ 3（集显）");

        // ⚠️ 放行规则见 `GfxModePolicy.Writable`：已验证机型只认档案声明的档位；
        //    未适配机型三档全放（风险门是界面上的勾选确认）。
        //    ⚠️ 不能拿 0x0203 的写后回读当"固件认不认"的证据：那条命令读的是 SAPD
        //    （上次开机生效的模式），GFXT 写入要重启才由固件应用 —— 写完立刻读回，
        //    读到的必然是旧档位，会把刚写入的档误判成 rejected（见 EcHal.ReadGfxProbe）。
        var allowed = AllowedGfxModes(st);
        if (!allowed.Contains((int)gfx))
            return BadRequest(!Device.Truthy(st.Current.Caps()["gfx_switch"])
                ? "本机型档案没有声明 0x0203 显卡模式命令，已拒绝写入"
                : allowed.Count == 0
                    ? "本机型档案没有声明任何显卡模式，已拒绝写入（写错档位可能导致黑屏、需刷 BIOS）"
                    : $"本机型只支持显卡模式 {string.Join("/", allowed)}，已拒绝写入 {(int)gfx}");

        // 写前的提示（外接屏 / GPU 占用 / 电池）：**只提示不拦截** —— 多屏用户切模式是
        // 正常需求，硬拦会把一个正常功能变成"没人能用"。随响应带回，界面写在确认弹窗里。
        var warnings = st.GfxPreflightWarnings((int)gfx);

        var resp = Guarded(() => st.Ec.SetGfxMode((int)gfx), out var result);
        if (resp.Status != 200) return resp;                       // 403：闸没开 / 没授权
        if (result is null) return resp;

        // 写成功即结束：GFXT 的值要重启才生效，此刻没有任何运行时证据能证明
        // "固件接受/不接受这一档"，所以不记账 accepted/rejected（见上方 0x0203 说明）。
        // 未适配机型的勾选门按**机器**记：用户勾过、这次也真的写进去了 ⇒ 以后这台不再问。
        // ⚠️ 只有写成功才记，取消 / 失败都不记 —— 勾选框是"承认风险"，不是"点过就算"。
        var didWrite = result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var wrote) && wrote;

        if (didWrite && !st.Current.Verified)
        {
            try { st.GfxMemo?.Acknowledge(st.MachineKey); }
            catch { /* 备忘坏了不影响本次写入结论 */ }
        }

        // 写成功才记账：下次开机读 SAPD 验证这一档到底有没有生效（失败还记账会误报）。
        if (didWrite) st.RecordGfxSwitch((int)gfx);

        if (warnings.Count == 0) return resp;

        // 把提示并进回包（界面弹窗要用）。重新序列化一次是值得的：这些是"用户此刻看不见、
        // 但重启后会发生"的事，只写进日志等于没说。
        result["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)w).ToArray());
        return Ok(result);
    }

    /// <summary>
    /// 本机放行的显卡模式：档案声明的 ∪ （未适配机型的三档），再摘掉备忘里标成 rejected 的档。
    /// ⚠️ 备忘里的 accepted/rejected 目前没有运行时写入方：0x0203 读的是上次开机的 SAPD，
    ///    写完 GFXT 立刻回读只会读到旧值，不能拿来记账（见 EcHal.ReadGfxProbe）。
    ///    判定本身见 <see cref="GfxModePolicy"/>，备忘结构见 <see cref="GfxModeMemo"/>。
    /// </summary>
    private static List<int> AllowedGfxModes(AppState st)
    {
        var caps = st.Current.Caps();
        var declared = caps["gfx_modes"] is JsonArray arr
            ? arr.Select(x => x is JsonValue v && v.TryGetValue<int>(out var m) ? m : 0)
                 .Where(m => m is >= 1 and <= 3).Distinct().ToList()
            : [];

        return GfxModePolicy.Writable(
            declared,
            st.Current.Verified,
            st.GfxMemo?.Accepted(st.MachineKey),
            st.GfxMemo?.Rejected(st.MachineKey),
            hasCommand: Device.Truthy(caps["gfx_switch"]));
    }

    /// <summary>逆向调试：下发任意参数命令，看 EC 真实回包。</summary>
    private static ApiResponse EcRaw(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // ⚠️ 必须卡范围与整数性：`(ushort)66053` 会静默回绕成 0x0205（风扇写），
        //    `768.9` 会静默截断成 768 —— arm / 下发的都不是请求里那条命令。
        if (!JsonNumbers.TryUInt16(body["sub"], out var sub))
            return BadRequest("非法 sub（0~65535 的整数）");

        var args = new uint[8];
        if (body["args"] is JsonArray arr)
            for (var i = 0; i < 8 && i < arr.Count; i++)
            {
                // ⚠️ 不校验范围就 `(uint)` 强转：-1 会静默变成 0xFFFFFFFF，2^32+5 变回 5 ——
                //    下达的就不是请求里那个数（2026-12-06 审查 B10）。
                if (Num(arr[i]) is not { } v)
                    return BadRequest($"args[{i}] 不是数字");
                if (v != Math.Floor(v) || v is < 0 or > uint.MaxValue)
                    return BadRequest($"args[{i}] 必须是 0~{uint.MaxValue} 的整数，收到 {arr[i]?.ToJsonString()}");
                args[i] = (uint)v;
            }

        ushort? overrideGroup = null;
        if (body["group"] is not null)
        {
            if (!JsonNumbers.TryUInt16(body["group"], out var groupCode))
                return BadRequest("非法 group（0~65535 的整数）");
            overrideGroup = groupCode;
        }
        var gap = Num(body["gap"]);
        // gap 最终会变成 GmWmi.Throttle 里的 Thread.Sleep 秒数，而 HTTP handler 是同步执行的
        // （没有超时）：不设上界时，一个带令牌的请求就能把工作线程挂住任意时长，
        // 连优雅退出都要等它醒来。采集探针实测最大只用 50 ms，这里给 5 秒上限留足余量。
        if (gap is { } gapValue) gap = Math.Clamp(gapValue, 0, 5);

        // 方向：**显式 `read: true|false` 优先**（2026-11-22 加），否则按组号 / 档案只读表推。
        //
        // 为什么必须有这个开关：`0x0100`（键盘背光）**不在**档案 `read_only` 里 —— 它本来就是
        // 可写命令。于是 `{"sub":256}` 会被当成**写**，参数全 0 = 地址 0 / 全黑 / 亮度 0，
        // 一发就把键盘灯关掉（我 2026-11-22 就这么把自己的灯灭了，还以为是"读回全 0"）。
        // 光看回包看不出区别，因为写命令的回包本来就是"数据区不变"。
        var explicitRead = body["read"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) ? rb : (bool?)null;
        var readGroup = st.Ec.Spec.ReadGroup;

        // ⚠️ `read:true` + 非读组 = "标着读、实际发写帧"：方向标记会骗过守卫，
        //    组号却决定 EC 真干什么（2026-12-06 审查 S1）。这种自相矛盾的组合一律拒绝，
        //    不要指望下游去猜调用方到底想读还是想写。
        if (explicitRead == true && overrideGroup is { } og && og != readGroup)
            return BadRequest(
                $"read:true 与 group=0x{og:X4} 矛盾：读命令只能用读组 0x{readGroup:X4}。"
                + "要发写帧请去掉 read:true（守卫会按写操作校验）。");

        var isRead = explicitRead
                     ?? (overrideGroup is { } g
                         ? g == readGroup
                         : st.Ec.Spec.ReadOnly.Contains(sub));

        // ⚠️ 读方向必须过 `EcReadGuard`（2026-12-10 审查）。这个调试口能指定**任意** sub，
        //    而 `0x0400` 是"连读都不读"的 EC RAM 测试区、`0x0207` 在没被证明三风扇的机器上
        //    不是回空帧而是让整条 ACPI EC 事务链一起等超时（现场：采集一开始就读不到，
        //    之后关机要长按电源键、拔电 30 秒）。采集 / 报告 / 采样那几条路都过了这道门，
        //    调试口不能是唯一的例外 —— 它对 127.0.0.1 上所有拿到令牌的进程都开着。
        if (isRead && !EcReadGuard.Allowed(sub, st.Current.SysChannelAllowed))
            return BadRequest(
                sub == EcReadGuard.Forbidden
                    ? $"0x{sub:X4} 是 EC RAM 测试区：连读都不读，调试口也不例外。"
                    : $"0x{sub:X4}（SYS 第三路）只发给验证过有三风扇的机器；"
                      + "这台机器的档案没有证明这一点。");

        // 背光命令的"空参数写"一律拒绝：那是关灯，不是查询。
        if (!isRead && sub == 0x0100 && args.All(x => x == 0))
            return BadRequest(
                "0x0100 参数全 0 = 写入地址 0 / 全黑 / 亮度 0（= 直接关灯），拒绝下发。"
                + "调色用 /api/ec/backlight；真想读这一条请显式带 read:true（该命令读组行为未验证）。");

        // 槽位按名字填，字节槽越界会抛（旧实现是静默截断成 (byte)v）
        EcArgs parsed;
        try
        {
            parsed = EcArgs.FromSequence(args);
        }
        catch (ArgumentException e)
        {
            return BadRequest(e.Message);
        }

        // 0x0205 的每个 UFA 槽是**百分比**（1~100），255 = 忽略该路。
        // 越界值必须挡在调试口：2026-12-03 真机实测写 200/200 时，EC 把第二路
        // 截断成 0，那一路风扇直接停转（另一路仍满转），而回包 DAT3 只是安静地
        // 变成 0，看不出「这是被截断的」。业务口（SetFans）本来就有 100 钳制，
        // 这条闸只补调试口。
        // 另外强制三槽都写全：省略的槽等于 0，也就是停转，不该被当成「不动它」。
        if (!isRead && sub == 0x0205)
        {
            foreach (var slot in st.Ec.Spec.FanSlots.Take(3))
            {
                var v = parsed.Get(slot);
                if (v != 0xFF && (v == 0 || v > 100))
                    return BadRequest(
                        $"0x0205 的 {slot} 槽是百分比：只接受 1~100，或 255 = 忽略该路，收到 {v}。"
                        + "越界值会被 EC 截断成 0（实测 200 会让那一路风扇停转），"
                        + "省略的槽同样是 0；要改一路就把其余几路显式写 255。");
            }
        }

        var command = new EcCommand(
            sub,
            isRead ? EcDirection.Read : EcDirection.Write,
            parsed,
            overrideGroup);

        return Guarded(() => st.Ec.Raw(command, gap), out _);
    }
}
