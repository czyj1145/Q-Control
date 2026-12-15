using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.App;

/// <summary>
/// 「加一段 CPU 负载，看哪路风扇起来」—— 一键采集里的**因果**证据段。
///
/// 为什么要自己造负载：温度偏移靠"跟谁一起动"能算，风扇归属却算不出来 ——
/// 一台闲置的机器上两路转速都是常数，相关性没有意义；而用户自己也未必愿意开游戏。
/// 这里在采集快结束时给 CPU 加 45 秒满载（按逻辑核数起线程，每小段让一次时间片），
/// 期间按 250ms 采帧，于是"哪一路转速跟着起来"变成了实打实的观测。
/// 时长是两轮真机对比后定的：13 秒只推 2°C（2026-11-14），30 秒在这台机器上
/// 也只能推 8°C（2026-12-06，功耗稳定在 79W —— 这是 beast 档下 DPTF/BIOS 的动态墙，
/// 用户态再加线程也顶不上去）。所以拉到 45 秒，让热量有更多时间积累过风扇拐点。
///
/// 边界（报里都写明，不装懂）：
///   · **只加 CPU，不加 GPU**：程序里没有可用的 GPU 计算/渲染通道（界面是软件渲染），
///     所以结论只到"哪一路是 CPU 风扇"，另一路按"剩下的那路"记作 GPU 风扇；
///   · 很多模具的固件是**按整机最高温同时驱动两路**，那种机器两路一起升，
///     这个方法分不出来 —— 由 <see cref="FanRoleAdvisor"/> 判成"不判"，不硬给结论；
///   · 离电 / 限频的机器上负载可能拉不起功耗，这一轮同样只留下"没拉起来"的记录。
///
/// 安全：只跑普通用户态线程，不加电压、不改频率、不写 EC；约 53 秒后一定停（finally 里停）。
/// 期间暂停自己的风扇曲线 —— 它每秒写一次 UFA，会和"固件自己在调速"混在一起。
/// </summary>
internal static class CpuLoadProbe
{
    /// <summary>总时长：3 秒基线 + 45 秒负载 + 5 秒恢复。</summary>
    public const int TotalSeconds = 53;

    private const int BaseMs = 3000;
    private const int LoadMs = 45000;
    private const int SampleMs = 250;

    /// <summary>这一段的产出：给推断用的三段帧 + 给采集包的摘要。</summary>
    public sealed record Result(
        JsonObject Json,
        IReadOnlyList<LayoutSample> Baseline,
        IReadOnlyList<LayoutSample> Loaded,
        IReadOnlyList<LayoutSample> Recovery,
        bool Ran,
        string? Skip);

