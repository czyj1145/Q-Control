using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Model;

namespace QControl.Tests;

/// <summary>
/// 风扇曲线状态机的回归测试 —— 全部用假硬件 + 假时钟，不需要真机。
///
/// 这些用例对应的都是**真实事故**：拿 0°C 插值把风扇钉在 30%、切模式后 6 秒没反应、
/// 停止时写下限导致 84°C 下 1500 RPM 锁死、写入被拒后界面仍显示"运行中"。
/// 曲线是散热安全阀，改这里必须过这些测试。
/// </summary>
public sealed class FanCurveEngineTests
{
    /// <summary>假硬件：记账所有写入，可注入异常。</summary>
    private sealed class FakeHw : IFanHardware
    {
        public bool WritesEnabled { get; set; } = true;
        public bool WritesAllowed { get; set; } = true;
        /// <summary>档案有没有风扇写命令（ec.cmd.fan）；false = 固件不认 UFA，Start 必须拒绝。</summary>
        public bool CanWriteFan { get; set; } = true;
        public bool WriteRejected { get; set; }
        public bool AdminOk { get; set; } = true;
        public string? AdminHint => null;

        /// <summary>
        /// EC 里三路各自钉着的值（0 = CPU / 1 = GPU / 2 = SYS），对应 `EcHal._duty`。
        /// 手动风扇走 `/api/ec/fan` 直接写 EC、**不经过引擎**，改的就是这里。
        /// </summary>
        private readonly int?[] _applied = [null, null, null];

        public int? AppliedDutyAt(int index) => index is >= 0 and < 3 ? _applied[index] : null;

        /// <summary>EC 里"我们钉着的值" = 三路里第一个非空（语义同 `EcHal.DutyApplied`）。</summary>
        public int? DutyApplied
        {
            get
            {
                foreach (var d in _applied) if (d is > 0) return d;
                return null;
            }
            set => _applied[0] = value;      // 测试里直接改它 = 改 EC 里 CPU 那一路
        }

        /// <summary>模拟"手动风扇"直接写 EC（不经引擎）：三路各钉一个值。</summary>
        public void SetManual(int? cpu, int? gpu, int? sys)
        {
            _applied[0] = cpu;
            _applied[1] = gpu;
            _applied[2] = sys;
        }

        /// <summary>临时满转态（未开曲线时点了「最大转速」，见 EcHal.SetOemFanMax）。</summary>
        public bool OemFanMax { get; set; }

        /// <summary>CPU 那一路（UFA1）真正写进 EC 的值序列 —— 兼容旧断言。</summary>
        public List<int> Writes { get; } = [];
        /// <summary>GPU 那一路（UFA2）真正写进 EC 的值序列。</summary>
        public List<int> GpuWrites { get; } = [];
        /// <summary>SYS 那一路（UFA3）真正写进 EC 的值序列。</summary>
        public List<int> SysWrites { get; } = [];
        /// <summary>每次调用的原始入参（null = 该路保持 EC 当前值，语义同 EcHal）。</summary>
        public List<(int? Cpu, int? Gpu, int? Sys)> Calls { get; } = [];

        public double? Cpu { get; set; }
        public double? Gpu { get; set; }
        /// <summary>第三路温度；默认 null = 两风扇机型，引擎不该控制 SYS。</summary>
        public double? Sys { get; set; }

        /// <summary>
        /// 这台机器有没有第三路（`Device.SysChannelAllowed`）。SYS 那组用例都按三风扇机配，
        /// 所以默认 true；要测"两风扇机 + 导入原厂曲线顺手写进来的 curve_sys"就显式关掉。
        /// </summary>
        public bool HasSysChannel { get; set; } = true;

        public Exception? ThrowOnWrite { get; set; }

        public void SetFans(int? cpu, int? gpu, int? sys = null)
        {
            if (ThrowOnWrite is not null) throw ThrowOnWrite;
            Calls.Add((cpu, gpu, sys));
            if (cpu is not null) { _applied[0] = cpu; Writes.Add(cpu.Value); }
            if (gpu is not null) { _applied[1] = gpu; GpuWrites.Add(gpu.Value); }
            if (sys is not null) { _applied[2] = sys; SysWrites.Add(sys.Value); }
        }

        public (double? Cpu, double? Gpu) Temps(TimeSpan maxAge) => (Cpu, Gpu);
        public double? SysTemp(TimeSpan maxAge) => Sys;

        /// <summary>交回固件（0x0206=0 + 三路 UFA=0xFF）被调用了几次。</summary>
        public int Releases { get; private set; }

        public void ReleaseToEc()
        {
            if (ThrowOnWrite is not null) throw ThrowOnWrite;
            Releases++;
            _applied[0] = _applied[1] = _applied[2] = null;   // 交回后 EC 里不再有"我们钉的值"
        }

        /// <summary>接管心跳清 0x0206 缓存的次数。</summary>
        public int ControlCacheResets { get; private set; }

        public void ResetFanControlCache() => ControlCacheResets++;
    }

