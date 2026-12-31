using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Hal.PawnIo;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// AppState 分片：**本机观测到的 AMD 固件功耗基线**（`amd-power-baseline.json`）。
///
/// 与 Intel 的 <see cref="FirmwarePlBook"/> 同职责，但条件更严：EC 的 0x29/0x2A/0x2B
/// 只要还有一个不是 0，SMU PM 表里就可能是我们自己重放进去的值 —— 那种值不能叫基线。
/// 启动时由 Program 在采样线程之前调用；写入路径上 EC 全 0 时也会补一次。
///
/// 这份书只会让「复位」有可核对的目标，**不改变任何写入行为**：读不到、写不了、手改坏了，
/// 都按「没有基线」处理，复位仍按原来的「EC 覆盖清零 + SMU 数值合理」口径走。
/// </summary>
public sealed partial class AppState
{
    private JsonObject? _amdPowerBook;
    private string? _amdPowerBookPath;
    private readonly object _amdBookGate = new();

    private string AmdPowerBookPath
        => _amdPowerBookPath ??= Path.GetDirectoryName(_model.Path) is { Length: > 0 } dir
            ? Path.Combine(dir, AmdPowerBaseline.FileName)
            : AmdPowerBaseline.FileName;

    private JsonObject AmdPowerBook
    {
        get
        {
            lock (_amdBookGate)
            {
                if (_amdPowerBook is not null) return _amdPowerBook;
                try
                {
                    if (File.Exists(AmdPowerBookPath)
                        && JsonNode.Parse(File.ReadAllText(AmdPowerBookPath)) is JsonObject o)
                    {
                        _amdPowerBook = o;
                        return _amdPowerBook;
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Loc.T($"[cpu] 读不了 amd-power-baseline.json（{e.Message}）：基线先只放内存里"));
                }
                return _amdPowerBook ??= AmdPowerBaseline.NewBook();
            }
        }
    }

    private void SaveAmdPowerBook()
    {
        try
        {
            lock (_amdBookGate)
            {
                if (Path.GetDirectoryName(AmdPowerBookPath) is { Length: > 0 } dir && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(AmdPowerBookPath,
                    AmdPowerBook.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[cpu] 写不了 amd-power-baseline.json（{e.Message}）：本次观测没留下"));
        }
    }

    private AmdPowerBaseline.Entry? AmdBaselineEntry(string? modeKey = null)
    {
        lock (_amdBookGate)
        {
            return modeKey is { Length: > 0 }
                ? AmdPowerBaseline.GetMode(AmdPowerBook, _device.Id, modeKey)
                : AmdPowerBaseline.Get(AmdPowerBook, _device.Id);
        }
    }

    /// <summary>
    /// 复位/交回后读回是否与预期固件值一致；没有依据时返回 null（不据此报错）。
    /// 预期值优先取当前性能档的实测基线，其次取档案 <c>power.amd_ppt_by_mode[档]</c>；
    /// 两者都没有才退回旧的单条基线（仅不指定档位时）。
    /// </summary>
    private string? AmdBaselineMismatch(DragonRangePpt live, string? modeKey = null)
    {
        AmdPowerBaseline.Entry? e = AmdBaselineEntry(modeKey);
        if (e is null && modeKey is { Length: > 0 }
            && AmdCpuProfile.ParseMode(_device.Raw["power"], modeKey) is { } d)
            e = new AmdPowerBaseline.Entry(d.SplW, d.SpptW, d.FpptW, "profile", "", 1);
        if (e is null) return null;
        if (AmdPowerBaseline.Matches(e.Value, live)) return null;
        return $"读回与本机固件基线（{AmdPowerBaseline.Describe(e.Value)}，来源 {e.Value.Source}）不一致："
               + "可能有其他控制源在改，或 BIOS 换了功耗策略。";
    }

    /// <summary>
    /// 启动快照：必须在采样线程套用 CPU 配置之前调用（Program 里排在 state.Start() 前）。
    /// </summary>
    public void CaptureBootAmdBaseline()
    {
        try
        {
            if (!AmdPptSupported) return;

            var upSec = Environment.TickCount64 / 1000;
            var fresh = BootSession.IsFresh(upSec, AmdPowerBaseline.LastUptime(AmdPowerBook));
            AmdPowerBaseline.SetLastUptime(AmdPowerBook, upSec);
            SaveAmdPowerBook();

            if (!fresh)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：本次开机已经跑过一次，此刻 PM 表里可能已经是我们的配置"));
                return;
            }
            if (!Current.WritesAllowed)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：EC 写入未开启"));
                return;
            }
            if (!_ec.IsAdmin())
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：没有管理员权限（EC 端口读不到）"));
                return;
            }
            // 这条快照走 PawnIO 直连 0x62/0x66，不经 GmWmi 闸门，必须和
            // AmdLiveLimitsState / AmdPowerCaptureBlock 一样挡住 _ecBlock
            // （含原厂 FanControlStatus=1 的辅助占用证据），否则会抢原厂通道，
            // 还可能把原厂切档时的中间值记成固件基线。
            if (_ecBlock is not null || VendorEcAlive)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：原厂控制中心正在运行"));
                return;
            }
            if (AmdTuningGuard.RunningTool() is { } tool)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：外部调校工具正在运行（") + tool + "）");
                return;
            }

