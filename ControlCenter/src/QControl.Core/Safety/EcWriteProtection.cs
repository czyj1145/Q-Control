using QControl.Core.Model;

namespace QControl.Core.Safety;

/// <summary>
/// EC 写入的**禁写名单**（"这道命令无论谁调都不许写"）。
///
/// <para>
/// 为什么需要一张写不进代码路径的名单：我们的写入口不止业务方法，还有一个
/// **逆向调试口** `POST /api/ec/raw`（可以指定任意子命令 + 写组）。业务代码里
/// "这条命令别写"是靠注释和人的自觉，而调试口是任何人都能调的 —— 一条谁也没标定过
/// 的写命令，后果可能是把固件状态写坏、下次开机直接黑屏。
/// </para>
///
/// <para>
/// 名单里的两条都是**项目里已经写死的结论**（`cmd-table.json` 与协议笔记）：
/// <list type="bullet">
/// <item><c>0x0400</c>：EC 事件确认位（写侧清性能键 / 控制中心键 / 摄像头键标志），
/// 读侧只回常量、无有效读回判据，从没有过写标定；</item>
/// <item><c>0x0204</c>：HSRE，原厂证据指向高刷开关但**未实测**，改的是显示输出。</item>
/// </list>
/// 它们不是"危险命令"（那类走 arm 二次确认），是"**没有足够证据去写**" ——
/// 二次确认也不该放行，因为没有可回滚的路径。
/// </para>
///
/// <para>
/// ⚠️ 内置两条**不可移除**：`presets.guard` 只能往里**追加**，不能删内置项 ——
/// 否则把配置改成空数组就等于把护栏拆了，而这个动作不该由一个 JSON 键决定。
/// </para>
/// </summary>
public sealed class EcWriteShield
{
    /// <summary>内置禁写项：子命令 → 拒绝理由（给用户/日志看，必须说清"为什么"）。</summary>
    public static readonly IReadOnlyDictionary<ushort, string> BuiltIn =
        new Dictionary<ushort, string>
        {
            [0x0400] = "0x0400 是 EC 事件确认位（无写标定、无有效读回判据），拒绝下发",
            [0x0204] = "0x0204（HSRE）未实测，原厂证据指向屏幕高刷开关，拒绝下发",
        };

    private readonly object _lock = new();
    private readonly Dictionary<ushort, string> _extra = new();

    /// <summary>全部禁写项（内置 + 用户追加）。</summary>
    public IReadOnlyList<ushort> All
    {
        get
        {
            lock (_lock)
            {
                var set = new HashSet<ushort>(BuiltIn.Keys);
                foreach (var k in _extra.Keys) set.Add(k);
                var list = set.ToList();
                list.Sort();
                return list;
            }
        }
    }

    /// <summary>这条写命令被禁的理由；null = 允许写。</summary>
    public string? DenyReason(ushort sub)
    {
        if (BuiltIn.TryGetValue(sub, out var why)) return why;
        lock (_lock) return _extra.TryGetValue(sub, out var e) ? e : null;
    }

    /// <summary>
    /// 用配置里的追加项重建（内置项永远在）。
    /// 配置写法：<c>presets.guard.ec_deny = ["0x0601", "0x0210"]</c>；解析不出来的项忽略。
    /// </summary>
    public IReadOnlyList<string> Reload(IEnumerable<string>? extraSubs)
    {
        var notes = new List<string>();
        var parsed = new Dictionary<ushort, string>();
        foreach (var raw in extraSubs ?? [])
        {
            if (CmdTable.Parse(raw) is not { } sub)
            {
                notes.Add($"ec_deny 里的「{raw}」不是合法子命令号，已忽略");
                continue;
            }
            if (BuiltIn.ContainsKey(sub)) continue;      // 内置的不用重复加
            parsed[sub] = $"{CmdTable.Hex(sub)} 在 presets.guard.ec_deny 里，按配置拒绝下发";
        }

        lock (_lock)
        {
            _extra.Clear();
            foreach (var (k, v) in parsed) _extra[k] = v;
        }
        return notes;
    }
}

/// <summary>
/// **EC 写入速率护栏**（滑动窗口 + 到点自动恢复的熔断）。
///
/// <para>
/// 为什么需要它：EC 是一颗 51 单片机，一条写命令在固件里要忙等几百毫秒。风扇曲线、
/// 背光联动、热键、拔插电自动切档、采集探针**分属不同线程**，谁也不知道别人刚写了几笔；
/// 一旦某个循环写错了（比如每拍都写、或重试没退避），就会把 EC 拖到不响应 ——
/// 那时表现为"温度不更新、风扇不动"，而根因是**我们自己发的太密**。
/// 断路器（`EcBreaker`）处理的是"已经不理人了"，这里处理的是"别把它逼到那一步"。
/// </para>
///
/// <para>
/// 判定：最近 <see cref="WindowSeconds"/> 秒内写次数 ≥ <see cref="MaxWrites"/> ⇒ 熔断
/// <see cref="CooldownSeconds"/> 秒，这期间的写一律拒绝（如实报错，不假装成功）。
/// 到点自动放行，不需要人工干预；累计熔断次数只用于诊断。
/// </para>
///
/// <para>
/// ⚠️ 默认 60 次 / 10 秒，比正常使用高一个数量级（曲线 5~6 秒一笔、背光一下三笔）——
/// 它只该在**写命令失控循环**时响，不该对用户的操作指手画脚。
/// ⚠️ <see cref="Enforce"/> = false 时只统计与告警、不拦（排查期用）。
/// </para>
/// </summary>
public sealed class WriteStormGuard
{
    private readonly Queue<double> _times = new();
    private readonly object _lock = new();
    private double _blockedUntil;
    private int _blocks;
    private double _lastTripAt;
    private int _maxWrites = 60;
    private double _windowSeconds = 10;
    private double _cooldownSeconds = 3;
    private bool _enforce = true;

