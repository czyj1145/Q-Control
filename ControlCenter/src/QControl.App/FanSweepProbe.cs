using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;

namespace QControl.App;

/// <summary>
/// 「一键采集」里的**风扇扫速**：我们自己把两路风扇拉满、再降到 40%，
/// 采下这一路的转速形状 —— 用来认出「哪个偏移是 fan1 / fan2」。
///
/// <para>
/// 为什么需要它（2026-12-06）：风扇偏移原来是靠「引导原厂」那一段顺带采的 ——
/// 用户在原厂里把风扇拉起来，我们每 250 ms 补一帧 status。采集改成两阶段之后，
/// 那一段原厂在跑，我们的 EC 通道整个让出去了（读也不发），快照里连转速字段都没有
/// ⇒ 形状样本永远是空的，全新模具就认不出风扇偏移。
/// </para>
///
/// <para>
/// 为什么现在敢写风扇（<see cref="MachineProbe"/> 里明确写着"不做"）：
/// 那一段的顾虑是「EC 拿到非零 UFA 就一直按它转，回原生只能重启」——
/// 这个顾虑对**写进去不打算还**的场景成立。这里不一样：我们在阶段 A（原厂已退出、
/// 通道独占）里扫速，扫完立刻 <see cref="EcHal.ReleaseToEc"/>（`0x0206=0` + 三路
/// UFA=`0xFF`，2026-11-18 实测 8 秒内真回到固件自己的温度曲线）。
/// 换句话说：写是有回头路的，而且回头路本身就是运行期风扇曲线每次停手都在走的那条。
/// </para>
///
/// <para>
/// ⚠️ 失败语义（最坏情况必须说清）：`ReleaseToEc` 第一步写 `0x0206=0` 失败时，
/// 它**不会**去写 `0xFF`（那一刻等于把风扇拉到 100%），于是风扇会停在最后一次
/// 我们写的转速上，直到重启/睡眠唤醒。这种情况必须如实写进采集包与自检，
/// 不能因为"扫描本身成功了"就当没事。
/// </para>
///
/// <para>
/// ⚠️ 只读采集（<c>requested=false</c>）整段跳过：那是"一个字节都不写"的承诺。
/// </para>
/// </summary>
internal static class FanSweepProbe
{
    /// <summary>拉满的那一档。取 100 而不是 90：形状越陡越好认，且不碰 duty 上限。</summary>
    private const int HighDuty = 100;

    /// <summary>降下来的那一档。取 40 而不是 30：30 是 `min_duty` 钳位线，再低就被钳住不动了。</summary>
    private const int LowDuty = 40;

    /// <summary>换档后等多久再采：风扇从 40% 到 100% 实测 2~4 秒（大惯量叶轮）。</summary>
    private const int HoldMs = 2600;

    /// <summary>
    /// 每帧间隔（2026-12-10：320 → 800）。
    ///
    /// 原厂读状态的实测节奏是 6.1~6.6 秒一次（2026-12-09 抓包，300 秒 35 帧）。
    /// 320 ms 在这台 G15 上等于把 EC 的占用率抬到 10%（往返实测 25~46 ms），
    /// 比原厂高一个数量级 —— 而扫速要的只是"这一档稳定后的转速"，不需要高频。
    /// 800 ms × 7 帧仍然够 <see cref="FanLayoutAdvisor"/> 判形状（两档共 ~11 秒）。
    /// </summary>
    private const int SampleMs = 800;

    /// <summary>每一档采几帧。两档共 14 帧，够 <see cref="FanLayoutAdvisor"/> 判形状。</summary>
    private const int FramesPerStep = 7;

    public sealed record Result(JsonObject Json, IReadOnlyList<LayoutSample> Samples);