    /// <summary>建一个引擎 + 一条固定曲线。时间由 `now` 变量控制。</summary>
    private static (FanCurveEngine Engine, FakeHw Hw, double[] Now) Make(
        double? cpu = 60, double? gpu = 55, Action<JsonObject>? tweak = null,
        Action<double>? sleep = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));

        if (model.Presets["fan"] is not JsonObject fan)
            model.Presets["fan"] = fan = new JsonObject();

        fan["curve"] = new JsonArray(
            new JsonObject { ["t"] = 50, ["d"] = 40 },
            new JsonObject { ["t"] = 60, ["d"] = 55 },
            new JsonObject { ["t"] = 70, ["d"] = 75 },
            new JsonObject { ["t"] = 82, ["d"] = 95 },
            new JsonObject { ["t"] = 90, ["d"] = 100 });
        fan["min_duty"] = 30;
        fan["max_duty"] = 100;
        fan["hysteresis"] = 2.0;
        fan["min_interval"] = 6.0;
        fan["temp_wall"] = 95;
        fan["source"] = "cpu";
        // 软件曲线总开关（2026-11-18 起默认 false = 风扇交给 EC 固件）。
        // 这些回归用例测的是"曲线在跑时的状态机"，所以统一打开；要测"关着"的
        // 行为用 tweak 显式关掉（见下面的「软件曲线总开关」一节）。
        fan["curve_enabled"] = true;
        tweak?.Invoke(fan);
        var hw = new FakeHw { Cpu = cpu, Gpu = gpu };
        var now = new double[] { 1000.0 };          // 用一个大数，避免 lastWrite=0 的边界巧合
        var engine = new FanCurveEngine(hw, model, () => now[0], sleep ?? (_ => { }));
        return (engine, hw, now);
    }

    [Theory]
    [InlineData(true, "manual", 100, 98, 72)]
    [InlineData(true, null, 45, 60, null)]
    [InlineData(false, "auto", null, null, null)]
    public void 窗口读数与完整状态一致且不下发命令(bool enabled, string? mode, int? cpu, int? gpu, int? sys)
    {
        var (engine, hw, _) = Make(tweak: fan =>
        {
            fan["curve_enabled"] = enabled;
            fan["mode"] = mode;
            fan["min_duty"] = 5;
            fan["temp_wall"] = 150;
            fan["min_interval"] = 2.5;
            fan["hysteresis"] = 1.5;
        });
        hw.SetManual(cpu, gpu, sys);
        if (!enabled) engine.ApplyHwMax(true);
        var readings = engine.Readings();
        var full = engine.State();
        Assert.Equal(full["running"]!.GetValue<bool>(), readings.Running);
        Assert.Equal(full["enabled"]!.GetValue<bool>(), readings.Enabled);
        Assert.Equal(full["mode"]!.GetValue<string>(), readings.Mode);
        Assert.Equal(full["ec_hurricane"]!.GetValue<bool>(), readings.EcHurricane);
        Assert.Equal(full["applied_duty_cpu"]?.GetValue<int>(), readings.AppliedDutyCpu);
        Assert.Equal(full["applied_duty_gpu"]?.GetValue<int>(), readings.AppliedDutyGpu);
        Assert.Equal(full["applied_duty_sys"]?.GetValue<int>(), readings.AppliedDutySys);
        Assert.Equal(full["protecting"]!.GetValue<bool>(), readings.Protecting);
        Assert.Equal(full["min_duty"]!.GetValue<int>(), readings.MinDuty);
        Assert.Equal(full["hysteresis"]!.GetValue<double>(), readings.Hysteresis);
        Assert.Equal(full["temp_wall"]!.GetValue<double>(), readings.TempWall);
        Assert.Equal(full["min_interval"]!.GetValue<double>(), readings.MinInterval);
        hw.SetManual(74, 83, null);
        Assert.Equal(74, engine.Readings().AppliedDutyCpu);
        Assert.Equal(cpu, readings.AppliedDutyCpu);
        Assert.Empty(hw.Calls);
        Assert.Equal(0, hw.Releases);
    }

    // ================================================================ 基本写入

    [Fact]
    public void 首轮按曲线写入目标转速()
    {
        var (e, hw, _) = Make(cpu: 60);
        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);              // 曲线在 60°C 上正好是 55
        Assert.Equal(55, e.LastDuty);
        Assert.Equal(60, e.LastTemp);
    }

    [Fact]
    public void 温度在曲线两端之外时取端点值()
    {
        var (low, hwLow, _) = Make(cpu: 45);        // 低于首点 50 → 40
        low.Step();
        Assert.Equal([40], hwLow.Writes);

        var (high, hwHigh, _) = Make(cpu: 99);      // 高于末点 90 → 100
        high.Step();
        Assert.Equal([100], hwHigh.Writes);
    }

    // ================================================================ 坏读数

    [Theory]
    [InlineData(0)]      // EC 回全 0 buffer 的经典形态
    [InlineData(0.5)]    // 开区间下界之外
    [InlineData(115)]    // 上界之外
    public void 温度不合理时一个字节都不写(double bad)
    {
        var (e, hw, _) = Make(cpu: bad, gpu: null);
        Assert.True(e.Step());
        Assert.Empty(hw.Writes);
        // 坏读数也**不进 LastTemp** —— 否则 Stop 会拿它算交回转速
        Assert.Null(e.LastTemp);
    }

    [Fact]
    public void 读不到温度时不写()
    {
        var (e, hw, _) = Make(cpu: null, gpu: null);
        Assert.True(e.Step());
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 连续18秒无有效温度后交回固件_温度恢复后重新接管()
    {
        var (e, hw, now) = Make(cpu: 60, gpu: 55);
        Assert.True(e.Step());
        var writes = hw.Writes.Count;
        var gpuWrites = hw.GpuWrites.Count;
        Assert.True(writes > 0);
        Assert.Equal(0, hw.Releases);
        Assert.False(e.TempFailSafe);

        hw.Cpu = null;
        hw.Gpu = null;
        now[0] += 10;
        Assert.True(e.Step());                       // 计时起点
        Assert.Equal(0, hw.Releases);
        Assert.False(e.TempFailSafe);

        now[0] += 17.9;
        Assert.True(e.Step());                       // 17.9 秒 < 18 秒
        Assert.Equal(0, hw.Releases);

        now[0] += 0.1;
        Assert.True(e.Step());                       // 满 18 秒：交回固件并停写
        Assert.Equal(1, hw.Releases);
        Assert.True(e.TempFailSafe);
        Assert.Null(hw.DutyApplied);
        Assert.Null(e.LastDuty);
        Assert.Equal(writes, hw.Writes.Count);       // 交回本身不写目标值
        Assert.Equal(gpuWrites, hw.GpuWrites.Count);

        now[0] += 60;
        Assert.True(e.Step());                       // 继续无温度：不重复交回、不写
        Assert.Equal(1, hw.Releases);
        Assert.Equal(writes, hw.Writes.Count);

        hw.Cpu = 60;
        hw.Gpu = 55;
        now[0] += 1;
        Assert.True(e.Step());                       // 温度恢复：重新接管并写回目标
        Assert.False(e.TempFailSafe);
        Assert.Equal(writes + 1, hw.Writes.Count);
        Assert.Equal(gpuWrites + 1, hw.GpuWrites.Count);
        Assert.Equal(1, hw.Releases);
        Assert.Equal(55, e.LastDuty);
    }

    [Fact]
    public void 无温度计时在温度恢复后清零再重新计时()
    {
        var (e, hw, now) = Make(cpu: 60, gpu: 55);
        Assert.True(e.Step());

        hw.Cpu = null;
        hw.Gpu = null;
        Assert.True(e.Step());                       // t=1000，开始计时
        now[0] += 10;
        Assert.True(e.Step());                       // 10 秒
        Assert.Equal(0, hw.Releases);

        hw.Cpu = 60;
        hw.Gpu = 55;
        now[0] += 1;
        Assert.True(e.Step());                       // 温度恢复（目标未变），计时清零
        Assert.Equal(0, hw.Releases);

        hw.Cpu = null;
        hw.Gpu = null;
        now[0] += 1;
        Assert.True(e.Step());                       // 重新开始计时（t=1012）
        now[0] += 17;
        Assert.True(e.Step());                       // 17 秒，不应交回
        Assert.Equal(0, hw.Releases);

        now[0] += 1;
        Assert.True(e.Step());                       // 满 18 秒
        Assert.Equal(1, hw.Releases);
        Assert.True(e.TempFailSafe);
    }

    [Fact]
    public void 没写过目标时无温度只进入安全态_不发交回命令()
    {
        var (e, hw, now) = Make(cpu: null, gpu: null);
        Assert.True(e.Step());
        now[0] += 18;
        Assert.True(e.Step());

        Assert.Equal(0, hw.Releases);                // 没钉过目标，无需交回
        Assert.True(e.TempFailSafe);
        Assert.Empty(hw.Calls);

        hw.Cpu = 60;
        hw.Gpu = 55;
        now[0] += 1;
        Assert.True(e.Step());
        Assert.False(e.TempFailSafe);
        Assert.NotEmpty(hw.Writes);                  // 温度恢复后正常写入
    }

    [Fact]
    public void 运行时每10秒接管心跳重写目标并清接管缓存()
    {
        var (e, hw, now) = Make(cpu: 60, gpu: 55);
        e.Running = true;                            // 模拟曲线线程在跑（Step 直调默认 false）
        Assert.True(e.Step());
        Assert.Single(hw.Writes);
        Assert.Equal(0, hw.ControlCacheResets);

        now[0] += 9;
        Assert.True(e.Step());                       // 未到心跳，温度没变 ⇒ 不写
        Assert.Single(hw.Writes);
        Assert.Equal(0, hw.ControlCacheResets);

        now[0] += 1;
        Assert.True(e.Step());                       // 满 10 秒：重写目标并清 0x0206 缓存
        Assert.Equal([55, 55], hw.Writes);
        Assert.Equal(1, hw.ControlCacheResets);
        Assert.Equal(2, hw.Calls.Count);

        now[0] += 10;
        Assert.True(e.Step());                       // 下一个心跳周期
        Assert.Equal(3, hw.Calls.Count);
        Assert.Equal(2, hw.ControlCacheResets);
    }

    [Fact]
    public void 只有一路读坏时那一路保持不写_另一路照常()
    {
        // 回归（2026-10-31）：旧代码把坏读数那一路算成 `LastDuty ?? MinDuty`，
        // 首轮 LastDuty 还是 null ⇒ 直接把这一路钉在 min_duty(30%)。
        // 这正是「读数坏 → 风扇被压到最低」的事故形态，只是伪装成了"另一边正常"。
        var (e, hw, _) = Make(cpu: 0, gpu: 60);     // CPU 回 0（经典坏帧），GPU 正常
        Assert.True(e.Step());

        Assert.Empty(hw.Writes);                    // CPU 风扇一个字节都不写
        Assert.Equal([55], hw.GpuWrites);           // GPU 照常按自己的曲线走
        Assert.Null(e.LastDuty);                    // 没写过 ⇒ 没有"钉住过"的转速
        Assert.Null(e.LastTempCpu);
        Assert.Equal(60, e.LastTempGpu);

        // 反过来：CPU 正常、GPU 坏，CPU 一路照常写
        var (e2, hw2, _) = Make(cpu: 60, gpu: 0);
        Assert.True(e2.Step());
        Assert.Equal([55], hw2.Writes);
        Assert.Empty(hw2.GpuWrites);
    }

    // ================================================================ 空曲线（2026-11-23 审查）

    [Fact]
    public void CPU曲线为空时这一路不写_不把风扇钉在下限()
    {
        // 空曲线在 Interp 里的语义是"返回 min_duty" ⇒ 接管后 50~95 ℃ 一直 30%（约 1500 RPM），
        // 只有撞墙才 100% —— 与 2026-10-13 那次事故同形。SYS 那一路早有 `Count > 0` 守卫，
        // CPU/GPU 两路漏了（`curve_cpu: []` 不会被迁移补上，迁移只补 null）。
        var (e, hw, _) = Make(cpu: 70, tweak: fan => fan["curve_cpu"] = new JsonArray());

        Assert.True(e.Step());
        Assert.Empty(hw.Writes);        // CPU 一路一个字节都不写
        Assert.Null(e.LastDuty);
        Assert.Equal(70, e.LastTemp);   // 温度本身照记，只是没有可写的目标
    }

    [Fact]
    public void 两条曲线都空时拒绝启动并说明原因()
    {
        var (e, hw, _) = Make(cpu: 70, tweak: fan =>
        {
            fan["curve_cpu"] = new JsonArray();
            fan["curve_gpu"] = new JsonArray();
        });

        var r = e.Start();

        Assert.False((bool)r["ok"]!);
        Assert.Contains("曲线是空的", (string)r["error"]!);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 固件没有风扇写命令时拒绝启动并说明原因()
    {
        // 档案命令表里没有 ec.cmd.fan 的机型：起曲线线程只会每拍抛异常、30 轮才自停，
        // 必须直接拒绝，让风扇继续听固件自己的曲线。
        var (e, hw, _) = Make(cpu: 70);
        hw.CanWriteFan = false;

        var r = e.Start();

        Assert.False((bool)r["ok"]!);
        Assert.Contains("不提供风扇转速控制", (string)r["error"]!);
        Assert.Empty(hw.Writes);
        Assert.False(e.Running);
    }

    [Fact]
    public void CPU与GPU各听自己的曲线_不再有source这个概念()
    {
        // 原厂语义（ControlCenterDaemon.MonitorAndControlFan 实证）：
        // CPU 温度 → CPU 曲线 → UFA1；GPU 温度 → GPU 曲线 → UFA2。
        // 这里两条曲线故意不同：CPU 60°C → 55，GPU 85°C → 45（GPU 曲线末点）。
        var (e, hw, _) = Make(cpu: 60, gpu: 85, f =>
        {
            f["source"] = "gpu";                     // 旧字段：必须被无视
            f["curve_cpu"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 60, ["d"] = 55 },
                new JsonObject { ["t"] = 90, ["d"] = 100 });
            f["curve_gpu"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 45 },
                new JsonObject { ["t"] = 90, ["d"] = 45 });
        });

        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);               // CPU 风扇
        Assert.Equal([45], hw.GpuWrites);            // GPU 风扇 —— 与 CPU 完全无关
        Assert.Equal(60, e.LastTempCpu);
        Assert.Equal(85, e.LastTempGpu);
    }

    [Fact]
    public void 单条旧curve迁移后两路都跟着它()
    {
        // 老配置只有 curve：迁移必须同时喂两路，升级不能悄悄改变行为
        var (e, hw, _) = Make(cpu: 60, gpu: 60);
        Assert.Equal(e.CurveCpu.Count, e.CurveGpu.Count);
        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);
        Assert.Equal([55], hw.GpuWrites);
    }

    [Fact]
    public void 只有一边温度变化时只写那一路()
    {
        var (e, hw, now) = Make(cpu: 60, gpu: 60);
        e.Step();
        Assert.Equal([55], hw.Writes);
        Assert.Equal([55], hw.GpuWrites);

        now[0] += 100;
        hw.Cpu = 70;                                 // 目标 75，差 20；GPU 不动
        e.Step();
        Assert.Equal([55, 75], hw.Writes);
        Assert.Equal([55], hw.GpuWrites);            // GPU 一路一个字节都没多写
        Assert.Equal((75, null, null), hw.Calls[^1]); // 没变的那路传 null = 保持 EC 当前值
    }

    // ================================================================ 节流与迟滞

    [Fact]
    public void 差值不到迟滞就不重写()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Step();
        Assert.Single(hw.Writes);

        // 60 → 60.5°C：55 + 20*(0.5/10) = 56，差值 1 < 迟滞 2 → 不写
        now[0] += 100;                              // 时间早就够了
        hw.Cpu = 60.5;
        e.Step();
        Assert.Single(hw.Writes);
    }

    [Fact]
    public void 达到迟滞就重写()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Step();

        now[0] += 100;
        hw.Cpu = 62;                                // 55 → 59，差 4 ≥ 2
        e.Step();
        Assert.Equal([55, 59], hw.Writes);
    }

    [Fact]
    public void 不到最小间隔就不写_哪怕温度变化很大()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Step();
        Assert.Single(hw.Writes);

        now[0] += 5;                                // 间隔 6 秒，只过了 5 秒
        hw.Cpu = 80;                                // 目标 92，差 37
        e.Step();
        Assert.Single(hw.Writes);

        now[0] += 1.5;                              // 累计 6.5 秒
        e.Step();
        Assert.Equal([55, 93], hw.Writes);          // 80°C 平滑插值为 93（线性为 92）
    }

    /// <summary>
    /// 拖动曲线的保存分两种：拖动途中每 500 ms 一次自动保存（不带 `apply_now`，仍受
    /// `min_interval` 节流，免得风扇跟着手指跳），松手那次带 `apply_now`（打断节流，
    /// ≤1 秒就用上）。2026-10-29 之前两条路径都不清节流 ⇒ 改完曲线要等最多 6 秒才见效。
    /// </summary>
    [Fact]
    public void 松手保存带_apply_now_立刻写_拖动途中仍受节流()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Step();
        Assert.Equal([55], hw.Writes);

        now[0] += 1;                                // 只过 1 秒，远不到 min_interval（6 s）
        hw.Cpu = 80;                                // 原曲线上 80°C → 93（平滑插值）

        // ① 拖动途中：把同样一条曲线存回去，不带 apply_now ⇒ 一个字节都不写
        e.Update(curve: SameCurve());
        e.Step();
        Assert.Equal([55], hw.Writes);

        // ② 松手那次：带 apply_now ⇒ 下一轮立刻写
        e.Update(curve: SameCurve(), applyNow: true);
        e.Step();
        Assert.Equal([55, 93], hw.Writes);          // 80°C 平滑插值为 93（线性为 92）
    }

    [Fact]
    public void 不带曲线正文时_apply_now_不清节流()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Step();

        now[0] += 1;
        hw.Cpu = 80;
        e.Update(tempWall: 90, applyNow: true);      // 只改温度墙，没动曲线正文
        e.Step();
        Assert.Equal([55], hw.Writes);               // 仍受节流，不提前写
    }

    /// <summary>与 `Make` 里初始化的那条曲线完全一致（"原样存回"是拖动保存的常态）。</summary>
    private static List<CurvePoint> SameCurve() =>
    [
        new CurvePoint(50, 40), new CurvePoint(60, 55), new CurvePoint(70, 75),
        new CurvePoint(82, 95), new CurvePoint(90, 100),
    ];

    // ================================================================ 温度墙
    [Fact]
    public void 达到温度墙强制最高转速并置保护位()
    {
        var (e, hw, _) = Make(cpu: 96);             // 墙 95
        e.Step();
        Assert.Equal([100], hw.Writes);             // 不是曲线值，是 max_duty
        Assert.True(e.Protecting);
        Assert.Equal(96, e.ProtectTemp);
    }

    [Fact]
    public void 保护用的是cpu与gpu的最高值_两路一起顶到max()
    {
        // CPU 只有 60，但 GPU 摸到 96 —— 保险丝必须管，而且两路都要拉满
        var (e, hw, _) = Make(cpu: 60, gpu: 96);
        e.Step();
        Assert.Equal([100], hw.Writes);
        Assert.Equal([100], hw.GpuWrites);
        Assert.True(e.Protecting);
    }

    [Fact]
    public void 保护退出带迟滞_防止墙边抖动()
    {
        var (e, hw, now) = Make(cpu: 96);
        e.Step();
        Assert.True(e.Protecting);

        // 94°C：墙 95 - 迟滞 2 = 93，94 ≥ 93 ⇒ 仍在保护（否则会 100%↔90% 反复横跳）
        now[0] += 100;
        hw.Cpu = 94;
        e.Step();
        Assert.True(e.Protecting);

        // 92°C < 93 ⇒ 退出保护，回到曲线值
        now[0] += 100;
        hw.Cpu = 92;
        e.Step();
        Assert.False(e.Protecting);
        Assert.Equal(100, e.LastDuty);              // 92°C 曲线插值 ≈ 100
        // 退出保护后按正常曲线算，这里曲线末端就是 100，所以不再重复写
    }

    // ================================================================ 停止与交回

    [Fact]
    public void 停止时交回固件而不是写一个曲线值()
    {
        // 2026-11-18 改：交回 = `0x0206=0` + 三路 UFA=`0xFF`（EcHal.ReleaseToEc）。
        // 旧实现写"当前温度对应的曲线转速"，那一笔同样是钉住 —— EC 拿到 UFA 就不接管，
        // 退出程序后风扇停在那个 % 上直到重启。
        var (e, hw, _) = Make(cpu: 84);
        e.Step();
        Assert.NotNull(e.LastDuty);
        var writesBefore = hw.Writes.Count;

        var r = e.Stop(release: true);
        Assert.True(r["released"]!.GetValue<bool>());
        Assert.Equal(1, hw.Releases);                  // 走了交回，而不是再写一脚 UFA
        Assert.Equal(writesBefore, hw.Writes.Count);   // 一个字节的 UFA 都没多写
        Assert.False(r["stuck"]!.GetValue<bool>());
    }

    [Fact]
    public void 温度未知时停止不写任何值()
    {
        var (e, hw, _) = Make(cpu: null, gpu: null);
        e.Step();                                   // 没读到温度 ⇒ 一个字节没写
        var r = e.Stop(release: true);
        Assert.Empty(hw.Writes);
        Assert.Equal(0, hw.Releases);               // 从没钉过，就不需要交回
        // released = null 表示"没有需要交回的东西"
        Assert.Null(r["released"]);
    }

    [Fact]
    public void 交回失败且之前写过手动值才算stuck()
    {
        var (e, hw, _) = Make(cpu: 84);
        e.Step();                                   // 写成功 → 有手动值
        hw.ThrowOnWrite = new Exception("boom");

        var r = e.Stop(release: true);
        Assert.False(r["released"]!.GetValue<bool>());
        Assert.True(r["stuck"]!.GetValue<bool>());
        Assert.Contains("交回固件失败", r["last_error"]!.GetValue<string>());
    }

    [Fact]
    public void 没写过手动值时连交回都不发()
    {
        // 写一直失败 ⇒ DutyApplied 恒为 null（= 从没钉住过转速）。
        // 这时不该发交回命令：EC 本来就在自己调速，多写两条只是噪音。
        var (e, hw, _) = Make(cpu: 84);
        hw.ThrowOnWrite = new Exception("boom");
        e.Step();
        Assert.Null(e.LastDuty);

        var r = e.Stop(release: true);
        Assert.Null(r["released"]);                      // 没交回
        Assert.Equal(0, hw.Releases);
        Assert.False(r["stuck"]!.GetValue<bool>());
        Assert.Null(r["last_error"]);
    }

    // ================================================================ 自停

    [Fact]
    public void 写入被拒立即自停并记录原因()
    {
        var (e, hw, _) = Make(cpu: 60);
        hw.ThrowOnWrite = new FanWriteDeniedException("0x0205 被拒");

        Assert.False(e.Step());                     // false = 循环该退出
        Assert.False(e.Running);
        Assert.Contains("0x0205", e.LastError);
    }

    [Fact]
    public void 固件拒绝写入时立即停并复位曲线总开关()
    {
        // 固件把 0x0205 写成 WMI 常规故障：不能按"偶发异常"重试 30 轮，
        // 也不能把 curve_enabled 留在 true 让下次启动/自愈再撞一次。
        var (e, hw, _) = Make(cpu: 60);
        hw.ThrowOnWrite = new FanWriteDeniedException("本机固件拒绝风扇写入（0x0205 返回 WMI 常规故障）");
        hw.WriteRejected = true;

        Assert.False(e.Step());
        Assert.False(e.Running);
        Assert.False(e.CurveEnabled);
        Assert.False(e.State()["enabled"]!.GetValue<bool>());
        Assert.Contains("0x0205", e.LastError);
    }

    [Fact]
    public void 写入开关关掉时下一轮立即自停()
    {
        // 不依赖"上一轮还开着"：引擎每轮现读 WritesEnabled，不缓存。
        var (e, hw, _) = Make(cpu: 60);
        hw.WritesEnabled = false;

        Assert.False(e.Step());                     // false = 循环该退出
        Assert.Contains("EC 写入开关已关闭", e.LastError);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 连续异常达到阈值才自停()
    {
        var (e, hw, now) = Make(cpu: 60);
        hw.ThrowOnWrite = new Exception("WMI 挂了");

        // 前 29 轮都只是计数，不能停
        for (var i = 0; i < FanCurveEngine.FailHaltRounds - 1; i++)
        {
            Assert.True(e.Step());
            now[0] += 10;
        }
        Assert.Null(e.LastError);

        Assert.False(e.Step());                     // 第 30 轮
        Assert.Contains("连续", e.LastError);
    }

    [Fact]
    public void FN1交回EC让固件一键强冷_曲线线程停写()
    {
        // 自定义风扇写过的 UFA 优先级高于 EC 曲线，软件写 100% 等于用自定义转速顶掉
        // EC 的一键强冷；只有 0x0206=0 + 三路 UFA=0xFF 真交回，固件强冷曲线才接管。
        var (e, hw, now) = Make(cpu: 60);
        e.Running = true;
        now[0] += 10;
        Assert.True(e.Step());
        Assert.Equal(55, hw.DutyApplied);

        e.ApplyHwMax(true);

        Assert.True(e.YieldHw);
        Assert.Equal(1, hw.Releases);
        Assert.Single(hw.Writes);                // 没自己写满转
        Assert.Null(hw.DutyApplied);             // 三路 UFA 已交回
        Assert.True(e.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.Null(e.State()["duty"]);

        // 强冷期间曲线线程一个字节都不写
        hw.Writes.Clear();
        Assert.True(e.Step());
        Assert.Empty(hw.Writes);
        Assert.Equal(1, hw.Releases);
        e.ApplyHwMax(true);                      // 幂等重放
        Assert.Equal(1, hw.Releases);
    }

    [Fact]
    public void 自定义风扇关着时FN1也标记EC强冷_界面据此显示飓风标签()
    {
        // 关掉自定义风扇、EC 里没有我们写过的值 ⇒ FN+1 是纯固件强冷，
        // 同样要置 ec_hurricane，界面才能挂「飓风 Max」标签。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false);
        e.Running = false;

        e.ApplyHwMax(true);
        Assert.True(e.YieldHw);
        Assert.True(e.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.Equal(0, hw.Releases);
        Assert.Empty(hw.Writes);

        e.ApplyHwMax(false);
        Assert.False(e.YieldHw);
        Assert.False(e.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 临时满转与守护强接管下FN1不标记EC强冷()
    {
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false);
        hw.OemFanMax = true;
        e.ApplyHwMax(true);
        Assert.False(e.State()["ec_hurricane"]!.GetValue<bool>());   // 由 oemMax 表达
        e.ApplyHwMax(false);

        var (e2, hw2, _) = Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false);
        e2.Running = true;                       // 守护强接管：软件自己钉 MaxDuty
        e2.ApplyHwMax(true);
        Assert.False(e2.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.True(e2.Step());
        Assert.Equal([e2.MaxDuty], hw2.Writes);
    }

    [Fact]
    public void 退出FN1后曲线按温度重新接管()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Running = true;
        now[0] += 10;
        Assert.True(e.Step());
        Assert.Equal(55, hw.DutyApplied);

        e.ApplyHwMax(true);
        e.ApplyHwMax(false);

        Assert.False(e.YieldHw);
        Assert.False(e.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.Equal(1, hw.Releases);            // 退出时不再交回
        Assert.Single(hw.Writes);                // 曲线在跑 ⇒ 交给下一轮 Step

        // _lastWrite 归零且 LastDuty 清空 ⇒ 下一轮立刻按温度写回，不等 min_interval
        Assert.True(e.Step());
        Assert.Equal(55, hw.Writes[^1]);
    }

    [Fact]
    public void 退出FN1恢复EC里真正在转的转速_不是曲线自己的缓存()
    {
        var (e, hw, now) = Make(cpu: 70);     // 70°C 落在曲线第三点 → 75
        e.Running = true;
        now[0] += 10;
        Assert.True(e.Step());
        Assert.Equal(75, hw.DutyApplied);

        // 模拟「曲线以为写进去了、EC 其实还停在 55」：写传输失败被吞掉时
        // LastDuty 会先被更新成 75，而 DutyApplied 才是 EC 真正在转的值。
        // 此时退出强冷若恢复成 75，风扇就被钉在一个从未生效过的占空比上，
        // 而且曲线没跑时再也没人把它纠正回来。
        hw.DutyApplied = 55;
        e.Running = false;

        e.ApplyHwMax(true);
        e.ApplyHwMax(false);

        Assert.Equal(55, hw.Writes[^1]);
    }

    [Fact]
    public void 曲线没跑时FN1交回EC_切回auto按曲线兜底降速()
    {
        // 曲线没在跑、EC 里也没写过值：交回后退出强冷必须按温度写回一个非满速值，
        // 不能让 UFA 留在交回态/满速上（60°C 落在曲线 50→40 / 60→55 的第二点）。
        var (e, hw, _) = Make(cpu: 60);
        e.Running = false;
        e.YieldHw = false;
        hw.DutyApplied = null;

        e.ApplyHwMax(true);
        Assert.True(e.YieldHw);
        Assert.Equal(1, hw.Releases);
        Assert.Empty(hw.Writes);

        hw.Writes.Clear();
        e.ApplyHwMax(false);
        Assert.False(e.YieldHw);
        Assert.Equal([55], hw.Writes);
    }

    [Fact]
    public void 曲线没跑时EC留有旧转速_切回auto优先恢复那个值()
    {
        // DutyApplied 有值时优先恢复 EC 真正在转的值，不用曲线兜底
        var (e, hw, _) = Make(cpu: 60);
        e.Running = false;
        hw.DutyApplied = 90;

        e.ApplyHwMax(true);
        Assert.Equal(1, hw.Releases);
        Assert.Empty(hw.Writes);

        e.ApplyHwMax(false);
        Assert.Equal([90], hw.Writes);   // 不是曲线的 55 —— EC 真值优先
    }

    [Fact]
    public void 交回EC失败时回滚让位状态_曲线继续按原逻辑跑()
    {
        var (e, hw, now) = Make(cpu: 60);
        e.Running = true;
        hw.ThrowOnWrite = new InvalidOperationException("WMI 写入失败");

        e.ApplyHwMax(true);

        Assert.False(e.YieldHw);
        Assert.False(e.State()["ec_hurricane"]!.GetValue<bool>());
        Assert.Equal(0, hw.Releases);

        hw.ThrowOnWrite = null;
        now[0] += 10;
        Assert.True(e.Step());
        Assert.Equal(55, hw.Writes[^1]);
    }

    [Fact]
    public void 守护强接管下FN1仍写满转()
    {
        // Start(force:true) 时固件调速已被证明失效：YieldHw 可能被采样线程重放回真，
        // 但没交回 EC（_ecHurricane=false），这时仍由软件自己钉 MaxDuty。
        var (e, hw, _) = Make(cpu: 60);
        e.YieldHw = true;

        Assert.True(e.Step());
        Assert.Equal([e.MaxDuty], hw.Writes);
        Assert.Equal(0, hw.Releases);
        Assert.Null(e.LastTemp);

        Assert.True(e.Step());
        Assert.Single(hw.Writes);
    }

    [Fact]
    public void 临时满转时FN1进出都不碰EC_否则按钮会丢掉恢复自动()
    {
        // 未开自定义风扇时点了「最大转速」：EC 里钉着 100，但那笔**不归引擎**（EcHal.OemFanMax）。
        // 引擎若在这里交回，EcHal.ReleaseToEc 会把临时满转标志清掉 ⇒
        // 按钮从「恢复自动」退回「最大转速」，风扇还在 100%，一键交回的入口就没了。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false);
        e.Running = false;
        e.YieldHw = false;
        hw.DutyApplied = 100;
        hw.OemFanMax = true;

        e.ApplyHwMax(true);
        e.ApplyHwMax(false);

        Assert.Empty(hw.Writes);     // 一个字节都不写：满转已经是这个状态的效果
        Assert.Equal(0, hw.Releases); // 也不交回：交回等于把用户的临时满转撤了
        Assert.False(e.YieldHw);
    }

    [Fact]
    public void 采样线程的null镜像不翻YieldHw也不写EC()
    {
        // 采样线程每帧调 ApplyHwMax(FanHwMax)。没收到过 FN+1 事件时是 null：
        // 绝不能当成 false 把 YieldHw 清掉，否则强冷期间被清 ⇒ 曲线提前写回低转速。
        var (e, hw, _) = Make(cpu: 60);
        e.Running = true;

        e.ApplyHwMax(true);               // 事件：进强冷，交回 EC
        Assert.True(e.YieldHw);
        Assert.Equal(1, hw.Releases);

        hw.Writes.Clear();
        e.ApplyHwMax(null);               // 采样线程读到「未知」
        Assert.True(e.YieldHw);           // 标志不能被清
        Assert.Equal(1, hw.Releases);     // 一个字节都不写
        e.ApplyHwMax(null);
        Assert.True(e.YieldHw);
        Assert.Equal(1, hw.Releases);
    }

    [Fact]
    public void 重复同一个状态幂等_不重复交回EC()
    {
        // 采样线程每帧重放同一个 true/false，只在第一次翻转时交回
        var (e, hw, _) = Make(cpu: 60);
        e.Running = false;
        hw.DutyApplied = 70;

        e.ApplyHwMax(true);               // false → true：交回一次
        Assert.Equal(1, hw.Releases);
        e.ApplyHwMax(true);               // 重放：不写
        e.ApplyHwMax(true);
        Assert.Equal(1, hw.Releases);

        e.ApplyHwMax(false);              // true → false：写回 70
        Assert.Equal([70], hw.Writes);
        e.ApplyHwMax(false);              // 重放：不写
        Assert.Equal([70], hw.Writes);
    }

    // ================================================================ 启动前置条件

    [Fact]
    public void 非管理员拒绝启动()
    {
        var (e, hw, _) = Make(cpu: 60);
        hw.AdminOk = false;
        var r = e.Start();
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("管理员", r["error"]!.GetValue<string>());
        Assert.False(e.Running);
    }

    [Fact]
    public void EC控制关闭时拒绝启动()
    {
        var (e, hw, _) = Make(cpu: 60);
        hw.WritesAllowed = false;
        var r = e.Start();
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("EC 控制已关闭", r["error"]!.GetValue<string>());
    }

    [Fact]
    public void 手动模式不写EC但保持当前转速()
    {
        var (e, hw, _) = Make(cpu: 60);
        e.Step();
        var before = hw.Writes.Count;

        var r = e.SetMode("manual");
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal("manual", r["mode"]!.GetValue<string>());
        Assert.Equal(before, hw.Writes.Count);      // release=false ⇒ 不写
    }

    [Fact]
    public void 未知模式被拒绝()
    {
        var (e, _, _) = Make();
        var r = e.SetMode("turbo");
        Assert.False(r["ok"]!.GetValue<bool>());
    }

    // ================================================================ 软件曲线总开关（2026-11-18）

    [Fact]
    public void 没有总开关键时默认关闭_启动被拒且一个字节都不写()
    {
        // 出厂默认 = 风扇由 EC 固件按温度调速。缺 `curve_enabled` 就等于关 ——
        // 「默认交给固件」只能靠"从开机起就没写过 UFA"实现，所以这里必须一个字都不写。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan.Remove("curve_enabled"));
        Assert.False(e.CurveEnabled);
        Assert.False(e.State()["enabled"]!.GetValue<bool>());

        var r = e.Start();
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("自定义风扇", r["error"]!.GetValue<string>());
        Assert.False(e.Running);
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 曲线关着时自动与手动都被拒绝()
    {
        // 用户明确要求：手动风扇控制必须先开软件曲线。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false);

        foreach (var mode in new[] { "manual", "auto" })
        {
            var r = e.SetMode(mode);
            Assert.False(r["ok"]!.GetValue<bool>());
            Assert.True(r["need_curve"]!.GetValue<bool>());
            Assert.Contains("自定义风扇", r["error"]!.GetValue<string>());
        }
        Assert.Empty(hw.Writes);
    }

    [Fact]
    public void 打开总开关后落盘并接管()
    {
        var (e, _, _) =
            Make(cpu: 60, tweak: fan => fan["curve_enabled"] = false, sleep: _ => Thread.Sleep(1));

        var r = e.SetEnabled(true);
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.True(e.CurveEnabled);          // 落盘了（自愈线程认这个键）
        Assert.Equal("auto", e.FanMode);      // 不会停在手动上
        Assert.True(e.Running);

        e.Stop(release: false);               // 收尾，别把循环线程留到测试结束之后
    }

    [Fact]
    public void 强制接管时enabled镜像不跟着写死成true()
    {
        // 卡死自救的 force 接管跳过总开关闸门，但 curve_enabled 仍是 false（用户没开
        // 「自定义风扇」）。enabled 只是镜像，写死 true 会让旧脚本误判曲线已开（2026-11-19 修）。
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));
        model.Presets["fan"] = new JsonObject
        {
            ["curve"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 90, ["d"] = 100 }),
            ["curve_enabled"] = false,
            ["enabled"] = false,
            ["min_duty"] = 30,
            ["max_duty"] = 100,
            ["hysteresis"] = 2.0,
            ["min_interval"] = 6.0,
            ["temp_wall"] = 95,
            ["source"] = "cpu",
        };
        var hw = new FakeHw { Cpu = 60, Gpu = 55 };
        var e = new FanCurveEngine(hw, model, () => 1000.0, _ => { });

        var r = e.Start(force: true);
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.False(e.CurveEnabled);
        // 关键断言：落盘的镜像字段必须跟真源一致，不能被 force 写成 true。
        Assert.False(model.Presets["fan"]!["enabled"]!.GetValue<bool>());

        e.Stop(release: false);                       // 收尾，不留后台线程
    }

    [Fact]
    public void 关掉总开关真的把风扇交回固件()
    {
        // 用户 2026-11-18：「关掉就切回 EC 控制」。旧实现只停表不写 EC，
        // 结果风扇一直按最后那个 UFA 转 —— 现在关掉 = `0x0206=0` + 三路 UFA=`0xFF`。
        var (e, hw, _) = Make(cpu: 60);
        Assert.True(e.Step());                        // 先跑一轮，让 EC 里确实有我们的值
        Assert.Equal([55], hw.Writes);

        var r = e.SetEnabled(false);

        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.False(e.CurveEnabled);
        Assert.False(e.Running);
        Assert.True(r["released"]!.GetValue<bool>()); // 真交了
        Assert.Equal(1, hw.Releases);
        Assert.Equal([55], hw.Writes);                // 交回不走 0x0205 的百分比写
        Assert.Null(r["keep_duty"]);                  // EC 里不再有我们钉的值
        Assert.Contains("已交回 EC 固件", r["note"]!.GetValue<string>());
    }

    /// <summary>
    /// 假硬件：`SetFans` 会**卡住**直到测试放行，用来复现"关闭时那一笔写入还在路上"。
    /// GmWmi 严格串行 + 节流，一次往返可达秒级 —— 那正是真实竞态的窗口。
    /// </summary>
    private sealed class BlockingHw : IFanHardware
    {
        public readonly ManualResetEventSlim WriteStarted = new(false);
        public readonly ManualResetEventSlim AllowWrite = new(false);

        private readonly object _orderLock = new();
        private readonly List<string> _order = [];

        /// <summary>真落到 EC 的调用顺序（"write" / "release"）。</summary>
        public string[] Order
        {
            get { lock (_orderLock) return _order.ToArray(); }
        }

        public bool WritesEnabled => true;
        public bool WritesAllowed => true;
        public bool AdminOk => true;
        public string? AdminHint => null;
        public int? DutyApplied { get; private set; }

        public void SetFans(int? cpu, int? gpu, int? sys = null)
        {
            WriteStarted.Set();
            AllowWrite.Wait(TimeSpan.FromSeconds(20));     // 模拟卡在 WMI 往返里
            DutyApplied = cpu ?? gpu ?? DutyApplied;
            lock (_orderLock) _order.Add("write");
        }

        public void ReleaseToEc()
        {
            DutyApplied = null;
            lock (_orderLock) _order.Add("release");
        }

        public (double? Cpu, double? Gpu) Temps(TimeSpan maxAge) => (60, 55);
    }

    [Fact]
    public async Task 关闭自定义风扇时交回排在还没写完的那一笔之后()
    {
        // 关掉开关 = Stop(release:false) + ReleaseToEc，而 Stop 里的 Join(1500) 超时
        // **不代表**曲线线程已经停手：它可能正卡在首次 SetFans 里（GmWmi 严格串行，
        // 一次往返可达秒级）。不进门就交回，顺序会变成"交回先落地、那条已在排队的
        // 写入随后又把 UFA 写回去" ⇒ 界面报「已交回固件」，风扇却仍钉在曲线值上，
        // 直到重启（2026-12-10 修）。
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));
        model.Presets["fan"] = new JsonObject
        {
            ["curve"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 70, ["d"] = 75 }),
            ["min_duty"] = 30,
            ["max_duty"] = 100,
            ["hysteresis"] = 2.0,
            ["min_interval"] = 6.0,
            ["temp_wall"] = 95,
            ["curve_enabled"] = true,
        };

        var hw = new BlockingHw();
        using var engine = new FanCurveEngine(hw, model, () => 1000, _ => { });

        Assert.True(engine.Start()["ok"]!.GetValue<bool>());
        Assert.True(hw.WriteStarted.Wait(TimeSpan.FromSeconds(5)));   // 线程卡在第一笔写入里

        var closer = Task.Run(() => engine.SetEnabled(false));

        // 等过 Stop 的 Join(1500)：此刻交回**必须**还堵在闸门外等这笔写完。
        await Task.Delay(2200);
        Assert.DoesNotContain("release", hw.Order);

        hw.AllowWrite.Set();                                         // 放行那笔写入
        await closer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["write", "release"], hw.Order);                // 交回永远是最后一笔
        Assert.Null(hw.DutyApplied);                                 // EC 里不再有我们钉的值
    }

    [Fact]
    public async Task FN1交回与关闭交回撞在同一把闸上_交回仍是最后一笔()
    {
        // FN+1 那一笔交回由热键/采样线程发，`Stop(release:true)` 的交回由 HTTP / 退出线程发。
        // 两条都排在 `_hwGate` 外时谁先进去不确定，但 `Stop` 在交回前先 `_gen++`：
        // 后进的那一条看到代际变了就作废自己的交回 ⇒ 无论顺序，EC 上落的是一次干净的释放。
        // 不过闸也不判代际时，界面报「风扇已交给固件」而风扇还可能被那笔迟到的曲线写入
        // 重新钉住，引擎已停、再没人纠正（2026-12-10 修）。
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-hwm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));
        model.Presets["fan"] = new JsonObject
        {
            ["curve"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 70, ["d"] = 75 }),
            ["min_duty"] = 30,
            ["max_duty"] = 100,
            ["hysteresis"] = 2.0,
            ["min_interval"] = 6.0,
            ["temp_wall"] = 95,
            ["curve_enabled"] = true,
        };

        var hw = new BlockingHw();
        using var engine = new FanCurveEngine(hw, model, () => 1000, _ => { });

        Assert.True(engine.Start()["ok"]!.GetValue<bool>());
        Assert.True(hw.WriteStarted.Wait(TimeSpan.FromSeconds(5)));   // 曲线第一笔卡在闸内

        var hwm = Task.Run(() => engine.ApplyHwMax(true));           // 飓风那一笔排在闸外
        await Task.Delay(200);
        var stop = Task.Run(() => engine.Stop(release: true));       // 交回同样排在闸外

        // 等过 Stop 的 Join(1500)：那笔没写完的写入仍在闸内，交回必须还堵着。
        await Task.Delay(2200);
        Assert.DoesNotContain("release", hw.Order);

        hw.AllowWrite.Set();                                          // 放行卡住的那一笔
        await Task.WhenAll(hwm, stop).WaitAsync(TimeSpan.FromSeconds(10));

        // 迟到的 FN+1 交回被代际作废 ⇒ 闸外只多了一次交回，没有第二次"write"。
        Assert.Equal(["write", "release"], hw.Order);
        Assert.Null(hw.DutyApplied);                                  // EC 里不再有我们钉的值
    }

    [Fact]
    public async Task 守护强接管写满转与停止交回撞闸时_交回仍是最后一笔()
    {
        // 守护强接管（Start(force:true)）下 YieldHw=true 但没交回 EC，Step 会自己写
        // MaxDuty。旧实现这一笔在 _hwGate 外：Stop 已在闸内交回（或跳过交回）时，
        // 这条卡在 WMI 往返里的写入随后落地，把 UFA 重新钉在 100%，而引擎已停、
        // 再没人纠正（2026-12-24 修，与上面的曲线写入竞态同形态）。
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-guard-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));
        model.Presets["fan"] = new JsonObject
        {
            ["curve"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 70, ["d"] = 75 }),
            ["min_duty"] = 30,
            ["max_duty"] = 100,
            ["hysteresis"] = 2.0,
            ["min_interval"] = 6.0,
            ["temp_wall"] = 95,
            ["curve_enabled"] = false,
        };

        var hw = new BlockingHw();
        using var engine = new FanCurveEngine(hw, model, () => 1000, _ => { });
        engine.YieldHw = true;

        var step = Task.Run(() => engine.Step());
        Assert.True(hw.WriteStarted.Wait(TimeSpan.FromSeconds(5)));

        var stopper = Task.Run(() => engine.Stop(release: true));
        await Task.Delay(2200);                       // 过掉 Stop 的 Join(1500)
        Assert.DoesNotContain("release", hw.Order);   // 交回必须排在闸外等写入落地

        hw.AllowWrite.Set();
        await Task.WhenAll(step, stopper).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["write", "release"], hw.Order);
        Assert.Null(hw.DutyApplied);                  // EC 里不再有我们钉的值
    }

    [Fact]
    public void 手动模式下退出飓风不拿曲线值顶掉用户转速()
    {
        // 用户报「手动风扇控制会乱跳」的成因之一：FN+1 进出一次后，退出飓风按
        // 曲线值写回（60°C 的曲线是 55%），用户钉的 60% 就没了。
        // 手动模式只认进 max 前 EC 里那个值。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["mode"] = "manual");
        hw.DutyApplied = 60;                          // 用户钉的转速

        e.ApplyHwMax(true);
        Assert.Equal(1, hw.Releases);
        Assert.Empty(hw.Writes);

        e.ApplyHwMax(false);
        Assert.Equal([60], hw.Writes);                // 回到 60，不是 55
    }

    [Fact]
    public void 手动模式下不知道用户钉了多少就一个字节都不写()
    {
        // 进程刚起来时 EcHal 的 _duty 是空的：此时退出强冷宁可保持 EC 原值，
        // 也不能按曲线猜一个数写下去（那就是"手动自己变了"）。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["mode"] = "manual");
        hw.DutyApplied = null;

        e.ApplyHwMax(true);
        Assert.Equal(1, hw.Releases);
        Assert.Empty(hw.Writes);

        e.ApplyHwMax(false);
        Assert.Empty(hw.Writes);                      // 不写
    }

    [Fact]
    public void 退出飓风后手动设的各路转速原样还回去()
    {
        // 手动模式是三路各钉各的（`POST /api/ec/fan` 直接写 EC，不经过引擎）。
        // 旧实现只记一个 `DutyApplied`（= 三路里第一个非空）再 `SetFans(prev, prev)`：
        // 用户钉的 60% / 40% 进出一次 FN+1 就变成 60% / 60%，SYS 还被 max(CPU,GPU) 顶掉
        // （2026-12-10 修）。
        var (e, hw, _) = Make(cpu: 60, tweak: fan => fan["mode"] = "manual");
        hw.SetManual(60, 40, 35);

        e.ApplyHwMax(true);                            // FN+1 进强冷：交回 EC
        Assert.Equal(1, hw.Releases);
        Assert.Null(hw.DutyApplied);

        e.ApplyHwMax(false);                           // 退出飓风
        var call = hw.Calls[^1];
        Assert.Equal(60, call.Cpu);
        Assert.Equal(40, call.Gpu);                    // 以前被写成 60
        Assert.Equal(35, call.Sys);                    // 以前被顶成 max(CPU, GPU)
        Assert.Equal(35, e.LastDutySys);
    }

    // ================================================================ 2026-11-12 审查修复

    [Fact]
    public void 温度乱码不应触发温度保护()
    {
        // EC 的 cpu_temp 是 4 字节 U32，坏帧常见 `0xFFFFFFFF`。旧实现把**原始**读数
        // 喂给 ProtectTempOf ⇒ ptemp 恒 ≥ 墙 ⇒ 两路永久顶到 max_duty，而且永远退不出来
        // （释放条件要求 ptemp 落回墙以下），界面横幅显示"测得 4294967295 °C"。
        var (e, hw, _) = Make(cpu: 4_294_967_295, gpu: 60);
        Assert.True(e.Step());

        Assert.False(e.Protecting);
        Assert.Null(e.ProtectTemp);
        Assert.Empty(hw.Writes);                    // CPU 那路读数坏 ⇒ 不写
        Assert.Equal([55], hw.GpuWrites);           // GPU 那路照常按自己的曲线走
    }

    [Fact]
    public void 时钟被回拨后仍然继续调速()
    {
        // NTP 校时 / 用户改时间会把 `_now() - _lastWrite` 变成负数。旧写法
        // `>= MinInterval` 于是恒为 false ⇒ 曲线显示"运行中"但一整段时间不再写 EC。
        var (e, hw, now) = Make(cpu: 60);
        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);

        now[0] -= 3600;                             // 时钟往回调一小时
        hw.Cpu = 70;                                // 目标变成 75
        Assert.True(e.Step());
        Assert.Equal([55, 75], hw.Writes);          // 该写就得写，不能等回拨区间过去
    }

    [Fact]
    public void 进入温度保护那一拍不等最小写入间隔()
    {
        // 保护是跳变，不是缓调：60 → 99 °C 在 1 秒内发生时，EC 必须立刻拉到 max，
        // 而不是等满 min_interval（默认 6 秒）—— 那 6 秒正是最热的时候。
        var (e, hw, now) = Make(cpu: 60, gpu: null);
        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);

        now[0] += 1;                                // 远小于 min_interval(6s)
        hw.Cpu = 99;
        Assert.True(e.Step());

        Assert.True(e.Protecting);
        Assert.Equal([55, 100], hw.Writes);         // 立刻拉满
        Assert.Equal([100], hw.GpuWrites);
    }

    [Theory]
    [InlineData(20.0, 0.0, 10.0, 2.0)]              // 迟滞超上限 + 间隔低于下限
    [InlineData(0.0, 0.1, 0.5, 2.0)]                // 迟滞低于下限（0.5 °C 不能被抹成 0）
    public void 迟滞与写入间隔按边界表钳制(double hy, double gap,
                                          double wantHy, double wantGap)
    {
        // limits.json 里 `hysteresis` 0.5~10、`min_interval` 2~60。以前这两个键**裸读配置**：
        // hysteresis=20 ⇒ 首轮之后再不改速、温度墙也退不出来；
        // min_interval=0 ⇒ 每轮刷一次 EC，和采样线程抢队列。
        var (e, _, _) = Make(tweak: f =>
        {
            f["hysteresis"] = hy;
            f["min_interval"] = gap;
        });

        Assert.Equal(wantHy, e.Hysteresis, 3);
        Assert.Equal(wantGap, e.MinInterval, 3);
    }

    [Fact]
    public void 手动模式下停止也走交回固件而不是按旧温度补写()
    {
        // 用户把转速钉到 90%（presets.fan.mode=manual），曲线的 LastTemp 还停在上次
        // 自动时的 84 °C。旧实现会写 curve(84)=95 —— 直接把用户钉的值盖掉。
        // 2026-11-18 起：手动模式也**交回固件**（0x0206=0 + UFA=0xFF），
        // 因为我们既然要走了，风扇就该由 EC 按温度自己调，而不是留一个钉死的值。
        var (e, hw, _) = Make(cpu: 84, tweak: f => f["mode"] = "manual");
        e.Step();                                   // 先让 LastTemp 有值
        hw.DutyApplied = 90;                        // 用户钉的转速
        var writesBefore = hw.Writes.Count;

        var r = e.Stop(release: true);
        Assert.True(r["released"]!.GetValue<bool>());
        Assert.Equal(1, hw.Releases);
        Assert.Equal(writesBefore, hw.Writes.Count);  // 没有按旧温度补写 95
    }

    [Fact]
    public void 温度过期后停止仍然交回固件()
    {
        // EC 读停摆 / 曲线早就停了：LastTemp 是 10 分钟前的，不能拿它算"交回值"。
        // 但**交回固件不需要温度** —— 写的是 0x0206=0 + 0xFF，与温度无关。
        // 所以这条路径现在照样交回（旧实现因为怕用陈旧温度，干脆一个字节都不写）。
        var (e, hw, now) = Make(cpu: 84);
        e.Step();
        var writesBefore = hw.Writes.Count;

        now[0] += 600;                              // 十分钟后
        var r = e.Stop(release: true);
        Assert.True(r["released"]!.GetValue<bool>());
        Assert.Equal(1, hw.Releases);
        Assert.Equal(writesBefore, hw.Writes.Count);
    }

    [Fact]
    public void 过期代际的循环不再写EC()
    {
        // Stop 只在 while 条件上判代际，已经进入 Step 的旧线程会把这一轮跑完 ——
        // 于是切手动之后旧一轮仍会写一次 EC，把 LastDuty / Protecting 重新置上。
        // 现在 Step 开头与每次 SetFans 之前都验身份，过期代际直接返回 false。
        var (e, hw, _) = Make(cpu: 84);
        Assert.False(e.Step(gen: 999));             // 999 不是当前代际
        Assert.Empty(hw.Writes);

        // 不带代际（单测 / 手动调）照旧能跑，不能被这条守卫误伤
        Assert.True(e.Step());
        Assert.Equal([97], hw.Writes);              // 84 °C 平滑插值为 97（线性为 96）
    }

    [Fact]
    public void 关掉EC再打开后能重新接管风扇()
    {
        // 设置页关「EC 控制」走的是 Stop(release:false)，而它会把 LastError 清成 null。
        // 重新打开时必须还能 Start —— 否则 running:false / last_error:null / mode:auto，
        // 没有任何路径把曲线接回来（散热页停在"启动中…"，风扇定住）。
        var (e, _, _) = Make(cpu: 60, sleep: _ => Thread.Sleep(1));

        Assert.True(e.Start()["ok"]!.GetValue<bool>());
        Assert.True(e.Running);

        e.Stop(release: false);                     // = 关掉 EC 总闸
        Assert.False(e.Running);
        Assert.Null(e.LastError);                   // 停止本身不是故障

        Assert.True(e.Start()["ok"]!.GetValue<bool>());   // = 重新打开后立刻接回来
        Assert.True(e.Running);

        e.Stop(release: false);                     // 收尾，别把循环线程留到测试结束之后
    }
    // ================================================================ 第三路（SYS）独立曲线

    private static JsonArray SysCurve()
    {
        var arr = new JsonArray();
        foreach (var (t, d) in new (double, int)[] { (50, 45), (70, 75), (90, 100) })
            arr.Add(new JsonObject { ["t"] = t, ["d"] = d });
        return arr;
    }

    [Fact]
    public void 第三路按自己的曲线和自己的温度独立调速()
    {
        var (e, hw, _) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Sys = 70;                                 // 与 CPU(60)/GPU(55) 都不同 ⇒ 判成真传感器

        Assert.True(e.Step());

        Assert.Equal([75], hw.SysWrites);            // SYS 曲线@70°C = 75
        Assert.Equal(70, e.LastTempSys);
        Assert.Equal(75, e.LastDutySys);
        var call = Assert.Single(hw.Calls);
        Assert.Equal(75, call.Sys);                  // 三路同帧下发，各算各的
        Assert.False(e.SysTempEcho);                 // 与另两路都不等 ⇒ 当真传感器
        Assert.True(e.State()["sys_temp_trusted"]!.GetValue<bool>());
    }

    [Fact]
    public void 真传感器时CPU升速不改SYS的目标()
    {
        // 两条老坑合起来：① `EcHal.SetFans(sys: null)` 不是"别动第三路" —— 三风扇机型会
        // 把它改成 max(CPU, GPU)，所以 SYS 必须**始终带上自己的目标值**；② a2 是真传感器时
        // 就按它自己的温度算，CPU 热到 82 也不该把 SYS 的 75% 顶成 95%。
        var (e, hw, now) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Sys = 70;                                 // SYS 曲线@70°C = 75
        Assert.True(e.Step());
        Assert.Equal(75, Assert.Single(hw.Calls).Sys);

        // CPU 60 → 82（曲线 55 → 95，远超迟滞）；SYS 温度不动、且它与 CPU/GPU 都不等 ⇒ 仍是真传感器
        hw.Cpu = 82;
        now[0] += 10;                                // 过掉 min_interval
        Assert.True(e.Step());

        var call = hw.Calls[^1];
        Assert.Equal(95, call.Cpu);
        Assert.Null(call.Gpu);                       // GPU 没变 ⇒ 仍传 null，保持 EC 当前值
        Assert.Equal(75, call.Sys);                  // SYS 仍是它自己的目标，没被 CPU 顶掉
        Assert.Equal(75, e.LastDutySys);
        Assert.Equal(70, e.LastTempSys);
    }

    [Fact]
    public void SYS温度恒等于GPU时判成镜像并按CPU更热的那个算()
    {
        // 现场形态（隐星 G16 采集包）：CPU 60/61℃、GPU 47/48℃，a2 四拍全部等于 GPU 温度。
        // 判别要几拍"CPU 与 GPU 明显不同"的样本才下结论，所以这里连走三拍。
        var (e, hw, now) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Cpu = 82;
        hw.Gpu = 55;
        hw.Sys = 55;                                 // a2 镜像 GPU

        Assert.True(e.Step());                       // 第 1 拍：还没判出来，先按 a2
        now[0] += 10;
        Assert.True(e.Step());                       // 第 2 拍
        now[0] += 10;
        Assert.True(e.Step());                       // 第 3 拍：判成镜像

        Assert.Equal(90, hw.SysWrites[^1]);          // SYS 曲线@82°C = 90（用的是 CPU 的温度）
        Assert.Equal(82, e.LastTempSys);
        Assert.Equal(90, e.LastDutySys);
        Assert.Equal(90, hw.Calls[^1].Sys);

        // 判成镜像 ⇒ 对外说清"这个数不是 SYS 传感器读数"，界面据此不标成 SYS 温度
        Assert.True(e.SysTempEcho);
        Assert.False(e.State()["sys_temp_trusted"]!.GetValue<bool>());
    }

    [Fact]
    public void CPU与GPU温度接近时不判镜像()
    {
        // 两路差不多时 a2 等于谁都说明不了问题（凉机三路都停在 45 上下），不能据此判镜像。
        var (e, hw, now) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Cpu = 58;
        hw.Gpu = 57;                                 // 差 1℃，样本没有判别力
        hw.Sys = 57;

        for (var i = 0; i < 4; i++)
        {
            Assert.True(e.Step());
            now[0] += 10;
        }

        // 没判成镜像 ⇒ 仍按 a2 的 57℃：SYS 曲线@57°C = 55.5 → 银行家舍入 56
        Assert.Equal(57, e.LastTempSys);
        Assert.Equal(56, e.LastDutySys);
    }


    [Fact]
    public void 没有SYS曲线时第三路交给底层兜底()
    {
        var (e, hw, _) = Make();                     // 配置里没有 curve_sys
        hw.Sys = 70;

        Assert.True(e.Step());

        Assert.Empty(hw.SysWrites);
        var call = Assert.Single(hw.Calls);
        Assert.Null(call.Sys);                       // EcHal 决定：三风扇跟最热 / 两风扇写 255
        Assert.Null(e.LastTempSys);
        Assert.Null(e.LastDutySys);
    }
    [Fact]
    public void 显式空数组清掉SYS曲线且不影响CPU和GPU()
    {
        var (e, hw, _) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        Assert.NotEmpty(e.CurveSys);

        var r = e.Update(curveSys: Array.Empty<CurvePoint>());
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Empty(e.CurveSys);

        hw.Sys = 70;
        Assert.True(e.Step());
        Assert.Equal([55], hw.Writes);               // CPU 仍按 60°C = 55%
        Assert.Empty(hw.SysWrites);                  // SYS 已回到底层兜底
    }

    [Fact]
    public void SYS温度读不到时退化用CPU和GPU里更热那一路()
    {
        // 现场形态：三风扇机上 0x0207 的 a2 读不出有效温度（fan3_rpm 却有值）。
        // 以前这一路直接不控制 ⇒ SYS 曲线怎么改都不动，UFA3 被写成 max(CPU,GPU)。
        var (e, hw, _) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Cpu = 82;                                 // 比 GPU(55) 热
        hw.Gpu = 55;
        hw.Sys = null;

        Assert.True(e.Step());

        Assert.Equal([90], hw.SysWrites);            // SYS 曲线@82°C = 90（用的是 CPU 那侧的温度）
        Assert.Equal(82, e.LastTempSys);
        Assert.Equal(90, e.LastDutySys);
        Assert.Equal(90, Assert.Single(hw.Calls).Sys);
    }

    [Fact]
    public void SYS温度读不到时取更热的GPU()
    {
        var (e, hw, _) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.Cpu = 55;
        hw.Gpu = 82;                                 // 这次是 GPU 更热
        hw.Sys = null;

        Assert.True(e.Step());

        Assert.Equal([90], hw.SysWrites);
        Assert.Equal(82, e.LastTempSys);
    }

    [Fact]
    public void 没有第三路的机器不为SYS算目标()
    {
        // 两风扇机上 curve_sys 常常是导入原厂曲线时顺手写进来的（debug_sys_curve 那套）。
        // 让它"控制"等于对外报一个永远写不下去的 duty —— EcHal 里 UFA3 恒 255。
        var (e, hw, _) = Make(tweak: fan => fan["curve_sys"] = SysCurve());
        hw.HasSysChannel = false;
        hw.Sys = null;

        Assert.True(e.Step());

        Assert.Empty(hw.SysWrites);
        Assert.Null(e.LastTempSys);
        Assert.Null(e.LastDutySys);
        Assert.Null(hw.Calls[^1].Sys);
    }

}

