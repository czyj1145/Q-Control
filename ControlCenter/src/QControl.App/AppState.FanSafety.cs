using System.Text.Json.Nodes;
using QControl.App.Power;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// AppState 分片：**风扇接管的外部安全守护** —— ACPI 13 熔断、睡眠交还与唤醒只读闸门。
///
/// <para>
/// 三件事共用 <see cref="EcHal.FanWriteGate"/> 这一道口子：任何写 UFA 的路径（曲线、手动、最大转速、
/// FN+1）都会被拦下；而交回固件的 <c>ReleaseToEc</c> 永远畅通 —— "停写"绝不能变成"把转速钉死"。
/// </para>
///
/// <para>
/// ACPI 13（EC 超时）与 15（返回未请求数据）严格分级：只有 13 在 10 分钟内达到阈值才熔断；
/// 15 只记进日志并附 ±5 秒的 EC 操作上下文，供事后对照，不触发任何控制动作。
/// </para>
/// </summary>
public sealed partial class AppState
{
    private readonly AcpiEventWatch _acpiWatch = new();
    private SuspendGuard? _suspendGuard;
    private volatile bool _acpiFused;
    private int _acpiTimeouts10m;
    private int _acpiOther10m;
    private long _acpiLastScanAt;
    private int _resumeGate;

    /// <summary>统一的风扇写入闸门原因；null = 放行。</summary>
    private string? FanWriteBlockReason()
    {
        if (_disposed || _shuttingDown) return "系统正在退出，已停止 EC 通信";
        if (_acpiFused)
            return Loc.T($"最近 {AcpiEventPolicy.WindowMinutes} 分钟内 ACPI 13（EC 超时未响应）达到 "
                         + $"{AcpiEventPolicy.FuseThreshold} 次，已停止风扇接管并交回固件");
        if (Volatile.Read(ref _resumeGate) != 0)
            return Loc.T("睡眠唤醒后等待交还确认与有效温度样本，暂不写风扇");
        return null;
    }

    /// <summary>挂系统级睡眠/唤醒通知（不依赖托盘窗口句柄）。幂等。</summary>
    internal void StartFanSafety()
    {
        if (_suspendGuard is not null) return;
        _suspendGuard = new SuspendGuard(OnSystemSuspendOrResume);
        if (!_suspendGuard.Start())
            Console.Error.WriteLine(Loc.T("[fan] 系统睡眠通知注册失败：挂起前无法主动交还风扇"));
    }

    private bool FanLeaseOwned
    {
        get { lock (_leaseLock) return _fanLeaseOwned; }
    }

    private void OnSystemSuspendOrResume(bool suspend)
    {
        if (_disposed) return;
        if (suspend)
        {
            // 先落闸门，再停写/交还：这中间任何一拍曲线或热键都进不来。
            Volatile.Write(ref _resumeGate, 1);
            try { _fan.Stop(release: true); }
            catch (Exception e) { Console.Error.WriteLine(Loc.T($"[fan] 睡眠前停曲线失败：{e.Message}")); }
            TryHandFanBack("睡眠前");
            Console.WriteLine(Loc.T("[fan] 系统进入睡眠：已停写并尝试交回 EC 固件"));
            return;
        }

        try { _ec.OnSystemResume(); } catch { /* 清内存状态，不影响恢复 */ }
        ResumeFromSleep("系统从睡眠 / 休眠恢复（风扇守护）");
        Console.WriteLine(Loc.T("[fan] 系统已唤醒：风扇保持只读，等待交还确认与有效温度样本"));
    }

    /// <summary>尽力交回 EC 固件；失败只如实记日志，租约留给恢复代理或下次启动。</summary>
    private void TryHandFanBack(string where)
    {
        if (!FanLeaseOwned && _ec.DutyApplied is null) return;
        try
        {
            var r = _ec.ReleaseToEc();
            var verified = r.TryGetPropertyValue("release_verified", out var v)
                           && v is JsonValue jv && jv.TryGetValue<bool>(out var b) && b;
            Console.WriteLine(Loc.T($"[fan] {where}交回 EC："
                                    + (verified ? "已确认固件接管" : "已发交回命令，未取得读回确认")));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[fan] {where}交回失败（保留占用租约待重试）：{e.Message}"));
        }
    }

