namespace QControl.Core.Devices;

/// <summary>
/// 原厂开机自启被抑制后，用户**手动**打开原厂界面时的补守护判定（纯逻辑，可单测）。
///
/// 原厂托盘图标与后台驻留都由 `ControlCenterDaemon.exe /1` 提供：平时它由原厂登录
/// 计划任务拉起；抑制自启会禁用该任务，于是手动打开 `ControlCenter.exe` 只有窗口，
/// 没有托盘图标，关掉窗口后也没有后台进程。发现「界面在跑、守护不在」且自启处于
/// 抑制态时，由 Q-Control 按原任务动作补拉一次守护进程，恢复原厂的手动使用体验。
/// </summary>
public static class VendorManualLaunch
{
    public static bool NeedsDaemon(bool uiRunning, bool daemonRunning,
                                   Func<bool> autostartSuppressed, bool shuttingDown)
        => !shuttingDown && uiRunning && !daemonRunning && autostartSuppressed();
}