    public static Result Run(AppState st, Action<string> stage)
    {
        stage ??= _ => { };

        var (ecOk, ecWhy) = st.Ec.Transport.Available();
        if (!ecOk) return Skipped("连不上 EC（" + (ecWhy ?? "原因未知") + "）");
        if (EcSampling.StatusFrame(st) is null) return Skipped("读不到 status 帧（档案里没有 status 命令）");

        var baseline = new List<LayoutSample>();
        var loaded = new List<LayoutSample>();
        var recovery = new List<LayoutSample>();

        var fanWasRunning = st.Fan.Running;
        // ⚠️ 这里**不**清 ObserveStopRequested（2026-12-06）：清掉就等于把用户在采样/写验证
        //    那两段里按下的「结束」吞掉 —— 他得再等完 53 秒满载才有反应。本轮标志只在
        //    AppState.ExportMachineProfile 入口清一次。
        var sw = Stopwatch.StartNew();
        var stopBurnAt = BaseMs + LoadMs;
        var durationMs = TotalSeconds * 1000;
        // ⚠️ 按核数伸缩、每个核都用上（2026-12-06 第五次调）：
        //   留 4 核的做法在 4 核机器上等于只剩 1 个线程 —— 别的机器核数不同，不能写死预留量。
        //   "卡死"的根因也不在线程数，而在不让出时间片：每小段 Sleep(0)（见 Burn）之后
        //   界面与采样随时能上，就不需要预留核。
        var threads = Math.Clamp(Environment.ProcessorCount, 2, 64);

        var burnStarted = false;
        var burnStopped = false;
        var contended = false;
        long lastSample = -SampleMs;
        // 满载倒计时：每半秒把"还剩 N 秒"写进阶段文本（界面进度行与小窗都直接念它）。
        // 只报真实剩余时间，不按百分比 —— 与项目其它进度同一条规矩。
        long lastCountdown = long.MinValue / 2;

        // 采样线程抬到 AboveNormal：负载线程是 Normal，系统会优先调度我们这一根，
        // 保证"满载 30 秒"里每 250ms 那一帧照常采到（否则 load 段 0 帧）。
        var prevPriority = Thread.CurrentThread.Priority;

        // ⚠️ **必须退出 EcoQoS（能效模式）**（2026-12-06 实测定位）：
        //    控制中心是后台进程，Windows 11 会把它的线程只调度到 E 核上 ——
        //    这台机器 24 个逻辑核里 16 个是 E 核 ⇒ 满载时最多只能吃到 16/24 ≈ 66%，
        //    实测进程 CPU 时间正好 15.9 核、封装功耗只涨 5W、温度涨 4℃，风扇纹丝不动。
        //    关掉进程级的"执行速度限制"之后，P 核才参与进来。
        var ecoqosOff = EcoQos.Disable();

        stage("空载记风扇基线…");

        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            // ⚠️ 必须**交回固件**（release:true），不能只停写（release:false）。
            //    EC 拿到非零 UFA 就一直照它转：只停写的话，风扇会钉在我们最后写的那个 %上，
            //    加 30 秒满载转速纹丝不动 —— 于是「哪一路跟着 CPU 起来」永远判不出来，
            //    而报告里只会写"这段负载没把温度推到拐点"，看起来像正常现象
            //    （2026-11-30 真机采集实测：基线 2994 转，满载 30 秒只变了 8 转）。
            if (fanWasRunning) st.Fan.Stop(release: true);

            while (sw.ElapsedMilliseconds < durationMs && !st.ObserveStopRequested)
            {
                var el = sw.ElapsedMilliseconds;

                // 原厂在这 53 秒里被计划任务 / 服务拉起来 ⇒ EC 通道整个让出去（闸门挡住所有读），
                // 后面每一帧都是空的。继续满载只是让用户在"EC 已经不可用"的状态下多热一分钟，
                // 采到的还是残缺数据 ⇒ 立刻收手，原因写进采集包（2026-12-09）。
                if (st.EcContended) { contended = true; break; }

                if (!burnStarted && el >= BaseMs)
                {
                    burnStarted = true;
                    lastCountdown = el;
                    stage($"CPU 全核满载 {LoadMs / 1000} 秒（风扇会响，属正常）…");
                    Burn.Start(threads);
                }
                else if (burnStarted && !burnStopped && el >= stopBurnAt)
                {
                    burnStopped = true;
                    Burn.Stop();
                    stage("停载，等风扇降速…");
                }
                else if (burnStarted && !burnStopped && el - lastCountdown >= 500)
                {
                    // 满载中：剩余秒数向上取整，别让最后一秒刚亮就变 0。
                    lastCountdown = el;
                    var leftS = Math.Max(0, (stopBurnAt - el + 999) / 1000);
                    stage($"CPU 全核满载 · 还剩 {leftS} 秒（风扇会响，属正常）…");
                }

                if (el - lastSample >= SampleMs)
                {
                    lastSample = el;
                    var frame = EcSampling.StatusFrame(st);
                    if (frame is not null)
                    {
                        var (cpuW, cpuT, gpuT) = EcSampling.Refs(st, EcSampling.Snapshot(st));
                        var s = new LayoutSample(cpuW ?? double.NaN, cpuT ?? double.NaN, gpuT ?? double.NaN, frame);
                        if (el < BaseMs) baseline.Add(s);
                        else if (el < stopBurnAt) loaded.Add(s);
                        else recovery.Add(s);
                    }
                }

                Thread.Sleep(20);
            }
        }
        finally
        {
            Burn.Stop();
            if (ecoqosOff) EcoQos.Restore();
            try { Thread.CurrentThread.Priority = prevPriority; } catch { /* 还原失败无所谓 */ }
            if (fanWasRunning)
            {
                try { st.Fan.Start(); } catch { /* 恢复失败留在日志，别让采集白跑 */ }
            }
        }

