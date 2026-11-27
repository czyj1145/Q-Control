using System.Text.Json.Nodes;
using QControl.Core.Ec;

namespace QControl.App;

/// <summary>
/// AppState 分片：**EC 读不到时的读数兜底** + **CPU 温度取哪个源**。
///
/// 背景（2026-11-02 用户定）：别的广达机型没有标定 EC 偏移，`ec.cpu_temp` /
/// `fan*_rpm` 一律不返回 ⇒ 总览页温度空着、顶栏挂「--」、历史曲线一条断线。
/// 而 HWiNFO 用它的内核驱动能直接读到 CPU 温度与风扇转速 —— 与其"什么都没有"，
/// 不如把这些读数接过来（读数本身是真的，不是猜的）。
///
/// 纪律（2026-11-27 修订，**CPU 温度那一条换了源**）：
/// <list type="number">
/// <item>**CPU 温度优先 DTS**：EC 的 `RTMP` 是固件十几秒一刷、**4 度一档**的粗值，
///   画不出烤机过程（详见 <see cref="FillEcFromHwInfo"/>）。所以 `cpu_temp` 给界面/
///   曲线用的是 HWiNFO 的 `CPU Package`（CPU 内部 DTS），EC 原值另存 `cpu_temp_ec`；</item>
/// <item>**其余键只补缺**：显卡温度 / 风扇转速哪个缺补哪个，不整段替换 ——
///   半标定（只有 cpu_temp）的档案照样能用；</item>
/// <item>**不碰控制**：`EcFanHardware` 取温度走的是 `EcHal.CachedStatus()`（EC 原始快照），
///   这里换的是给界面/历史看的那份。**风扇曲线不会拿 HWiNFO 的温度去写 EC** ——
///   写硬件的判据只认自己标定过的那条路。</item>
/// </list>
///
/// ⚠️ 温度来自哪里必须能被查清楚：`ec.cpu_temp_src` 就是这一拍的出处
///   （`hwinfo` / `ec`），排障时看它，不靠猜。
/// </summary>
public sealed partial class AppState
{
    /// <summary>
    /// HWiNFO 的 CPU 温度（**外部**参照）。采集期标定 EC 偏移只许用它。
    ///
    /// 为什么不能拿"要标定的那路 EC 读数"当参照：那是拿自己证自己。2026-11-14 真机
    /// 踩到的样子 —— `status@4`=58 与参照 58 逐帧完全相等 ⇒ 方差 0 ⇒ 相关系数算不出 ⇒
    /// 报告写"这段采样里没有任何偏移像温度"，而温度其实一直在眼前。
    ///
    /// ⚠️ 2026-11-27 之后快照里的 `ec.cpu_temp` **本身就已经是 HWiNFO 的 DTS 值**
    ///    （见 <see cref="FillEcFromHwInfo"/>），所以别以为"从快照里取"也算独立参照 ——
    ///    标定代码取的是 `EcSampling.StatusFrame` 的**原始 EC 字节帧**，那才是待验证的那一路。
    ///
    /// 读不到就返回 null：宁可没有参照（说"判不了"），也不要一个自证的参照。
    /// </summary>
    internal double? HwCpuTempC()
    {
        try { return _hw.FindCpuTemp().Value; } catch { return null; }
    }