    /// <summary>
    /// 跑一遍扫速。返回的样本喂给 <see cref="FanLayoutAdvisor"/>，JSON 段进采集包。
    /// </summary>
    /// <param name="requested">用户选的是完整采集（true）还是只读采集（false）。</param>
    /// <param name="stop">提前结束信号（界面「结束」）。返回 true 就收档并把风扇交回固件。</param>
    public static Result Run(AppState st, bool requested, Action<string> stage, Func<bool>? stop = null)
    {
        stop ??= static () => false;
        var notes = new List<string>();
        var samples = new List<LayoutSample>();
        var json = new JsonObject { ["ran"] = false, ["duties"] = new JsonArray(HighDuty, LowDuty) };

        var skip = SkipReason(st, requested);
        if (skip is not null)
        {
            json["skip"] = skip;
            return new Result(json, samples);
        }

        var fanSub = st.Ec.Spec.Sub("fan");
        json["cmd"] = fanSub;

        // 与 MachineProbe 同一套：采集期间用**临时写授权**绕过"机型未验证/总闸"那道门
        // （管理员与 arm 照判）。不开这个窗口，未适配机型上扫速会被直接拒 ——
        // 而那正是最需要它的人（全新模具没有可继承的风扇偏移）。
        using var scope = st.Ec.OpenWriteProbe(TimeSpan.FromSeconds(60), (ushort)fanSub);

        var released = false;
        try
        {
            stage($"风扇扫速：拉满 {HighDuty}%…");
            st.Ec.SetFans(HighDuty, HighDuty);
            Thread.Sleep(HoldMs);
            Collect(st, samples, stop);

            if (!stop() && !st.EcContended)
            {
                stage($"风扇扫速：降到 {LowDuty}%…");
                st.Ec.SetFans(LowDuty, LowDuty);
                Thread.Sleep(HoldMs);
                Collect(st, samples, stop);
            }
            // 原厂在扫速中途起来 ⇒ EC 已让出，第二档不必再写（写了也被闸门挡回）。
            else if (st.EcContended)
            {
                notes.Add("扫速中途原厂控制中心启动，EC 通道已让出：只采到一档的转速形状，"
                          + "风扇归属按已有样本判。");
            }
        }
        catch (Exception e)
        {
            notes.Add("风扇扫速中途失败：" + e.Message);
        }
        finally
        {
            // 无论上面成没成，都要把风扇交回固件 —— 否则这台机器会一直按我们最后写的
            // 那一档转，直到重启。失败要如实记，别让"扫描成功"把这件事盖过去。
            try
            {
                st.Ec.ReleaseToEc();
                released = true;
            }
            catch (Exception e)
            {
                notes.Add("交回固件失败（风扇可能停在最后一次写入的转速上，重启或睡眠唤醒可复位）："
                          + e.Message);
            }
        }

        json["ran"] = samples.Count > 0;
        json["samples"] = samples.Count;
        json["released"] = released;
        if (notes.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var n in notes) arr.Add(n);
            json["notes"] = arr;
        }
        return new Result(json, samples);
    }

    /// <summary>采帧：每 <see cref="SampleMs"/> 一帧，采满 <see cref="FramesPerStep"/> 帧。</summary>
    private static void Collect(AppState st, List<LayoutSample> into, Func<bool> stop)
    {
        for (var i = 0; i < FramesPerStep; i++)
        {
            if (stop()) return;
            if (i > 0) Thread.Sleep(SampleMs);
            var frame = EcSampling.StatusFrame(st);
            // 参照值（CPU 功耗 / 温度）与风扇偏移无关，留 NaN —— 与观察那一段同口径。
            if (frame is not null)
                into.Add(new LayoutSample(double.NaN, double.NaN, double.NaN, frame));
        }
    }

    /// <summary>能不能扫：只读 / 未适配机型 / 无写权限 / 非管理员 / 档案没有风扇命令，都不扫。</summary>
    private static string? SkipReason(AppState st, bool requested)
    {
        if (!requested)
            return "只读采集：一个字节都不写，风扇扫速跳过（风扇偏移只能靠通用档案继承）。";

        // ⚠️ **未适配机型一律不扫速**（2026-12-10 加，判据与 SysReadPolicy / EcReadGuard 同源）。
        //
        // 现场（2026-12-10，隐星 G15 / SKU 58 / 老固件）：用户点「一键采集」，程序在
        // 这台没验证过的固件上第一次写风扇 —— `0x0206=1` 然后 `0x0205=100%` —— 采集过程中
        // EC 卡死：读不到数据、原厂控制台打不开（白屏）、关机要长按电源键。
        //
        // `0x0205` 是**唯一会让风扇钉在一个值上的命令**：写进去之后固件不再按自己的曲线跑，
        // 要交回必须 `0x0206=0` + 三路 UFA=`0xFF` 两条都成。一旦卡死在写的当口，这两条都发不出去。
        // 收益（认出哪两个偏移是 fan1/fan2）远小于风险（用户得拔电）。
        //
        // 和 `0x0207` 一样的道理：**没证据就先不发**。要风扇偏移，等这台机器有了自己的档案
        // （作者按实测给一份），别拿它的固件去赌。
        if (!st.Current.MachineTrusted)
            return "未适配机型（型号名没命中档案）：不写风扇。0x0205 会把转速钉住，"
                   + "万一交不回去只能重启；等这台机器有了自己的档案再扫。";

        if (st.Ec.Spec.Sub("fan") <= 0)
            return "机型档案没有声明 ec.cmd.fan，没有可写的风扇命令。";
        if (st.Ec.Spec.Fans <= 0)
            return "档案没声明风扇路数，扫速认不出形状。";

        // 原厂在跑时 EC 通道整个让出去了（闸门挡所有命令，`AdoptStep>0` 也放不开它）：
        // 这时候开写窗口只是白等 + 写不进去，直接跳过并说清原因。
        if (st.EcContended)
            return "原厂控制中心正在运行、EC 通道已让出：扫速要写风扇，等它退出后再采。";

        // ⚠️ 这里**不**判 `WritesAllowed`：采集会用临时写授权绕过"机型未验证/总闸"那道门
        //    （见 Run 里的 OpenWriteProbe），未适配机型正是扫速的目标场景。
        //    管理员那道门绕不过，所以照判。

        // 非管理员下 WMI 的写**不报错也不生效**（与 MachineProbe 同一条判据）：
        // 放过去只会采到一堆"没变化"的帧，然后把风扇偏移判成"认不出"。
        if (!st.Ec.IsAdmin())
            return "控制中心不是管理员：非管理员下写命令会被 WMI 接受但不生效，"
                   + "按管理员身份重启后再采一次才有转速形状。";
        return null;
    }
}
