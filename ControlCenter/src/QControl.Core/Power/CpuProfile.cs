using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Power;

/// <summary>
/// 一档性能模式的 CPU 调校配置（功耗墙 PL1/PL2 + FIVR 六路欠压）。
///
/// 为什么按档存（2026-11-28 用户要求「每个系统模式的配置也不同」）：
/// 办公要静、游戏要稳、狂暴要猛，同一套墙套在三档上必然有两档不合适。
/// 配置落在 `presets.perf.modes[档].cpu`，切档时按档重放；**没有这条记录 = 该档跟随固件**
/// （别给"没配过"的档硬塞一套猜出来的值）。
///
/// ⚠️ 字段名与 `/api/power/cpu-limit` 的请求体一字不差 —— 界面把这份配置直接摊成请求体
///    发出去，别另起一套命名（改一处就要改两处，早晚对不上）。
/// ⚠️ 每个字段都可能缺（用户只改过电压、没动墙）：缺 = 那一项不动。
/// </summary>
public sealed record CpuProfile(
    int? Pl1W = null,
    int? Pl2W = null,
    int? CoreMv = null,
    int? CacheMv = null,
    int? ECacheMv = null,
    int? GtMv = null,
    int? GtUnsliceMv = null,
    int? SaMv = null)
{
    /// <summary>什么都没配（8 个字段全空）—— 调用方据此当"该档跟随固件"。</summary>
    public bool IsEmpty
        => Pl1W is null && Pl2W is null && CoreMv is null && CacheMv is null
           && ECacheMv is null && GtMv is null && GtUnsliceMv is null && SaMv is null;

    /// <summary>
    /// 从 `presets.perf.modes[档].cpu` 那个节点解析。返回 null = 没配过 / 不是对象。
    /// 数值一律过一遍钳制：配置是人能手改的，越界值写进 MSR 没有意义。
    ///
    /// ⚠️ 功耗墙用 <see cref="CpuPowerLimit.ParsePl1"/>（只防硬顶），**不是** `ClampPl1`
    ///    （那是界面默认范围 125/175）。用错的话，别的机型存过的 200 W 一开始就被改成 175。
    /// </summary>
    public static CpuProfile? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        return FromObject(o);
    }

    private static CpuProfile? FromObject(JsonObject o)
    {
        int? I(string key) => o[key] is JsonNode n && Bounds.TryToDouble(n, out var v)
            ? (int)Math.Round(v)
            : null;

        var p = new CpuProfile(
            Pl1W: I("pl1_w") is { } a ? CpuPowerLimit.ParsePl1(a) : null,
            Pl2W: I("pl2_w") is { } b ? CpuPowerLimit.ParsePl2(b) : null,
            CoreMv: I("core_mv") is { } c ? CpuVoltageLimit.Clamp(c) : null,
            CacheMv: I("cache_mv") is { } d ? CpuVoltageLimit.Clamp(d) : null,
            ECacheMv: I("e_cache_mv") is { } e ? CpuVoltageLimit.Clamp(e) : null,
            GtMv: I("gt_mv") is { } f ? CpuVoltageLimit.Clamp(f) : null,
            GtUnsliceMv: I("gt_unslice_mv") is { } g ? CpuVoltageLimit.Clamp(g) : null,
            SaMv: I("sa_mv") is { } h ? CpuVoltageLimit.Clamp(h) : null);

        // 全是空字段 ⇒ 与"没配过"等价（手改配置时把值删光就是撤销）
        return p.IsEmpty ? null : p;
    }

    /// <summary>写成 `presets.perf.modes[档].cpu` 的节点（只写有值的字段）。</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Pl1W is { } a) o["pl1_w"] = a;
        if (Pl2W is { } b) o["pl2_w"] = b;
        if (CoreMv is { } c) o["core_mv"] = c;
        if (CacheMv is { } d) o["cache_mv"] = d;
        if (ECacheMv is { } e) o["e_cache_mv"] = e;
        if (GtMv is { } f) o["gt_mv"] = f;
        if (GtUnsliceMv is { } g) o["gt_unslice_mv"] = g;
        if (SaMv is { } h) o["sa_mv"] = h;
        return o;
    }

    /// <summary>
    /// 部分保存：只把 <paramref name="requested"/> 里**显式给了值**的字段从
    /// <paramref name="readback"/>（写完读回的真值）取，其余字段一律沿用 <paramref name="saved"/>。
    ///
    /// ⚠️ 为什么不能整份拿读回值存（2026-11-29「TS 的配置怎么显示在我们的 CPU 配置里」）：
    ///    `SetCpuLimit` 的回包永远带**全部**六路欠压与两条墙的当前 MSR 值 —— 用户只改了 PL1、
    ///    其它字段没提交时，那些值是 ThrottleStop 留在寄存器里的设定，整份存下去就等于把
    ///    别人的配置抄进我们这一套。读回为 null（没读到）时也保留旧值，不许拿 null 抹掉配置。
    /// </summary>
    public static CpuProfile MergeSaved(CpuProfile? saved, CpuProfile readback, CpuProfile requested)
    {
        // 提交了的字段：优先写后读回的真值（固件可能钳过），读不到就退回用户请求值，再退回旧值。
        // 没提交的字段：一律沿用旧值，绝不碰读回的 MSR 全量值。
        int? Pick(int? old, int? read, int? want) => read ?? want ?? old;

        // ⚠️ 电压的 0 是**语义值**，不是"写到寄存器里的那个 0"：0 = 不叠加我们的偏移
        //    （= 回到本次开机的固件基线）。写完后读回来的是固件那一份（例如 BIOS 设的 -50），
        //    存读回值就等于把 -50 抄成这套配置的固定值 —— 以后 BIOS 改成 -80，重放还会压回 -50。
        //    所以提交了 0 就存 0（2026-12-13）。
        int? PickMv(int? old, int? read, int? want) => want is 0 ? 0 : Pick(old, read, want);
        return new CpuProfile(
            Pl1W: requested.Pl1W is null ? saved?.Pl1W : Pick(saved?.Pl1W, readback.Pl1W, requested.Pl1W),
            Pl2W: requested.Pl2W is null ? saved?.Pl2W : Pick(saved?.Pl2W, readback.Pl2W, requested.Pl2W),
            CoreMv: requested.CoreMv is null ? saved?.CoreMv : PickMv(saved?.CoreMv, readback.CoreMv, requested.CoreMv),
            CacheMv: requested.CacheMv is null ? saved?.CacheMv : PickMv(saved?.CacheMv, readback.CacheMv, requested.CacheMv),
            ECacheMv: requested.ECacheMv is null ? saved?.ECacheMv : PickMv(saved?.ECacheMv, readback.ECacheMv, requested.ECacheMv),
            GtMv: requested.GtMv is null ? saved?.GtMv : PickMv(saved?.GtMv, readback.GtMv, requested.GtMv),
            GtUnsliceMv: requested.GtUnsliceMv is null ? saved?.GtUnsliceMv : PickMv(saved?.GtUnsliceMv, readback.GtUnsliceMv, requested.GtUnsliceMv),
            SaMv: requested.SaMv is null ? saved?.SaMv : PickMv(saved?.SaMv, readback.SaMv, requested.SaMv));
    }

    /// <summary>界面那句「本档已套用 55 W / 157 W · Core -100 mV」用的一行摘要（缺项不写）。
    /// 电压域名统一用 ThrottleStop 的叫法（Core / P Cache / E Cache / GT / GT Unslice / SA）。</summary>
    public string Summary()
    {
        var parts = new List<string>(3);
        if (Pl1W is { } a && Pl2W is { } b) parts.Add($"功耗墙 {a} / {b} W");
        else if (Pl1W is { } p1) parts.Add($"PL1 {p1} W");
        else if (Pl2W is { } p2) parts.Add($"PL2 {p2} W");

        if (CoreMv is { } core) parts.Add("Core " + CpuVoltageLimit.Label(core));
        if (CacheMv is { } cache) parts.Add("P Cache " + CpuVoltageLimit.Label(cache));
        if (ECacheMv is { } e) parts.Add("E Cache " + CpuVoltageLimit.Label(e));
        if (GtMv is { } gt) parts.Add("GT " + CpuVoltageLimit.Label(gt));
        if (GtUnsliceMv is { } gu) parts.Add("GT Unslice " + CpuVoltageLimit.Label(gu));
        if (SaMv is { } sa) parts.Add("SA " + CpuVoltageLimit.Label(sa));

        return parts.Count == 0 ? "跟随固件" : string.Join(" · ", parts);
    }
}
