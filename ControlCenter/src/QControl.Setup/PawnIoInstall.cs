using System;
using System.IO;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// 安装 PawnIO 驱动（PCH 温度 / CPU 电压 / PL1·PL2 的唯一来源）。
///
/// **为什么由我们来装**：
/// 读数全靠这台机器上的 PawnIO 驱动；让用户"自己去找 pawnio.eu 下载安装"
/// 等于把核心功能挂在一次额外操作上。安装器本来就是管理员、本来就在装东西 ——
/// 顺手把它装上，用户全程无感。
///
/// **为什么不用官方 setup.exe 静默跑**：那个安装器是作者自写的小程序，
/// 没有任何静默开关（2.2.0 实测），只能走 GUI。所以这里直接注册驱动。
///
/// ⚠️ 具体注册步骤**不在这里**：见 `src\Shared\PawnIoDriver.cs`（与绿色版引导器、
///    主程序自愈共用同一份）。这里只负责确认安装目录里的驱动包齐全，然后交给它。
///    ⚠️ 顺序必须是"先建 `Root\PawnIO` 设备节点、再装驱动"：干净系统（刚重装完）
///    上那个节点不存在，只调装驱动的 API 会直接 `ERROR_NO_SUCH_DEVINST` —— 这就是
///    2026-12-03 "重装系统后自带 PawnIO 不可用、自己装个官方的就好了" 的根因。
///
/// ⚠️ 2027-01-01 起不再内嵌驱动原件：payload.zip 已经把 `PawnIO\` 落到安装目录
///    （绿色版、安装版同一份，见 pack-release.ps1），安装器直接读它，省掉安装包里
///    189 KB 的重复副本。这一步在载荷提交之后（Installer.cs 步骤 4b），文件必然已在。
///
/// ⚠️ **许可**：PawnIO 本体 GPL-2.0（模块 LGPL-2.1-or-later），
///    见仓库 `third_party/pawnio/COPYING`，两份许可随安装包一起放在
///    `&lt;安装目录&gt;\PawnIO\` 下。我们只分发未修改的原件。
/// ⚠️ 装不上**不算安装失败**：没有它只是少几项读数（界面整行隐藏），
///    其余功能（EC 写入、风扇、显卡、SMART）一概不受影响。
/// </summary>
internal static class PawnIoInstall
{
    private const string LibName = "PawnIOLib.dll";

    /// <summary>
    /// SETUPAPI / PnP 是同步调用、没有超时：设备安装被别的驱动安装或安全软件占住时可能一直不返回。
    /// 驱动装不上本来就不算安装失败，所以最多等 45 秒，到点就跳过，别把整个覆盖安装永远卡在半路。
    /// </summary>
    private const int TimeoutMs = 45_000;

    /// <summary>
    /// 确保驱动可用。驱动包取自 `<paramref name="installDir"/>\PawnIO\`（载荷已解包），
    /// 不再有内嵌副本。返回 (是否就绪, 人话说明)；不抛异常。
    /// </summary>
    public static (bool Ok, string Detail) Ensure(string installDir)
    {
        string packDir = Path.Combine(installDir, PawnIoDriver.PackDirName);

        // 驱动包不齐就别往下走：PawnIoDriver.Ensure 也会查，但这里先把缺哪份说清楚。
        foreach (var name in new[] { "pawnio.inf", "PawnIO.sys", "PawnIO.cat", LibName })
        {
            if (File.Exists(Path.Combine(packDir, name))) continue;
            Log.Warn(UiLoc.T("PawnIO：安装异常（") + UiLoc.T("安装包缺少 ") + Path.Combine(packDir, name) + "）");
            return (false, UiLoc.T("安装异常：") + UiLoc.T("安装包缺少 ") + name);
        }

        // 驱动已经在（用户自己装过 / 上一版我们装过 / 节点好的）⇒ 直接返回
        if (PawnIoDriver.Problem() == 0)
        {
            Log.Info(UiLoc.T("PawnIO 已安装（") + PawnIoDriver.DescribeProblem(0) + "）");
            return (true, UiLoc.T("已安装"));
        }

        var result = (Ok: false, Detail: UiLoc.T("驱动安装超时（45 秒），已跳过"));
        var worker = new Thread(() => { result = EnsureCore(packDir); })
        {
            IsBackground = true,
            Name = "pawnio-install",
        };
        worker.Start();
        if (!worker.Join(TimeoutMs))
        {
            Log.Warn(UiLoc.T("PawnIO：驱动安装超过 45 秒没有返回，已跳过（不影响其余安装）"));
            return (false, UiLoc.T("驱动安装超时（45 秒），已跳过"));
        }
        return result;
    }

    private static (bool Ok, string Detail) EnsureCore(string packDir)
    {
        try
        {
            if (!PawnIoDriver.Ensure(packDir, Log.Info))
                return (false, UiLoc.T("驱动安装失败：") + PawnIoDriver.DescribeProblem(PawnIoDriver.Problem()));

            Log.Info(UiLoc.T("PawnIO 驱动已安装"));
            return (true, UiLoc.T("已安装"));
        }
        catch (Exception e)
        {
            Log.Warn(UiLoc.T("PawnIO：安装异常（") + e.Message + "）");
            return (false, UiLoc.T("安装异常：") + e.Message);
        }
    }
}
