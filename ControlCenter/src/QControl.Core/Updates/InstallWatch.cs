namespace QControl.Core.Updates;

/// <summary>
/// 静默安装期间的“还在装 / 已失败”判定（纯函数，便于单测）。
///
/// 为什么要有：安装器是独立的提权进程，主程序只能靠状态文件 + 进程存活来猜它是否还在干活。
/// 判错了会出两种事故：太早判失败会把正常安装的界面按钮提前放开、诱导用户再点一次起第二个安装器；
/// 太晚判失败则界面永远停在「正在安装…」。
///
/// ⚠️ 超时按「状态文件多久没动静」判，不按总时长判（2027-01）：弱网下安装器光下载
///    .NET 运行时就可能远超 20 分钟，而进度回调会持续刷新状态文件 —— 只要它还在动
///    就是在干活，不该误报「安装失败」；反过来真卡死的安装器（WMI 挂死、文件被占用）
///    状态文件会停住不动，按 idle 判能及时发现。
/// </summary>
public static class InstallWatch
{
    /// <summary>刚启动安装器后的宽限：进程创建 / 状态文件落盘都要一点时间，别一看不到就判死。</summary>
    public const int LaunchGraceSeconds = 5;

    /// <summary>状态文件这么久没动静视为卡死（安装器每一步都刷新它，正常安装停不下来）。</summary>
    public const int StalledSeconds = 10 * 60;

    /// <summary>启动后这么久还没有状态文件 = 安装器没正常跑起来（正常路径提权后 1 秒内就写）。</summary>
    public const int NoStatusSeconds = 60;

    /// <summary>兜底总时限：状态文件哪怕还在刷新，超过它也当卡死（防「刷新但永不结束」的死循环）。</summary>
    public const int HardTimeoutSeconds = 60 * 60;

    /// <summary>
    /// 界面放回可重试后，旧安装器进程还挂着：闲置超过这么久（或没有状态文件而总耗时
    /// 超过这么久）才允许主程序在「重新安装」时动手结束它 —— 它可能只是慢，不能一看到就杀。
    /// </summary>
    public const int KillIdleSeconds = 5 * 60;

    /// <summary>
    /// 返回 null = 继续等待；返回非空 = 安装已失败/超时，原因供界面显示并把按钮恢复。
    /// </summary>
    /// <param name="statusSeen">读得到本次安装的状态文件（旧文件已由主程序在启动前清掉）。</param>
    /// <param name="done">状态文件标记安装已结束。</param>
    /// <param name="ok">结束是否成功。</param>
    /// <param name="error">状态文件里的失败原因。</param>
    /// <param name="installerAlive">安装器进程是否还在；null = 判断不了（当作还在）。</param>
    /// <param name="elapsedSeconds">从启动安装器起经过的秒数。</param>
    /// <param name="idleSeconds">状态文件多久没更新；statusSeen=false 时为 null。</param>
    public static string? Failure(bool statusSeen, bool done, bool ok, string? error,
                                  bool? installerAlive, int elapsedSeconds, int? idleSeconds)
    {
        if (statusSeen && done)
        {
            if (ok) return null;      // 成功：安装器正在停旧进程 / 拉起新版，保持「正在安装…」
            return string.IsNullOrWhiteSpace(error) ? "安装程序没有给出失败原因" : error!.Trim();
        }

        if (installerAlive is false && elapsedSeconds > LaunchGraceSeconds)
            return "安装程序意外退出，没有返回结果";

        // 启动了却迟迟不写状态文件：安装器没正常跑起来，等再久也不会有结果。
        // 进程确认没了的情况已被上面的「意外退出」抓住，这里覆盖还活着 / 判断不了的两种。
        if (!statusSeen && elapsedSeconds > NoStatusSeconds)
            return $"安装程序启动了 {Math.Max(1, elapsedSeconds / 60)} 分钟还没有写入安装进度，可能没有正常启动；点「重新安装」会先结束它再装";

        // 状态文件停住不动 = 安装器卡死（慢网下载时它会持续刷新，不会走到这里）
        if (statusSeen && idleSeconds is { } idle && idle > StalledSeconds)
            return $"安装程序已超过 {StalledSeconds / 60} 分钟没有任何进展，可能已卡住；点「重新安装」会先结束它再装";

        if (elapsedSeconds > HardTimeoutSeconds)
            return $"安装超过 {HardTimeoutSeconds / 60} 分钟仍未完成；点「重新安装」会先结束它再装";

        return null;
    }
}