    /// <summary>
    /// 把 EC 段里缺的（或明显不合理的）温度/转速用 HWiNFO 补上，
    /// 并把 **CPU 温度改成"能用 DTS 就用 DTS"**（2026-11-27 改，见下）。
    /// 精简档也走这条 —— 未标定机型的历史曲线全靠它，缺了就是一条断线。
    ///
    /// 2026-11-22 改：未适配机型现在**借 NL5 的偏移表**读 EC（见 `quanta-gmwmi-generic`），
    /// 偏移不对时读出来是个"看着正常但没意义"的数 —— 程序只能识别**越界**这一种：
    /// 温度 ≤0 或 >115 ℃、转速 <0 或 >8000 一律当没读到，交给 HWiNFO。
    ///
    /// **2026-11-27 为什么要抢掉 EC 的 CPU 温度**（用户报「烤机温度反应太慢、曲线丢信息」）：
    /// EC 的 `RTMP` 是固件自己每十几秒才刷一次的粗值、**4 度一档**，实测（250 ms 连读 40 秒）
    /// 只在 63→59 跳了 2 次；烤机时 89→86→79→73 全是台阶。拿它画曲线，150 秒的窗口里
    /// 只有十几个台阶，中间的上冲/回落**根本不存在** —— 那不是"传感器慢"，是这个寄存器
    /// 天生就这么粗。HWiNFO 的 `CPU Package` 是 CPU 内部 DTS（1 度分辨率、1 秒一轮，
    /// 见 `HwInfoProcess.EnsureFastPolling`），才是"当前温度"。
    ///
    /// 铁律修订（原「EC 给了值一个字节都不动」只在**控制**上继续成立）：
    /// <list type="bullet">
    /// <item>`cpu_temp` 给界面/曲线看 —— DTS 优先，HWiNFO 不在时才回落 EC；</item>
    /// <item>`cpu_temp_ec` 保留 EC 原值（诊断、以及「固件看到多少度」的唯一出处）；</item>
    /// <item>`cpu_temp_src` 说明这一拍用的谁（`hwinfo` / `ec`），排障时不靠猜；</item>
    /// <item>**风扇曲线 / 卡死自救的控制判据仍然只走 EC**（`EcFanHardware` 读的是
    ///   `EcHal.CachedStatus()`，根本没经过这里）。</item>
    /// </list>
    /// </summary>
    private void FillEcFromHwInfo(JsonObject snap)
    {
        if (snap["ec"] is not JsonObject ec) return;

        // ---- CPU 温度 ----
        // EC 原值先留档：已标定机型上它是固件的 PECI 读数，和 DTS 差 3~6 度是正常的
        // （EC 采在封装旁边、还做了平滑，DTS 在核心里、是瞬时值），别拿这个差去"校正"任何一方。
        var ecCpu = Num(ec["cpu_temp"]);
        var ecCpuOk = EcSanity.Temp(ecCpu);
        if (ecCpuOk) ec["cpu_temp_ec"] = (long)Math.Round(ecCpu!.Value);

        // 三级优先：PawnIO 直读 MSR（最快，500 ms 级）→ HWiNFO（2 秒轮询）→ EC（十几秒一档）。
        if (Pawn()?.CpuTempC() is { } dt && EcSanity.Temp(dt))
        {
            ec["cpu_temp"] = dt;
            ec["cpu_temp_src"] = "dts";
        }
        else if (_hw.FindCpuTemp().Value is { } ct && EcSanity.Temp(ct))
        {
            ec["cpu_temp"] = (long)Math.Round(ct);
            ec["cpu_temp_src"] = "hwinfo";
        }
        else if (ecCpuOk)
        {
            // 两条外部通道都不可用（PawnIO 没装 / HWiNFO 没跑）⇒ 保留 `ReadStatus` 的 EC 值。
            ec["cpu_temp_src"] = "ec";
        }

        // ---- 显卡温度 / 风扇转速：维持"只补缺" ----
        var needGpu = !EcSanity.Temp(Num(ec["gpu_temp"]));
        var needFan = !EcSanity.Rpm(Num(ec["fan1_rpm"])) || !EcSanity.Rpm(Num(ec["fan2_rpm"]));

        if (needGpu)
        {
            // 显卡温度先问原生：nvidia-smi 直读核心温度，比 HWiNFO 的标签匹配可靠。
            if (Num(snap["gpu"]?["temp"]) is { } native)
                ec["gpu_temp"] = (long)Math.Round(native);
            else if (_hw.FindGpuTemp().Value is { } hw)
                ec["gpu_temp"] = (long)Math.Round(hw);
        }

        if (needFan)
        {
            var (fan1, fan2, _) = _hw.FindFanRpm();
            if (!EcSanity.Rpm(Num(ec["fan1_rpm"])) && fan1 is { } f1) ec["fan1_rpm"] = (long)Math.Round(f1);
            if (!EcSanity.Rpm(Num(ec["fan2_rpm"])) && fan2 is { } f2) ec["fan2_rpm"] = (long)Math.Round(f2);
        }
    }
}
