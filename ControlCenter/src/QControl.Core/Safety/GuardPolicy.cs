using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Safety;

/// <summary>
/// 硬件防护的**策略**（纯数据 + 校验，不碰硬件、不碰 IO）。
///
/// <para>
/// 来源是 `presets.guard`：用户可以在记事本里直接改（保存即热生效），也可以走
/// `POST /api/guard/config`。所有数值在这里**统一钳制**，越界一律夹到合法区间并留一条
/// <c>note</c> —— 静默采用一个用户没想过的数字，比直接报错更难排查。
/// </para>
///
/// <para>
/// ⚠️ 总开关**常开、不可关**：配置与接口里的 `enabled` 都不再参与判定，只读回执里仍保留
/// 这个字段（恒 true）给旧客户端看。防护是"默认就该在"的一层，关掉它连写入护栏一起停，
/// 代价远大于误报一次；要调行为请改下面的阈值，不要试图拆掉整个开关。
/// </para>
///
/// <para>
/// ⚠️ 默认值的原则：**只在"真的不对"时才报警**。
/// <list type="bullet">
/// <item>CPU 95 ℃ 起报（与风扇曲线的 `temp_wall` 同一个口径），100 ℃ 才算危险；</item>
/// <item>要求**持续** 12 秒（危险档 4 秒）—— 瞬时尖峰是 13900HX 的常态，不该报警；</item>
/// <item>恢复要等 8 秒且回落到阈值以下 3 ℃（迟滞），避免在阈值上反复闪；</item>
/// <item>同一件事 120 秒内只记一条，别把日志刷成一片。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 写入护栏（<see cref="StormMaxWrites"/> / 黑名单）**默认开启**：它不是"改硬件"，
/// 是在写之前多问一句。默认阈值 60 次 / 10 秒 —— 正常使用（曲线 5~6 秒一笔、
/// 背光按一下三笔、切档一笔）离它有一个数量级的余量，只有**写命令失控循环**才会撞上。
/// </para>
/// </summary>
public sealed class GuardPolicy
{
    /// <summary>
    /// 总开关（只读，恒 true）。配置里的 `enabled` 已被忽略；保留字段只为兼容只读回执。
    /// </summary>
    public bool Enabled => true;

    /// <summary>CPU 高温告警线（℃）。</summary>
    public double CpuWarnC { get; set; } = 95;

    /// <summary>CPU 危险线（℃），必须严格高于 <see cref="CpuWarnC"/>。</summary>
    public double CpuCritC { get; set; } = 100;

    /// <summary>GPU 高温告警线（℃）。</summary>
    public double GpuWarnC { get; set; } = 85;

    /// <summary>GPU 危险线（℃）。</summary>
    public double GpuCritC { get; set; } = 90;

    /// <summary>高温要**持续**多少秒才报（防止一拍尖峰就亮红）。</summary>
    public double WarnSeconds { get; set; } = 12;

    /// <summary>危险温度要持续多少秒才报（比高温短：那是真的在烤）。</summary>
    public double CritSeconds { get; set; } = 4;

    /// <summary>条件消失后要**稳定**多少秒才算恢复（恢复也要连续成立）。</summary>
    public double ClearSeconds { get; set; } = 8;

    /// <summary>恢复迟滞（℃）：回落到「阈值 − 迟滞」以下才算不满足。</summary>
    public double HysteresisC { get; set; } = 3;

    /// <summary>同一件事恢复后，多少秒内再犯**不再重复记一条**（状态照常显示）。</summary>
    public double ReRaiseSeconds { get; set; } = 120;

    /// <summary>窗口内被守卫拒绝几次就报"写入被拒"。</summary>
    public int DeniedWarnCount { get; set; } = 3;

    /// <summary>统计被拒次数的窗口（秒）。</summary>
    public double DeniedWindowSeconds { get; set; } = 60;

    // ---- 写入护栏（EC 写入速率熔断）----

    /// <summary>窗口内最多允许多少次写。超过 = 判定为写命令失控。</summary>
    public int StormMaxWrites { get; set; } = 60;

    /// <summary>速率窗口（秒）。</summary>
    public double StormWindowSeconds { get; set; } = 10;

    /// <summary>熔断持续多久（秒）：到点自动放行，不需要人工干预。</summary>
    public double StormCooldownSeconds { get; set; } = 3;

    /// <summary>
    /// 熔断时**是否真的拦下写命令**。默认 true（这是护栏的本体）。
    /// 设 false = 只统计与告警、不拦（排查期用；界面上仍会显示"写入速率超限"）。
    /// </summary>
    public bool StormEnforce { get; set; } = true;

    public static GuardPolicy CreateDefault() => new();

