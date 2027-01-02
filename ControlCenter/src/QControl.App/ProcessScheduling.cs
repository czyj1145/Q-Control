using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QControl.App;

/// <summary>
/// 进程调度保障：让采样、风扇曲线与界面在 CPU / GPU 被别的程序吃满时仍然按时拿到时间片。
///
/// <para>
/// 为什么需要（本质）：本程序是后台常驻的温控 / 监控工具，采样与风扇曲线靠 1 秒级的
/// 定时节拍推进。平时把线程放低优先级是「别抢前台」，但满载时这条逻辑会反过来伤人：
/// </para>
/// <list type="bullet">
/// <item><b>EcoQoS</b>：Windows 11 会把后台进程的线程限制在能效核（E 核）上。游戏 / 渲染
///   把整机吃满时，采样线程被挤到 E 核上排队，EC 温度快照变旧（超过 10 秒）后风扇曲线会
///   按「没有有效温度」退回固件控制，高温保护与告警也会跟着迟到 —— 最热的时候恰恰不跟手。</item>
/// <item><b>优先级</b>：游戏模式会把游戏线程抬到 High。采样线程原本是 BelowNormal，
///   在这种情况下几乎拿不到 CPU：界面读数停在上一帧（「数据未更新」）、曲线断档、
///   自救巡查误判。本程序一次采样只占单核几个百分点，却必须在节拍上，所以常驻后端
///   与界面子进程统一提到 High，关键线程再高一级（AboveNormal 相对本进程）。</item>
/// </list>
///
/// <para>
/// 界面子进程只抬优先级、<b>不长期退出功耗节流</b>：窗口不在前台时让系统把它放到能效核
/// 反而对游戏更友好（界面此时已按遮挡 / 最小化暂停刷新）；启动首帧的临时退出由
/// <c>UiStartupHint</c> 负责，两者不冲突。风扇恢复代理是主进程失联后的安全兜底，
/// 同样需要退出功耗节流。
/// </para>
/// <para>
/// 任何一步失败（旧系统缺接口 / 权限被限制）都安静跳过：调度只是体验优化，
/// 不能因为它让程序起不来。
/// </para>
/// </summary>
internal static class ProcessScheduling
{
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Policy
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessInformation(SafeProcessHandle process, int kind, ref Policy value, int size);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(SafeProcessHandle process, int kind, ref Policy value, int size);

    private static readonly int PolicySize = Marshal.SizeOf<Policy>();

    /// <summary>常驻后端：High + 退出功耗节流（采样 / 风扇曲线 / 防护循环都在这个进程里）。</summary>
    public static void ApplyBackend()
    {
        SetHighPriority();
        OptOutOfPowerThrottling();
    }

    /// <summary>风扇恢复代理：主进程失联后的交回路径，不能被满载饿住。</summary>
    public static void ApplyFanAgent()
    {
        SetHighPriority();
        OptOutOfPowerThrottling();
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { /* 仅体验优化 */ }
    }

    /// <summary>界面子进程：窗口开着时它是用户正在看的界面，只抬优先级、不退出功耗节流。</summary>
    public static void ApplyUi() => SetHighPriority();

    private static void SetHighPriority()
    {
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; }
        catch { /* 调度只是体验优化，失败不抛 */ }
    }

    /// <summary>
    /// 退出 Windows 功耗节流（EcoQoS）：把执行速度限制位显式置 0。
    /// 已经是退出状态就不重复写；失败（旧系统没有这个接口）安静跳过。
    /// </summary>
    private static void OptOutOfPowerThrottling()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return;
        try
        {
            using var self = Process.GetCurrentProcess();
            var policy = new Policy { Version = 1 };
            if (!GetProcessInformation(self.SafeHandle, ProcessPowerThrottling, ref policy, PolicySize)) return;
            if ((policy.ControlMask & ExecutionSpeed) != 0 && (policy.StateMask & ExecutionSpeed) == 0) return;
            policy.ControlMask |= ExecutionSpeed;
            policy.StateMask &= ~ExecutionSpeed;
            SetProcessInformation(self.SafeHandle, ProcessPowerThrottling, ref policy, PolicySize);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException
                                   or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 旧系统 / 受限环境：保持系统默认调度即可
        }
    }
}
