namespace QControl.Core.Safety;

/// <summary>
/// **硬件防护判定器**（纯逻辑：不读时钟、不碰硬件、不碰配置）。
///
/// <para>
/// 它回答一个问题：**这台机器现在有没有"该让人知道"的状态**。输入是每拍一份
/// <see cref="GuardSample"/>，输出仍然成立的告警、这一拍新产生的告警、这一拍恢复的告警。
/// 时间由调用方传（秒，单调递增即可）—— 单测直接喂假时间，不靠 Sleep 等真时间。
/// </para>
///
/// <para>
/// 七类判据（前六类都要求**持续成立**，绝不一拍定案）：
/// <list type="number">
/// <item><b>高温</b>：CPU / GPU 任一路越过告警线并持续 <see cref="GuardPolicy.WarnSeconds"/>；</item>
/// <item><b>危险温度</b>：越过危险线并持续 <see cref="GuardPolicy.CritSeconds"/>（比高温短）；</item>
/// <item><b>温度读数不可信</b>：读回了越界的值，超温判据因此无从成立（见 <see cref="GuardCodes.TempUnreadable"/>）；</item>
/// <item><b>风扇卡死</b>：由 `FanStuckGuard` 判完传上来，这里只抬成告警（不自作主张再判一遍）；</item>
/// <item><b>EC 无响应</b>：断路器断开（写已自动停，见 `EcBreaker`）；</item>
/// <item><b>写入被拒</b>：本该能写的场景（有权限 + 总闸开）下，窗口内被拒 ≥ N 次；</item>
/// <item><b>写入速率超限</b>：写命令在窗口内超过阈值（写命令失控循环的形态）。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 为什么"写入被拒"要卡"本该能写"：非管理员 / 总闸关着时，写被拒是**预期行为**，
/// 每秒报一条只会把真正的异常盖掉。那种情况由 `/api/status` 的 `env.write_ok` 说清楚。
/// </para>
/// <para>
/// ⚠️ 恢复也有迟滞（<see cref="GuardPolicy.ClearSeconds"/> + <see cref="GuardPolicy.HysteresisC"/>）：
/// 温度在阈值上下抖 0.5 ℃ 时，告警不该反复亮灭。
/// </para>
/// </summary>
public sealed class GuardWatch
{
    private sealed class ActiveState
    {
        public GuardSeverity Severity;
        public double FirstMet;        // 条件第一次成立（用来算"持续了多久"）
        public double LastMet;         // 最近一次成立
        public double ClearSince;      // 从什么时候开始不成立（NaN = 现在成立）
        public bool Raised;            // 是否已经发出过告警（每段只发一次）
        public string Detail = "";
    }

    private readonly Dictionary<string, ActiveState> _active = new(StringComparer.Ordinal);

    /// <summary>每个代码最近一次恢复的时刻（用于 <see cref="GuardPolicy.ReRaiseSeconds"/> 去重）。</summary>
    private readonly Dictionary<string, double> _clearedAt = new(StringComparer.Ordinal);

    /// <summary>被拒次数的时间序列（只留窗口内的）。</summary>
    private readonly List<(double At, int Delta)> _denied = [];

    private int _lastDeniedTotal = -1;

    /// <summary>锁内访问策略与判定状态：配置热加载在 HTTP 线程，判定在采样线程。</summary>
    private readonly object _gate = new();
    private GuardPolicy _policy = GuardPolicy.CreateDefault();

    /// <summary>当前策略。App 层每次改配置都换一份（本类不做配置读取）。</summary>
    public GuardPolicy Policy
    {
        get { lock (_gate) return _policy; }
        set { lock (_gate) _policy = value; }
    }

    /// <summary>当前仍然成立的告警（快照，按级别降序）。</summary>
    public IReadOnlyList<GuardAlert> Active
    {
        get
        {
            lock (_gate)
            {
                var list = new List<GuardAlert>(_active.Count);
                foreach (var (code, a) in _active)
                {
                    // 还在攒持续时间的条件不算"告警"（避免界面闪一下又消失）
                    if (!a.Raised) continue;
                    list.Add(new GuardAlert(code, a.Severity, GuardCodes.Title(code), a.Detail,
                        Math.Max(0, a.LastMet - a.FirstMet)));
                }
                list.Sort((x, y) => y.Severity.CompareTo(x.Severity));
                return list;
            }
        }
    }