    /// <summary>
    /// 从 `presets.guard` 读一份策略。缺失的键走默认值，越界的值钳到合法区间并写进
    /// <paramref name="notes"/>（给接口回执用，用户改错了能看见）。
    /// </summary>
    public static GuardPolicy FromJson(JsonObject? cfg, out List<string> notes)
    {
        var p = CreateDefault();
        notes = [];
        if (cfg is null) return p;

        // 总开关常开：老配置里可能还留着 enabled=false，不能让它把防护关掉。
        // 只在用户真的写了"关"的时候留一条说明，免得他以为配置生效了。
        if (cfg["enabled"] is { } en && !Devices.Device.Truthy(en))
            notes.Add("enabled（防护总开关）已固定开启，配置里的 false 不再生效（这一项可以删掉）");

        p.CpuWarnC = ClampD(cfg["cpu_warn_c"], p.CpuWarnC, 60, 110, "cpu_warn_c", notes);
        p.CpuCritC = ClampD(cfg["cpu_crit_c"], p.CpuCritC, 61, 115, "cpu_crit_c", notes);
        p.GpuWarnC = ClampD(cfg["gpu_warn_c"], p.GpuWarnC, 50, 105, "gpu_warn_c", notes);
        p.GpuCritC = ClampD(cfg["gpu_crit_c"], p.GpuCritC, 51, 110, "gpu_crit_c", notes);

        // 危险线必须高于告警线：配反了（比如 90/80）就没有"分级"这回事了，就地纠正。
        if (p.CpuCritC <= p.CpuWarnC)
        {
            var fixedCrit = Math.Min(115, p.CpuWarnC + 1);
            notes.Add($"cpu_crit_c（{p.CpuCritC:0.#}）不高于 cpu_warn_c（{p.CpuWarnC:0.#}），已按 {fixedCrit:0.#} 处理");
            p.CpuCritC = fixedCrit;
        }
        if (p.GpuCritC <= p.GpuWarnC)
        {
            var fixedCrit = Math.Min(110, p.GpuWarnC + 1);
            notes.Add($"gpu_crit_c（{p.GpuCritC:0.#}）不高于 gpu_warn_c（{p.GpuWarnC:0.#}），已按 {fixedCrit:0.#} 处理");
            p.GpuCritC = fixedCrit;
        }

        p.WarnSeconds = ClampD(cfg["warn_s"], p.WarnSeconds, 1, 600, "warn_s", notes);
        p.CritSeconds = ClampD(cfg["crit_s"], p.CritSeconds, 1, 600, "crit_s", notes);
        p.ClearSeconds = ClampD(cfg["clear_s"], p.ClearSeconds, 0, 600, "clear_s", notes);
        p.HysteresisC = ClampD(cfg["hysteresis_c"], p.HysteresisC, 0, 15, "hysteresis_c", notes);
        p.ReRaiseSeconds = ClampD(cfg["reraise_s"], p.ReRaiseSeconds, 0, 3600, "reraise_s", notes);

        p.DeniedWarnCount = ClampI(cfg["denied_count"], p.DeniedWarnCount, 1, 100, "denied_count", notes);
        p.DeniedWindowSeconds = ClampD(cfg["denied_window_s"], p.DeniedWindowSeconds, 5, 600, "denied_window_s", notes);

        p.StormMaxWrites = ClampI(cfg["write_max"], p.StormMaxWrites, 5, 600, "write_max", notes);
        p.StormWindowSeconds = ClampD(cfg["write_window_s"], p.StormWindowSeconds, 1, 300, "write_window_s", notes);
        p.StormCooldownSeconds = ClampD(cfg["write_cooldown_s"], p.StormCooldownSeconds, 0, 60, "write_cooldown_s", notes);
        if (cfg["write_enforce"] is { } we) p.StormEnforce = Devices.Device.Truthy(we);

        return p;
    }

    /// <summary>
    /// 回执里的策略段（字段名与 `presets.guard` 一致，改完立刻能对表）。
    /// `enabled` 恒为 true：它是只读真值，不是可写开关。
    /// </summary>
    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["cpu_warn_c"] = CpuWarnC,
        ["cpu_crit_c"] = CpuCritC,
        ["gpu_warn_c"] = GpuWarnC,
        ["gpu_crit_c"] = GpuCritC,
        ["warn_s"] = WarnSeconds,
        ["crit_s"] = CritSeconds,
        ["clear_s"] = ClearSeconds,
        ["hysteresis_c"] = HysteresisC,
        ["reraise_s"] = ReRaiseSeconds,
        ["denied_count"] = DeniedWarnCount,
        ["denied_window_s"] = DeniedWindowSeconds,
        ["write_max"] = StormMaxWrites,
        ["write_window_s"] = StormWindowSeconds,
        ["write_cooldown_s"] = StormCooldownSeconds,
        ["write_enforce"] = StormEnforce,
    };

    private static double ClampD(JsonNode? node, double fallback, double lo, double hi, string key, List<string> notes)
    {
        if (node is null) return fallback;
        if (!Bounds.TryToDouble(node, out var v) || double.IsNaN(v) || double.IsInfinity(v))
        {
            notes.Add($"{key} 不是数字，已忽略（保持 {fallback:0.#}）");
            return fallback;
        }
        var c = Math.Clamp(v, lo, hi);
        if (Math.Abs(c - v) > 1e-9) notes.Add($"{key}（{v:0.#}）超出 [{lo:0.#}, {hi:0.#}]，已按 {c:0.#} 处理");
        return c;
    }

    private static int ClampI(JsonNode? node, int fallback, int lo, int hi, string key, List<string> notes)
    {
        if (node is null) return fallback;
        // ⚠️ 与 ClampD 同一条规矩：NaN / 无穷都不是可用配置。早先漏了 Infinity，
        //    `1e999` 会先被 (int) 转成 int.MinValue 再钳到下限（write_max 从 60 变 5），
        //    看起来"配置生效了"其实是静默换了一个用户没写过的数字。
        if (!Bounds.TryToDouble(node, out var v) || double.IsNaN(v) || double.IsInfinity(v))
        {
            notes.Add($"{key} 不是数字，已忽略（保持 {fallback}）");
            return fallback;
        }
        // ⚠️ 先在 double 空间钳到 [lo, hi] 再转 int：有限的超大值（如 1e300）虽然过了
        //    NaN / Infinity 检查，直接 `(int)Math.Round(v)` 仍会溢出成 int.MinValue，
        //    再钳到下限 —— 对 write_max 就是 600 变成 5（把护栏收得极紧、正常写也被熔断）。
        var rounded = Math.Round(v);
        var c = (int)Math.Clamp(rounded, lo, hi);
        if (c != rounded) notes.Add($"{key}（{v:0.#}）超出 [{lo}, {hi}]，已按 {c} 处理");
        return c;
    }
}