/// <summary>
/// `update()` / `set_bind()` 的回归 —— 这段最容易在"重构"时被顺手改坏：
/// 三处顺序（绑定先于曲线、固定档先于曲线、只切固定档要换全局曲线）都有实际事故背景。
/// </summary>
public sealed class FanCurveConfigTests
{
    private static (FanCurveEngine Engine, JsonObject Fan) MakeCfg()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-fancfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));

        if (model.Presets["fan"] is not JsonObject fan)
            model.Presets["fan"] = fan = new JsonObject();

        fan["curve"] = Curve((50, 40), (60, 55), (70, 75), (82, 95), (90, 100));
        fan["min_duty"] = 30;
        fan["max_duty"] = 100;
        fan["hysteresis"] = 2.0;
        fan["min_interval"] = 6.0;
        fan["temp_wall"] = 95;
        fan["bind_mode"] = false;
        // 档位档案现在统一在 `perf.modes[档].fan`（2026-11-17 归位）。
        // 这里给的是"一条曲线管两路"的老语义，所以 cpu/gpu 都写同一份。
        var modeCurves = new Dictionary<string, JsonArray>
        {
            ["office"] = Curve((50, 30), (90, 85)),
            ["game"] = Curve((50, 35), (90, 100)),
            ["beast"] = Curve((50, 41), (90, 99)),
        };
        foreach (var (key, curve) in modeCurves)
        {
            QControl.Core.Model.ModeBundle.SetFanCurve(model.Presets, key, QControl.Core.Model.ModeBundle.FanCpu, curve);
            QControl.Core.Model.ModeBundle.SetFanCurve(model.Presets, key, QControl.Core.Model.ModeBundle.FanGpu, curve);
        }

        var hw = new FakeHw();
        var engine = new FanCurveEngine(hw, model, () => 1000, _ => { });
        return (engine, fan);
    }

    private static JsonArray Curve(params (double T, int D)[] pts)
    {
        var arr = new JsonArray();
        foreach (var (t, d) in pts) arr.Add(new JsonObject { ["t"] = t, ["d"] = d });
        return arr;
    }

    private sealed class FakeHw : IFanHardware
    {
        public bool WritesEnabled => true;
        public bool WritesAllowed => true;
        public bool AdminOk => true;
        public string? AdminHint => null;
        public int? DutyApplied => null;
        public void SetFans(int? cpu, int? gpu, int? sys = null) { }
        public (double? Cpu, double? Gpu) Temps(TimeSpan maxAge) => (60, 55);
    }

    [Fact]
    public void 温度墙会被夹到_hysteresis_边界内()
    {
        var (e, _) = MakeCfg();
        e.Update(tempWall: 200);
        Assert.Equal(100, e.Wall);          // temp_wall 上界 100
        e.Update(tempWall: 10);
        Assert.Equal(60, e.Wall);           // 下界 60
    }

    [Fact]
    public void 曲线会被规范化_温度与转速都夹边界并按温度排序()
    {
        var (e, fan) = MakeCfg();
        e.Update(curve: [new CurvePoint(200, 500), new CurvePoint(10, -50)]);

        var pts = e.Curve;
        Assert.Equal(2, pts.Count);
        Assert.Equal(20, pts[0].T);         // 点温度夹 20~110
        Assert.Equal(30, pts[0].D);         // 转速夹 fan_duty 30~100
        Assert.Equal(110, pts[1].T);
        Assert.Equal(100, pts[1].D);
    }

    [Fact]
    public void 未知固定档被拒绝()
    {
        var (e, _) = MakeCfg();
        var r = e.Update(fixedMode: "turbo");
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("未知模式", r["error"]!.GetValue<string>());
    }

    [Fact]
    public void 指定档位改曲线时不动全局曲线()
    {
        var (e, fan) = MakeCfg();
        var before = e.Curve[0].D;          // 40

        var r = e.Update(curve: [new CurvePoint(50, 66)], mode: "game");
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(66, e.ModeCurves()["game"][0].D);
        Assert.Equal(before, e.Curve[0].D); // 全局没被改
    }

    [Fact]
    public void 编辑当前生效那一档时全局曲线跟着变()
    {
        var (e, fan) = MakeCfg();
        // 「固定曲线」模式下 ActiveMode = fixed_mode，所以必须先锁一档；
        // 只有 bind_mode / fixed_mode 都给不出档位时 ActiveMode 才是 null
        // （旧版 `_active_mode()` 同语义，别"优化"成回退到 _perfKey）。
        fan["fixed_mode"] = "beast";
        e.ObservePerfMode("beast");

        e.Update(curve: [new CurvePoint(50, 44)], mode: "beast");
        Assert.Equal(44, e.Curve[0].D);      // active == beast ⇒ 全局跟着写
    }

    [Fact]
    public void 没有生效档位时改某一档不动全局曲线()
    {
        var (e, _) = MakeCfg();              // bind_mode=false 且没 fixed_mode
        e.ObservePerfMode("beast");

        e.Update(curve: [new CurvePoint(50, 44)], mode: "beast");
        Assert.Equal(40, e.Curve[0].D);      // 全局保持原样（只写了 beast 槽）
        Assert.Equal(44, e.ModeCurves()["beast"][0].D);
    }

    [Fact]
    public void 开绑定的瞬间就对齐当前模式()
    {
        var (e, _) = MakeCfg();
        e.ObservePerfMode("beast");
        Assert.Equal(40, e.Curve[0].D);      // 还是全局曲线

        var r = e.SetBind(true);
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.True(r["bind_mode"]!.GetValue<bool>());
        Assert.Equal(41, e.Curve[0].D);      // 立刻换成 beast 档的曲线
    }

    [Fact]
    public void 关绑定会把固定档锁在当前生效的那一档()
    {
        var (e, fan) = MakeCfg();
        e.ObservePerfMode("game");
        e.SetBind(true);
        e.SetBind(false);

        Assert.Equal("game", fan["fixed_mode"]!.GetValue<string>());
        Assert.False(fan["bind_mode"]!.GetValue<bool>());
    }

    [Fact]
    public void 只切固定档不带曲线时立刻换全局并解除节流()
    {
        var (e, fan) = MakeCfg();
        var r = e.Update(fixedMode: "office");
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(30, e.Curve[0].D);      // office 档首点 30
    }

    [Fact]
    public void 取某档曲线给界面编辑()
    {
        var (e, _) = MakeCfg();
        var ok = e.EditCurve("game");
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(2, (ok["curve"] as JsonArray)!.Count);

        var bad = e.EditCurve("turbo");
        Assert.False(bad["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void SYS档位曲线只写自己的档且未配的档返回空()
    {
        var (e, _) = MakeCfg();
        var r = e.Update(modeCurvesSys: new Dictionary<string, IReadOnlyList<CurvePoint>>
        {
            ["game"] = [new CurvePoint(50, 40), new CurvePoint(90, 80)],
        });
        Assert.True(r["ok"]!.GetValue<bool>());

        var game = e.EditCurve("game");
        Assert.Equal(2, (game["curve_sys"] as JsonArray)!.Count);
        var office = e.EditCurve("office");
        Assert.Empty((office["curve_sys"] as JsonArray)!);   // 没配 = 这一档不控制 SYS
    }

    [Fact]
    public void 只改某一档的CPU曲线不会覆盖同档的GPU曲线()
    {
        // `CurveGpu` / `CurveCpu` 读的是**全局生效曲线**，不是这一档的存档。
        // 旧实现"只发一路时用全局值补另一路"，等于拿全局那条把这一档的存档顶掉：
        // 界面里只改了游戏档的 CPU 曲线，这一档的 GPU 曲线却悄悄变成了别的值
        // （2026-12-10 修）。
        var (e, _) = MakeCfg();
        e.Update(modeCurvesGpu: new Dictionary<string, IReadOnlyList<CurvePoint>>
        {
            ["game"] = [new CurvePoint(50, 70), new CurvePoint(90, 90)],
        });

        var r = e.Update(curveCpu: [new CurvePoint(50, 45)], mode: "game");
        Assert.True(r["ok"]!.GetValue<bool>());

        Assert.Equal(45, e.ModeCurvesCpu()["game"][0].D);
        Assert.Equal(70, e.ModeCurvesGpu()["game"][0].D);     // 没被全局的 40 顶掉
    }

    [Fact]
    public void 开绑定对齐当前档时SYS曲线也跟着换()
    {
        // `curve_sys` 是**全局**字段，切档不会自己变。旧实现只对齐 CPU/GPU ⇒
        // 从「固定曲线」切回「跟随模式」时 SYS 还挂着上一档那条曲线继续跑
        // （2026-12-10 修）。
        var (e, fan) = MakeCfg();
        e.Update(modeCurvesSys: new Dictionary<string, IReadOnlyList<CurvePoint>>
        {
            ["game"] = [new CurvePoint(50, 50), new CurvePoint(90, 90)],
        });

        fan["curve_sys"] = Curve((50, 45), (90, 100));   // 上一档留下的
        e.ObservePerfMode("game");                       // 首次只记录档位
        var r = e.SetBind(true);                         // 跟随模式：立刻对齐当前档
        Assert.True(r["ok"]!.GetValue<bool>());

        Assert.Equal(50, e.CurveSys[0].D);               // 换成 game 档的，不是旧的 45
    }

    [Fact]
    public void 开绑定对齐当前档时这一档没配SYS就清掉旧曲线()
    {
        var (e, fan) = MakeCfg();
        fan["curve_sys"] = Curve((50, 45), (90, 100));   // 上一档留下的

        e.ObservePerfMode("office");                     // office 档没配 SYS
        e.SetBind(true);

        Assert.Empty(e.CurveSys);                        // 回到"不控制第三路"
    }

    [Fact]
    public void ConfigReadsTrackLiveChangesWithoutExposingCurveStorage()
    {
        var (engine, fan) = MakeCfg();
        var copy = engine.CurveCpu;
        Assert.NotEmpty(copy);
        copy.Clear();
        Assert.NotEmpty(engine.CurveCpu);
        fan["min_duty"] = 45;
        fan["max_duty"] = 40;
        fan["curve_enabled"] = true;
        Assert.Equal(45, engine.MinDuty);
        Assert.Equal(45, engine.MaxDuty);
        Assert.True(engine.CurveEnabled);
        fan["curve_enabled"] = false;
        Assert.False(engine.CurveEnabled);
    }

    // ================================================================ 停止等待超时（2027-01）

    /// <summary>
    /// 假硬件：`ReleaseToEc` 卡住直到放行，用来复现“交回那一笔在 WMI 里不返回”。
    /// </summary>
    private sealed class GateHoldingHw : IFanHardware
    {
        public readonly ManualResetEventSlim ReleaseEntered = new(false);
        public readonly ManualResetEventSlim AllowRelease = new(false);

        public bool WritesEnabled => true;
        public bool WritesAllowed => true;
        public bool AdminOk => true;
        public string? AdminHint => null;
        public int? DutyApplied { get; private set; } = 50;

        public void SetFans(int? cpu, int? gpu, int? sys = null)
        {
            if (cpu is not null) DutyApplied = cpu;
        }

        public void ReleaseToEc()
        {
            ReleaseEntered.Set();
            AllowRelease.Wait(TimeSpan.FromSeconds(30));
            DutyApplied = null;
        }

        public (double? Cpu, double? Gpu) Temps(TimeSpan maxAge) => (60, 55);
    }

    private static ModelStore GateModel()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-fan-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var model = new ModelStore(Path.Combine(dir, "model.json"));
        model.Presets["fan"] = new JsonObject
        {
            ["curve"] = new JsonArray(
                new JsonObject { ["t"] = 50, ["d"] = 40 },
                new JsonObject { ["t"] = 70, ["d"] = 75 }),
            ["min_duty"] = 30,
            ["max_duty"] = 100,
            ["hysteresis"] = 2.0,
            ["min_interval"] = 6.0,
            ["temp_wall"] = 95,
            ["curve_enabled"] = true,
        };
        return model;
    }

    [Fact]
    public async Task Stop等写入闸超时如实报交回失败而不无限等()
    {
        var hw = new GateHoldingHw();
        using var engine = new FanCurveEngine(hw, GateModel(), () => 1000, _ => { });

        var holder = Task.Run(() => engine.ReleaseUnderGate());   // 占住 _hwGate 并卡在 ReleaseToEc 里
        Assert.True(hw.ReleaseEntered.Wait(TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = engine.Stop(release: true);
        sw.Stop();

        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.False(r["released"]!.GetValue<bool>());
        Assert.Contains("超时", r["last_error"]!.GetValue<string>());
        Assert.InRange(sw.Elapsed.TotalSeconds, 4.0, 9.0);

        hw.AllowRelease.Set();
        await holder.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Stop等控制锁超时返回失败而不无限阻塞()
    {
        var hw = new GateHoldingHw();
        using var engine = new FanCurveEngine(hw, GateModel(), () => 1000, _ => { });

        var first = Task.Run(() => engine.Stop(release: true));   // 持着控制锁卡在 ReleaseToEc
        Assert.True(hw.ReleaseEntered.Wait(TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var second = engine.Stop(release: true);
        sw.Stop();

        Assert.False(second["ok"]!.GetValue<bool>());
        Assert.False(second["released"]!.GetValue<bool>());
        Assert.Contains("控制锁", second["last_error"]!.GetValue<string>());
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 5.0);

        hw.AllowRelease.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 关闭自定义风扇等写入闸超时如实报交回失败()
    {
        var hw = new GateHoldingHw();
        using var engine = new FanCurveEngine(hw, GateModel(), () => 1000, _ => { });

        var holder = Task.Run(() => engine.ReleaseUnderGate());   // 占住 _hwGate 并卡在 ReleaseToEc 里
        Assert.True(hw.ReleaseEntered.Wait(TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = engine.SetEnabled(false);
        sw.Stop();

        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.False(r["enabled"]!.GetValue<bool>());
        Assert.False(r["released"]!.GetValue<bool>());
        Assert.Contains("超时", r["note"]!.GetValue<string>());
        Assert.InRange(sw.Elapsed.TotalSeconds, 4.0, 9.0);

        hw.AllowRelease.Set();
        await holder.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task 开启自定义风扇等控制锁超时返回失败而不无限阻塞()
    {
        var hw = new GateHoldingHw();
        using var engine = new FanCurveEngine(hw, GateModel(), () => 1000, _ => { });

        // 反射拿控制锁占住（模拟"上一项风扇操作卡在 Stop 里"）
        var lockField = typeof(FanCurveEngine).GetField("_lifecycleLock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var lifecycle = lockField.GetValue(engine)!;
        var held = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holder = Task.Run(() =>
        {
            lock (lifecycle)
            {
                held.SetResult();
                release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        });
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = engine.Start();
        sw.Stop();

        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Contains("超时", r["error"]!.GetValue<string>());
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 5.0);

        release.SetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 守护交回等写入闸超时如实抛出而不挂死守护线程()
    {
        var hw = new GateHoldingHw();
        using var engine = new FanCurveEngine(hw, GateModel(), () => 1000, _ => { });

        var holder = Task.Run(() => engine.ReleaseUnderGate());   // 占住 _hwGate 并卡在 ReleaseToEc 里
        Assert.True(hw.ReleaseEntered.Wait(TimeSpan.FromSeconds(5)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<InvalidOperationException>(() => engine.ReleaseUnderGate());
        sw.Stop();

        Assert.Contains("超时", ex.Message);
        Assert.InRange(sw.Elapsed.TotalSeconds, 4.0, 9.0);

        hw.AllowRelease.Set();
        await holder.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
