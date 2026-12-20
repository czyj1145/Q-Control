using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Model;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**显卡模式切换的两头保护**。
///
/// <para>
/// 一头在写之前：把"现在挂着外接屏 / GPU 正在忙 / 在用电池"这类**用户看不见的风险**
/// 说出来（只提示、不拦截 —— 多屏用户切模式是正常需求）。
/// </para>
/// <para>
/// 一头在重启之后：GFXT（写）与 SAPD（读）是两条寄存器，写完立刻回读读到的必然是旧档，
/// 所以"固件到底认没认"只有**下次开机读 SAPD** 才是合法证据。这里把请求的档位记下来，
/// 开机比对，不匹配就如实说"上次没切成功"，而不是让用户自己盯着屏幕猜。
/// </para>
/// </summary>
public sealed partial class AppState
{
    private readonly GfxSwitchJournal? _gfxSwitch;

    /// <summary>
    /// 写 GFXT **成功之后**记一笔：记的是"我们请求了哪一档"，以及写之前读到的 SAPD。
    /// 只有写成功才记 —— 写失败还记账，下次开机就会报一个根本没发生过的"切换失败"。
    /// </summary>
    public void RecordGfxSwitch(int mode)
    {
        if (_gfxSwitch is null) return;
        try
        {
            _gfxSwitch.RecordPending(mode, _gfxMode, DateTimeOffset.Now);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[gfx] 记账失败（不影响本次写入）：") + e.Message);
        }
    }

    /// <summary>
    /// **开机时**判定上一次切换有没有生效（只由服务启动路径调用）。
    /// 读不到 SAPD（EC 未就绪 / 档案没这条命令）就保留 pending，留到下次开机再判。
    /// </summary>
    public void CheckGfxSwitchResult()
    {
        if (_gfxSwitch?.Pending is null) return;

        int? current = null;
        try
        {
            // `ReadGfxMode` 读的是 SAPD（这次开机实际生效的档），字段名是 gfx_mode
            if (_ec.ReadGfxMode()["gfx_mode"] is JsonValue jv)
            {
                if (jv.TryGetValue<int>(out var i)) current = i;
                else if (jv.TryGetValue<uint>(out var u)) current = (int)u;
                else if (jv.TryGetValue<double>(out var d)) current = (int)Math.Round(d);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[gfx] 开机读 SAPD 失败（下次开机再判）：") + e.Message);
            return;
        }
        if (current is not { } cur) return;

        if (_gfxSwitch.Evaluate(cur, DateTimeOffset.Now) is not { } res) return;

        var reqName = GfxName(res.Requested);
        var curName = GfxName(res.Current);
        if (res.Applied)
        {
            Console.WriteLine(Loc.T($"[gfx] 上次切换已生效：请求「{reqName}」，本次开机读到的就是它"));
            return;
        }

        Console.Error.WriteLine(Loc.T($"[gfx] 上次切换**没有生效**：请求「{reqName}」({res.Requested})，")
                                + Loc.T($"本次开机读到「{curName}」({res.Current})"));

        _guardLog.Add(new GuardAlert(
            GuardCodes.GfxSwitchFailed,
            GuardSeverity.Warn,
            "显卡模式没切成功",
            $"上次请求切到「{reqName}」（{res.Requested}），重启后固件实际给的是「{curName}」（{res.Current}）。"
            + "常见原因：切换时电池供电 / 接着外接屏 / 固件策略不允许这一档。再切一次即可，档位没有被拉黑。",
            0), DateTimeOffset.Now);
    }

    /// <summary>
    /// 切换前的**提示**（不是拦截）。返回空列表 = 没发现需要注意的事。
    ///
    /// 三条都只讲"用户此刻看不见的事"，不重复界面上已经写着的说明：
    /// 外接屏会在切换后短暂没信号、GPU 忙着时切换要中断手上的任务、电池上切独显更费电。
    /// </summary>
    public IReadOnlyList<string> GfxPreflightWarnings(int mode)
    {
        var list = new List<string>();
        var snap = _cache;

        // ① 外接屏：切到集显输出时，由独显驱动的那块屏会没信号（重启后可能恢复，也可能不恢复）
        var monitors = QControl.Hal.Sys.DisplayTopology.MonitorCount();
        if (monitors > 1)
            list.Add(mode == 3
                ? $"检测到 {monitors} 个显示器：切到集显输出后，接在独显上的外接屏可能没有信号"
                : $"检测到 {monitors} 个显示器：切换并重启后，外接屏可能需要重新插拔才会亮");

        // ② GPU 正在被使用：重启会中断，而且切换过程中驱动重载本来就容易挂
        if (Num(snap?["gpu"]?["usage"]) is { } use && use >= 10)
            list.Add($"GPU 当前占用 {use:0}%：切换要重启，正在跑的程序会被中断");

        // ③ 电池供电切独显直连：不是错误，但续航会明显变差，值得先说一句
        var plugged = (snap?["battery"] as JsonObject)?["plugged"];
        if (mode == 2 && plugged is JsonValue pv && pv.TryGetValue<bool>(out var onAc) && !onAc)
            list.Add("当前是电池供电：切到独显直连后耗电会明显变快");

        return list;
    }

    /// <summary>档位的中文名（日志 / 弹窗用，与界面同一套叫法）。</summary>
    public string GfxName(int mode) => mode switch
    {
        1 => "混合输出",
        2 => "独显直连",
        3 => "集显输出",
        _ => $"模式 {mode}",
    };
}
