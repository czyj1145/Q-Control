namespace QControl.Core.Updates;

/// <summary>
/// 静默安装期间的“还在装 / 已失败”判定（纯函数，便于单测）。
///
/// 为什么要有：安装器是独立的提权进程，主程序只能靠状态文件 + 进程存活来猜它是否还在干活。
/// 判错了会出两种事故：太早判失败会把正常安装的界面按钮提前放开、诱导用户再点一次起第二个安装器；
/// 太晚判失败则界面永远停在「正在安装…」。
/// </summary>
public static class InstallWatch
{
    /// <summary>刚启动安装器后的宽限：进程创建 / 状态文件落盘都要一点时间，别一看不到就判死。</summary>
    public const int LaunchGraceSeconds = 5;

    /// <summary>总时限：运行时下载 + 安装 + 驱动准备最坏几分钟，超过 20 分钟视为卡死，把界面放回可重试。</summary>
    public const int TimeoutSeconds = 20 * 60;

    /// <summary>
    /// 返回 null = 继续等待；返回非空 = 安装已失败/超时，原因供界面显示并把按钮恢复。
    /// </summary>
    /// <param name="statusSeen">读得到本次安装的状态文件（旧文件已由主程序在启动前清掉）。</param>
    /// <param name="done">状态文件标记安装已结束。</param>
    /// <param name="ok">结束是否成功。</param>
    /// <param name="error">状态文件里的失败原因。</param>
    /// <param name="installerAlive">安装器进程是否还在；null = 判断不了（当作还在）。</param>
    /// <param name="elapsedSeconds">从启动安装器起经过的秒数。</param>
    public static string? Failure(bool statusSeen, bool done, bool ok, string? error,
                                  bool? installerAlive, int elapsedSeconds)
    {
        if (statusSeen && done)
        {
            if (ok) return null;      // 成功：安装器正在停旧进程 / 拉起新版，保持「正在安装…」
            return string.IsNullOrWhiteSpace(error) ? "安装程序没有给出失败原因" : error!.Trim();
        }

        if (installerAlive is false && elapsedSeconds > LaunchGraceSeconds)
            return "安装程序意外退出，没有返回结果";

        if (elapsedSeconds > TimeoutSeconds)
        {
            return installerAlive == true
                ? $"安装程序仍在运行，但超过 {TimeoutSeconds / 60} 分钟仍未完成（可能已卡住）；请先在任务管理器结束安装程序再重试"
                : $"安装超过 {TimeoutSeconds / 60} 分钟仍未完成";
        }

        return null;
    }
}