        var json = new JsonObject
        {
            ["attempted"] = true,
            ["seconds"] = TotalSeconds,
            ["load_seconds"] = LoadMs / 1000,
            ["threads"] = threads,
            ["samples"] = new JsonObject
            {
                ["baseline"] = baseline.Count,
                ["load"] = loaded.Count,
                ["recovery"] = recovery.Count,
            },
            ["cpu_power_w"] = new JsonObject
            {
                ["baseline"] = Round(Mean(baseline, s => s.CpuPowerW)),
                ["load"] = Round(Mean(loaded, s => s.CpuPowerW)),
            },
            ["cpu_temp_c"] = new JsonObject
            {
                ["baseline"] = Round(Mean(baseline, s => s.CpuTempC)),
                ["load"] = Round(Mean(loaded, s => s.CpuTempC)),
            },
        };

        if (contended)
        {
            json["aborted"] = "ec_contended";
            json["aborted_why"] = "负载段期间原厂控制中心启动，EC 通道已让出："
                                  + "这段的帧不完整，风扇归属只按已采到的样本判。";
        }

        return new Result(json, baseline, loaded, recovery, true, null);
    }

    /// <summary>这一段没做成（连不上 EC / 没 status 命令）。留下的是一句具体原因，不是一个空对象。</summary>
    private static Result Skipped(string why)
        => new(new JsonObject { ["attempted"] = false, ["skip"] = why }, [], [], [], false, why);

    private static double? Mean(IReadOnlyList<LayoutSample> samples, Func<LayoutSample, double> pick)
    {
        var vals = samples.Select(pick).Where(v => !double.IsNaN(v)).ToList();
        return vals.Count == 0 ? null : vals.Average();
    }

    private static JsonNode? Round(double? v) => v is null ? null : JsonValue.Create(Math.Round(v.Value, 1));

    /// <summary>
    /// 纯计算线程：每个线程在自己的循环里做浮点运算，直到 <see cref="Stop"/> 被调到。
    ///
    /// 优先级给 BelowNormal：采样本体和界面不能被它抢成幻灯片；
    /// 结果写进静态字段是**防优化**用的 —— 不留下副作用，JIT 有权把整个循环删掉。
    /// </summary>
    /// <summary>
    /// 进程级"执行速度限制"（Windows 11 的 EcoQoS / 能效模式）开关。
    ///
    /// <para>
    /// 后台进程默认会被打上这个标记，调度器只把它放到 E 核上。采集要的是**真满载**：
    /// 24 线程跑满时如果只有 16 个 E 核可用，功耗与温度都推不上去，风扇那一段就没有信号。
    /// 这里在负载期间临时关掉、结束后还原（`SetProcessInformation` +
    /// `ProcessPowerThrottling`，StateMask=0 = 不限制执行速度）。
    /// </para>
    /// </summary>
    private static class EcoQos
    {
        private const int ProcessPowerThrottling = 4;
        private const uint ExecutionSpeed = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct State
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass,
                                                         ref State info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(IntPtr process, int infoClass,
                                                         ref State info, uint size);

        private static bool _wasThrottled;

        /// <summary>进来时的执行速度限制状态（1 = 被限速）。取不到就按"不限速"还原。</summary>
        private static uint _originalMask;

        /// <summary>关掉执行速度限制；返回 true 表示确实改过（需要 <see cref="Restore"/>）。</summary>
        public static bool Disable()
        {
            try
            {
                // 进程对象自带一份句柄：用完必须释放，别留给终结器（同 AppState.Debug / MemTrim）
                using var me = Process.GetCurrentProcess();
                var h = me.Handle;
                var cur = new State { Version = 1 };
                if (GetProcessInformation(h, ProcessPowerThrottling, ref cur, (uint)Marshal.SizeOf<State>()))
                    _originalMask = cur.StateMask & ExecutionSpeed;

                var s = new State { Version = 1, ControlMask = ExecutionSpeed, StateMask = 0 };
                if (!SetProcessInformation(h, ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<State>()))
                    return false;
                _wasThrottled = true;
                return true;
            }
            catch
            {
                return false;   // 老系统没有这个 API：照旧跑，只是可能只吃到 E 核
            }
        }

        /// <summary>
        /// 还原成**进来时的样子**。
        /// ⚠️ 别图省事一律写回"限速"：那会让整个进程在采集结束后被系统只调度到 E 核上，
        ///    界面与 EC 采样都跟着变慢，而且直到重启都恢复不了（2026-12-06 自查）。
        /// </summary>
        public static void Restore()
        {
            if (!_wasThrottled) return;
            _wasThrottled = false;
            try
            {
                using var me = Process.GetCurrentProcess();
                var s = new State { Version = 1, ControlMask = ExecutionSpeed, StateMask = _originalMask };
                SetProcessInformation(me.Handle,
                                      ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<State>());
            }
            catch { /* 还原失败最多是继续满载，不影响正确性 */ }
        }
    }

    private static class Burn
    {
        private static volatile bool _stop = true;
        private static long _sink;

        public static void Start(int threads)
        {
            _stop = false;
            for (var i = 0; i < threads; i++)
            {
                var t = new Thread(() =>
                {
                    // ⚠️ 用**向量**而不是标量开方（2026-12-06 第二次改）：
                    //    标量 sqrt 是串行依赖链（每次等 15~20 个周期），一根线程
                    //    只占住一个执行端口 —— 实测 24 根线程只把封装功耗顶起 5W、
                    //    温度涨 7℃，风扇根本不带动的。改成 Vector<float> 之后
                    //    每条指令吃满 8 个通道（AVX2），才接近"真满载"的功耗。
                    var x = Vector<float>.One;
                    var seed = new Vector<float>(1.0000001f);
                    var n = 0;
                    while (!_stop)
                    {
                        for (var k = 0; k < 4096; k++)
                        {
                            x = Vector.SquareRoot(x * seed + new Vector<float>(k));
                            n = (n + k) * 1103515245 + 12345;
                        }
                        // ⚠️ 每一小段让一次时间片（2026-12-06 用户报障"加负载时界面卡死"）：
                        //    Sleep(0) 把当前时间片余量让给**同优先级的就绪线程**，也就是
                        //    UI Dispatcher 和 EC 采样线程（它们也是 Normal），几乎不损失
                        //    利用率，却再也不会把界面与采样饿死。别用 Sleep(1)：那会让
                        //    功耗掉一截（实测 BelowNormal / 让出过多只有 ~79W）。
                        Thread.Sleep(0);
                    }
                    Interlocked.Exchange(ref _sink, (long)x[0] ^ n);
                })
                {
                    IsBackground = true,
                    // ⚠️ 别用 BelowNormal：系统里任何一点别的活都会把它压下去，
                    //    实测那样"满载 30 秒"只把 CPU 拉到 30%，温度几乎不动。
                    // ⚠️ 优先级是**三次试出来的**（2026-12-06）：
                    //    · Highest：24 个高优先级线程把采样线程饿死，load 段采到 0 帧；
                    //    · Normal：采样能跑，但界面线程跟 24 个普通线程抢 CPU，主窗口卡死、
                    //      顶栏显示"数据未更新"（用户实测报障）；
                    //    · BelowNormal（现在）：只在**别人不要的核**上跑 —— 界面与采样
                    //      永远优先，功耗照样顶得起来（EcoQoS 已经关掉，不再被限制到 E 核）。
                    Priority = ThreadPriority.Normal,
                };
                t.Start();
            }
        }

        public static void Stop() => _stop = true;
    }
}