    /// <summary>每 5 秒由自救巡查调用：每 60 秒扫一次 Windows 的 ACPI 13/15 事件。</summary>
    internal void CheckAcpiEvents()
    {
        if (_disposed || !BootModeRestoreAllowed) return;
        var now = Environment.TickCount64;
        if (now - _acpiLastScanAt < 60_000) return;
        _acpiLastScanAt = now;

        var scan = _acpiWatch.Scan();
        if (!scan.QueryOk) return;      // 查询失败：沿用通道自身的断路器/闩锁保护，不做当次判定
        Volatile.Write(ref _acpiTimeouts10m, scan.Timeouts);
        Volatile.Write(ref _acpiOther10m, scan.Other);

        foreach (var ev in scan.Fresh)
        {
            var ctx = EcOpTrace.Around(ev.TimeUtc, 5, 8);
            var when = ev.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");
            Console.WriteLine(Loc.T($"[ec] Windows ACPI {ev.Id} · {when} · 记录 {ev.RecordId} · "
                                    + "前后 5 秒内 EC 操作："
                                    + (ctx.Count > 0 ? string.Join(" | ", ctx.Select(o => o.Text()))
                                                     : "无匹配记录")));
        }

        if (_acpiFused || !AcpiEventPolicy.ShouldFuse(scan.Timeouts)) return;
        _acpiFused = true;
        Console.Error.WriteLine(Loc.T($"[ec] 最近 {AcpiEventPolicy.WindowMinutes} 分钟内 ACPI 13 共 "
                                      + $"{scan.Timeouts} 次（阈值 {AcpiEventPolicy.FuseThreshold} 次）："
                                      + "停止风扇曲线写入并交回 EC 固件"));
        try { _fan.Stop(release: true); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T($"[fan] 熔断停曲线失败：{e.Message}")); }
        TryHandFanBack("ACPI 超时熔断后");
    }

    /// <summary>采样线程每拍调用：交还已确认且拿到有效温度样本，才解除唤醒只读闸门。</summary>
    internal void CheckResumeGate()
    {
        if (Volatile.Read(ref _resumeGate) == 0) return;
        if (_disposed || _shuttingDown) return;
        // 租约未清 = 交还尚无确认证据（见 CompleteFanRelease / FanReleaseVerifyPolicy）
        if (FanLeaseOwned) return;
        var sample = _ec.CachedSample(TimeSpan.FromSeconds(5));
        if (sample is null || (sample.Reading("cpu_temp") is null && sample.Reading("gpu_temp") is null))
            return;
        Volatile.Write(ref _resumeGate, 0);
        Console.WriteLine(Loc.T("[fan] 唤醒只读守护解除：交还已确认且取得有效温度样本，恢复风扇写入"));
    }

    /// <summary>只读态手动重试交还（<c>POST /api/ec/fan-release</c>），不修改曲线配置。</summary>
    internal JsonObject RetryFanRelease()
    {
        try
        {
            if (_fan.Running) _fan.Stop(release: true);
            return _ec.ReleaseToEc();
        }
        catch (Exception e)
        {
            return new JsonObject { ["ok"] = false, ["error"] = e.Message };
        }
    }

    /// <summary>给 <c>/api/guard</c> 与诊断用的风扇安全状态。</summary>
    internal JsonObject FanSafetyState() => new()
    {
        ["acpi_fused"] = _acpiFused,
        ["acpi_timeouts_10m"] = Volatile.Read(ref _acpiTimeouts10m),
        ["acpi_other_10m"] = Volatile.Read(ref _acpiOther10m),
        ["resume_read_only"] = Volatile.Read(ref _resumeGate) != 0,
        // 接管中（曲线 / 临时满转）的租约是正常配套；"曲线没跑却还留着租约"才是交还欠账
        ["release_unconfirmed"] = FanLeaseOwned && !_fan.Running,
        ["write_block"] = FanWriteBlockReason(),
    };
}