    /// <summary>清空全部状态（采集期间 / 用户手动复位时用）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _active.Clear();
            _clearedAt.Clear();      // 连冷却记录一起清：重置之后再次出现应当如实报一条
            _denied.Clear();
            _lastDeniedTotal = -1;
        }
    }

    /// <summary>
    /// 判一拍。<paramref name="now"/> 单位秒（单调递增）。
    /// 整拍持锁：一拍内多次读 Policy，不能让热加载把新旧阈值混进同一次判定。
    /// </summary>
    public GuardSnapshot Update(double now, GuardSample s)
    {
        lock (_gate) return UpdateLocked(now, s);
    }

    private GuardSnapshot UpdateLocked(double now, GuardSample s)
    {
        var raised = new List<GuardAlert>();
        var cleared = new List<string>();

        // ---------------- 温度 ----------------
        // 两路各取"最热的那一个有效读数"：一台机器上 CPU 与 GPU 的合理线差很多，
        // 所以分开判，只在 Code 上合并成一条（Detail 里写清是哪一路）。
        var cpu = Valid(s.CpuTempC);
        var gpu = Valid(s.GpuTempC);

        Evaluate(GuardCodes.ThermalCritical, CriticalTemp(cpu, gpu), GuardSeverity.Critical,
            now, Policy.CritSeconds,
            () => TempDetail(cpu, gpu, true), raised, cleared);

        // 危险档**已经报出来**之后才不再单独报"高温"（同一次过热说两遍没有意义）。
        // 危险档刚进入、还在攒 CritSeconds 时不能提前退高温档：否则持续 100 ℃ 以上
        // 会出现几秒"一条温度告警都没有"的空窗（2026-12-26 审查）。
        if (!_active.TryGetValue(GuardCodes.ThermalCritical, out var critState) || !critState.Raised)
            Evaluate(GuardCodes.ThermalHigh, HighTemp(cpu, gpu), GuardSeverity.Warn,
                now, Policy.WarnSeconds,
                () => TempDetail(cpu, gpu, false), raised, cleared);
        else
            Retire(GuardCodes.ThermalHigh, now, cleared, silent: true);

        // ---------------- 温度读数本身不可信 ----------------
        // 越界读数按"没读到"处理（见 Valid），但"没读到"和"读回一个不可能的数"必须分开说：
        // 后者要么是传感器坏了、要么是真的烧到量程之外，两种情况下超温判据都**永远不成立**，
        // 静默才是最大的问题。是否抬这条由 App 层决定（只在 EC 偏移可信的机器上抬）。
        Evaluate(GuardCodes.TempUnreadable, s.TempUnreadable is not null, GuardSeverity.Warn,
            now, Policy.WarnSeconds,
            () => s.TempUnreadable!, raised, cleared);

        // ---------------- 风扇卡死 ----------------
        Evaluate(GuardCodes.FanStuck, s.FanStuck, GuardSeverity.Warn, now, 0,
            () => FanStuckDetail(s), raised, cleared);

        // ---------------- EC 链路 ----------------
        Evaluate(GuardCodes.EcLinkLost, s.EcLinkOpen, GuardSeverity.Warn, now, 0,
            () => string.IsNullOrWhiteSpace(s.EcLinkError)
                ? "EC 连续往返失败，写入已自动暂停"
                : $"EC 连续往返失败，写入已自动暂停：{s.EcLinkError}",
            raised, cleared);

        // ---------------- 写入被拒 ----------------
        TrackDenied(now, s.DeniedWritesTotal);
        var deniedCount = DeniedInWindow(now);
        // ⚠️ 只在"本该能写"时才判：非管理员 / 总闸关着时被拒是**预期行为**，
        //    每秒报一条只会把真正的异常（arm 没拿到 / 速率熔断）盖掉。
        var deniedIsAbnormal = s.WritesAllowed && s.Admin;
        Evaluate(GuardCodes.WriteDenied, deniedIsAbnormal && deniedCount >= Policy.DeniedWarnCount,
            GuardSeverity.Warn, now, 0,
            () => $"最近 {Policy.DeniedWindowSeconds:0} 秒内有 {deniedCount} 次写命令被守卫拒绝"
                  + (s.WritesAllowed && s.Admin ? "（权限与总闸都正常，通常是 arm 授权没拿到）"
                                                : "（当前不允许写，属预期行为）"),
            raised, cleared);

        // ---------------- 写入速率 ----------------
        // 熔断本身是个"到点自动恢复"的短事件，所以 hold = 0：这一拍看到就报。
        // 同一段熔断只报一次（状态机里的 Raised 位），不会在熔断期间每拍刷一条。
        Evaluate(GuardCodes.WriteStorm, s.StormTripped, GuardSeverity.Warn, now, 0,
            () => $"EC 写入速率超过护栏（{Policy.StormMaxWrites} 次 / {Policy.StormWindowSeconds:0} 秒，"
                  + $"已累计熔断 {s.StormBlocks} 次）"
                  + (Policy.StormEnforce ? "，多余写命令已拦下" : "，当前只告警未拦截"),
            raised, cleared);

        // ---------------- EC 设定漂移 ----------------
        // 不是"读数异常"，是"前提变了"：EC 里有别人在动 —— 该让人知道，但不按"硬件出事"处理。
        Evaluate(GuardCodes.EcDrift, s.EcDrift is not null, GuardSeverity.Info, now, 0,
            () => s.EcDrift ?? "EC 设定被外部改写", raised, cleared);

        // 新产生的告警：把"持续了多久"补上（Raised 时 LastMet 就是 now）
        var activeList = Active;
        var highest = activeList.Count == 0 ? (GuardSeverity?)null : activeList[0].Severity;
        return new GuardSnapshot(activeList, raised, cleared, highest);
    }

    // ================================================================ 判据

    /// <summary>
    /// 这一路温度能不能进阈值判据：越界值一律当"没读到"。
    ///
    /// <para>
    /// 为什么要滤：EC 抖动 / 偏移读错时会吐 0 或 4294967295，那种值一旦进判据就等于
    /// 把"高温"点着（未适配机型上会天天误报）。
    /// </para>
    /// <para>
    /// ⚠️ 滤掉之后**不代表没问题**：传感器坏了或机器真的烧到量程外时，超温判据同样
    /// 永远不成立。所以越界本身由 <see cref="GuardCodes.TempUnreadable"/> 单独报出来，
    /// 别让"读不到"和"读到的不可能"混成同一种沉默（2026-12-09）。
    /// </para>
    /// </summary>
    private static double? Valid(double? t)
        => t is { } v && v > 0 && v <= 120 ? v : null;

    private bool HighTemp(double? cpu, double? gpu)
    {
        var limit = Math.Min(Policy.HysteresisC, 5);
        return (cpu is { } c && c >= Policy.CpuWarnC - (IsActive(GuardCodes.ThermalHigh) ? limit : 0))
            || (gpu is { } g && g >= Policy.GpuWarnC - (IsActive(GuardCodes.ThermalHigh) ? limit : 0));
    }

    private bool CriticalTemp(double? cpu, double? gpu)
    {
        var limit = Math.Min(Policy.HysteresisC, 5);
        var back = IsActive(GuardCodes.ThermalCritical) ? limit : 0;
        return (cpu is { } c && c >= Policy.CpuCritC - back)
            || (gpu is { } g && g >= Policy.GpuCritC - back);
    }

    private bool IsActive(string code) => _active.ContainsKey(code);

    private static string TempDetail(double? cpu, double? gpu, bool crit)
    {
        var parts = new List<string>(2);
        if (cpu is { } c) parts.Add($"CPU {c:0.#} ℃");
        if (gpu is { } g) parts.Add($"GPU {g:0.#} ℃");
        return parts.Count == 0 ? "没有可信的温度读数" : string.Join(" / ", parts);
    }

    private static string FanStuckDetail(GuardSample s)
    {
        var name = s.FanStuckFan switch
        {
            1 => "CPU 风扇",
            2 => "GPU 风扇",
            3 => "SYS 风扇",
            _ => "风扇",
        };
        var reason = s.FanStuckReason switch
        {
            "hot" => "高温不转",
            "swing" => "温度变了转速不跟",
            "duty" => "下发了目标转速但转速不跟",
            _ => "转速不动",
        };
        return $"{name}：{reason}（自救逻辑见 /api/fancurve 的 guard 段）";
    }

    // ================================================================ 状态机

    /// <summary>
    /// 一条判据的状态机。四件事：**持续够久才报**、**升级要再报**、**恢复要连续成立**、
    /// **同一段只报一次**（<see cref="GuardPolicy.ReRaiseSeconds"/> 内再犯不重复记）。
    /// </summary>
    private void Evaluate(string code, bool met, GuardSeverity severity, double now, double holdSeconds,
                          Func<string> detail, List<GuardAlert> raised, List<string> cleared)
    {
        if (met)
        {
            if (!_active.TryGetValue(code, out var a))
            {
                a = new ActiveState { Severity = severity, FirstMet = now, LastMet = now, ClearSince = double.NaN };
                _active[code] = a;
            }

            a.LastMet = now;
            a.ClearSince = double.NaN;
            var d = detail();
            a.Detail = d;

            // 升级（warn → critical）要再报一条；同级别不重复。
            if (a.Raised && severity > a.Severity)
            {
                a.Severity = severity;
                raised.Add(new GuardAlert(code, severity, GuardCodes.Title(code), d, now - a.FirstMet));
                return;
            }

            if (!a.Raised && now - a.FirstMet >= holdSeconds)
            {
                a.Raised = true;
                a.Severity = severity;
                if (InCooldown(code, now)) return;      // 刚恢复又犯：状态照常显示，日志不重复记
                raised.Add(new GuardAlert(code, severity, GuardCodes.Title(code), d, now - a.FirstMet));
            }
            return;
        }

        if (!_active.TryGetValue(code, out var cur)) return;
        if (double.IsNaN(cur.ClearSince)) cur.ClearSince = now;

        if (now - cur.ClearSince >= Policy.ClearSeconds)
            Retire(code, now, cleared);
    }

    private void Retire(string code, double now, List<string> cleared, bool silent = false)
    {
        if (!_active.Remove(code)) return;
        _clearedAt[code] = now;
        if (!silent) cleared.Add(code);
    }

    private bool InCooldown(string code, double now)
        => _clearedAt.TryGetValue(code, out var at) && now - at < Policy.ReRaiseSeconds;

    // ================================================================ 被拒次数

    /// <summary>
    /// 把"累计被拒次数"换算成窗口内的增量。用累计值相减而不是逐次上报：
    /// 采样线程可能漏拍（EC 慢的时候一拍要几百毫秒），漏掉的那几次不会被算丢。
    /// </summary>
    private void TrackDenied(double now, int total)
    {
        if (total < 0) return;
        if (_lastDeniedTotal < 0)
        {
            _lastDeniedTotal = total;      // 第一拍只建基线，不把历史欠账算进窗口
            return;
        }
        if (total > _lastDeniedTotal)
            _denied.Add((now, total - _lastDeniedTotal));
        _lastDeniedTotal = total;

        var cutoff = now - Math.Max(1, Policy.DeniedWindowSeconds);
        _denied.RemoveAll(x => x.At < cutoff);
    }

    private int DeniedInWindow(double now)
    {
        var cutoff = now - Math.Max(1, Policy.DeniedWindowSeconds);
        var sum = 0;
        foreach (var (at, d) in _denied)
            if (at >= cutoff) sum += d;
        return sum;
    }
}