    /// <summary>窗口内允许的最大写次数。</summary>
    public int MaxWrites { get { lock (_lock) return _maxWrites; } set { lock (_lock) _maxWrites = value; } }

    /// <summary>滑动窗口（秒）。</summary>
    public double WindowSeconds { get { lock (_lock) return _windowSeconds; } set { lock (_lock) _windowSeconds = value; } }

    /// <summary>熔断持续时间（秒）。</summary>
    public double CooldownSeconds { get { lock (_lock) return _cooldownSeconds; } set { lock (_lock) _cooldownSeconds = value; } }

    /// <summary>是否真的拦下超限的写。false = 只统计（告警照报）。</summary>
    public bool Enforce { get { lock (_lock) return _enforce; } set { lock (_lock) _enforce = value; } }

    /// <summary>原子替换整组护栏参数：不能让 Allow 在热加载途中读到半新半旧的配置。</summary>
    public void Apply(int maxWrites, double windowSeconds, double cooldownSeconds, bool enforce)
    {
        lock (_lock)
        {
            _maxWrites = maxWrites;
            _windowSeconds = windowSeconds;
            _cooldownSeconds = cooldownSeconds;
            _enforce = enforce;
        }
    }

    /// <summary>本次进程累计熔断几次（诊断用；成功不会清零）。</summary>
    public int Blocks
    {
        get { lock (_lock) return _blocks; }
    }

    /// <summary>现在是否处在熔断期。</summary>
    public bool Tripped(double now)
    {
        lock (_lock) return now < _blockedUntil;
    }

    /// <summary>距离自动放行还有几秒（没熔断 = 0）。</summary>
    public double RetryIn(double now)
    {
        lock (_lock) return now < _blockedUntil ? Math.Max(0, Math.Round(_blockedUntil - now, 1)) : 0;
    }

    /// <summary>窗口内当前有多少次写（给状态接口看）。</summary>
    public int CountInWindow(double now)
    {
        lock (_lock)
        {
            Trim(now);
            return _times.Count;
        }
    }

    /// <summary>
    /// 这条写命令能不能发。**允许时会把本次写记进窗口**（调用方不必再调别的）。
    /// 返回 false 时调用方必须如实拒绝（抛守卫异常），不要"再试一下看看"。
    /// </summary>
    public bool Allow(double now)
    {
        lock (_lock)
        {
            Trim(now);

            if (now < _blockedUntil)
            {
                // 只告警不拦截时这些写是真的发出去了 ⇒ 必须照常记账。
                // 以前这里直接 return true，冷却期内的写全从窗口里消失，/api/guard 的
                // "最近 N 次" 与真实写数对不上，排查写命令失控时看不到还在继续写。
                if (!Enforce) _times.Enqueue(now);
                return !Enforce;
            }

            if (_times.Count >= MaxWrites)
            {
                // 走到这里已经确定不在冷却期（上面那句提前返回了），所以这就是一次新的熔断；
                // 原来那层 now >= _blockedUntil 判断恒为真，留着只会让人以为冷却期还会 +1。
                _blockedUntil = now + CooldownSeconds;
                _blocks++;
                _lastTripAt = now;
                if (!Enforce) _times.Enqueue(now);   // 这一笔同样放行了，也要进窗口
                return !Enforce;
            }

            _times.Enqueue(now);
            return true;
        }
    }

    /// <summary>给 `/api/guard` 与拒绝文案用的一句话。</summary>
    public string BlockMessage(double now)
        => $"EC 写入速率超限（{MaxWrites} 次 / {WindowSeconds:0} 秒），已暂停写入，"
           + $"{RetryIn(now):0.#} 秒后自动恢复（累计熔断 {Blocks} 次）";

    /// <summary>最近一次熔断的时刻（秒；0 = 从没熔断过）。</summary>
    public double LastTripAt
    {
        get { lock (_lock) return _lastTripAt; }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _times.Clear();
            _blockedUntil = 0;
            _blocks = 0;
            _lastTripAt = 0;
        }
    }

    private void Trim(double now)
    {
        var cutoff = now - Math.Max(0.001, WindowSeconds);
        while (_times.Count > 0 && _times.Peek() < cutoff) _times.Dequeue();
    }
}