            var ec = EcRamPort.ReadDp118Power(AmdPptProfile);
            if (ec.Nspl != 0 || ec.Nspt != 0 || ec.Nfpt != 0)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：EC 覆盖字段不全为 0")
                                  + $"（0x29={ec.Nspl} / 0x2A={ec.Nspt} / 0x2B={ec.Nfpt}），"
                                  + Loc.T("此刻读到的可能是我们上次设的值"));
                return;
            }

            var r = AmdDragonRangePower.ReadLimits(AmdPptProfile);
            if (r.Limits is not { } lv)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：SMU 读回失败 —— ") + r.Message);
                return;
            }
            if (!lv.ValidBaseline)
            {
                Console.WriteLine(Loc.T("[cpu] AMD 基线跳过：SMU 当前限值不合理"));
                return;
            }
            ObserveAmdPower(lv, "boot", AmdCpuProfile.ModeKeyForApmd(ec.Apmd));
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T($"[cpu] AMD 固件基线快照失败（不影响运行）：{e.Message}"));
        }
    }

    /// <summary>记一条观测。调用方负责确认读到的确实是固件值（EC 覆盖已交回）。</summary>
    private void ObserveAmdPower(DragonRangePpt live, string source, string? modeKey = null)
    {
        try
        {
            lock (_amdBookGate)
            {
                var spl = (int)Math.Round((double)live.Stapm, MidpointRounding.AwayFromZero);
                var sppt = (int)Math.Round((double)live.Slow, MidpointRounding.AwayFromZero);
                var fppt = (int)Math.Round((double)live.Fast, MidpointRounding.AwayFromZero);
                if (!AmdPowerBaseline.IsPlausible(spl, sppt, fppt)) return;

                var before = AmdBaselineEntry(modeKey);
                var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                if (!AmdPowerBaseline.Put(AmdPowerBook, _device.Id, spl, sppt, fppt, source, at, modeKey)) return;

                SaveAmdPowerBook();
                var after = AmdBaselineEntry(modeKey);
                Console.WriteLine(Loc.T($"[cpu] 记下本机 AMD 固件基线")
                                  + (modeKey is { Length: > 0 } ? Loc.T($"（{modeKey} 档）") : "")
                                  + $"：{AmdPowerBaseline.Describe(after!.Value)}"
                                  + Loc.T($"（来源 {source}，累计 {after.Value.Samples} 次")
                                  + (before is { } b && (b.Spl != spl || b.Sppt != sppt || b.Fppt != fppt)
                                        ? Loc.T($"，旧值 {AmdPowerBaseline.Describe(b)} 已留在 prev")
                                        : "")
                                  + "）");
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[cpu] 记 AMD 固件基线失败（不影响运行）：{e.Message}"));
        }
    }

    /// <summary>
    /// 切档后补记该档的固件实测值，并把仍未被用户改过的对应 CPU 配置（c1 狂暴 / c2 游戏 / c3 办公）
    /// 更新为实测值。只在 EC 覆盖字段 0x29/0x2A/0x2B 全为 0（当前确实是固件默认）时读 SMU，
    /// 避免把本程序写进去的覆盖值当成固件值；原厂占用 / 读取失败一律跳过，不影响运行。
    /// </summary>
    private void TryObserveAmdModeFirmware(string? modeKey)
    {
        if (_disposed || modeKey is not { Length: > 0 } || !AmdPptSupported) return;
        try
        {
            if (_ecBlock is not null || VendorEcAlive) return;
            var ec = EcRamPort.ReadDp118Power(AmdPptProfile);
            if (ec.Nspl != 0 || ec.Nspt != 0 || ec.Nfpt != 0) return;
            if (AmdCpuProfile.ModeKeyForApmd(ec.Apmd) != modeKey) return;
            var r = AmdDragonRangePower.ReadLimits(AmdPptProfile);
            if (r.Limits is not { } lv || !lv.ValidBaseline) return;
            ObserveAmdPower(lv, "mode-switch", modeKey);
            SyncAmdCpuConfigWithObserved(modeKey, lv);
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T($"[cpu] 读取 {modeKey} 档固件功耗失败（不影响运行）：{e.Message}"));
        }
    }

    private void SyncAmdCpuConfigWithObserved(string modeKey, DragonRangePpt live)
    {
        var key = modeKey switch { "beast" => "c1", "game" => "c2", "office" => "c3", _ => null };
        if (key is null) return;
        var spl = (int)Math.Round((double)live.Stapm, MidpointRounding.AwayFromZero);
        var sppt = (int)Math.Round((double)live.Slow, MidpointRounding.AwayFromZero);
        var fppt = (int)Math.Round((double)live.Fast, MidpointRounding.AwayFromZero);
        if (AmdCpuProfile.FromFirmware(spl, sppt, fppt) is not { } observed) return;
        lock (_cpuGate)
        {
            var saved = AmdCpuConfigFor(key);
            if (saved == observed || AmdFollowsFirmware(key)) return;
            var profileDefault = AmdCpuProfile.ParseMode(_device.Raw["power"], modeKey);
            // 只更新还没改过的配置：空着，或仍等于档案默认值（用户改过的不动）
            if (saved is not null && saved != profileDefault) return;
            // 正在使用中的那套不偷偷改，避免改了配置却没按它重放硬件
            if (CpuConfigEnabled && key == ActiveCpuConfig) return;
            if (_model.Set(["cpu", "profiles", key], observed.ToJson()).Ok)
                Console.WriteLine(Loc.T($"[cpu] 「{CpuConfigLabel(key)}」按本机实测固件值更新为 {observed.Summary()}"));
        }
    }
}
