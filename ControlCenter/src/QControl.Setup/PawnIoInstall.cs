using System;
using System.IO;
using System.Reflection;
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
///    主程序自愈共用同一份）。这里只负责"把嵌入资源落地成驱动包 + 把用户态库放到
///    安装目录"，然后交给它。
///    ⚠️ 顺序必须是"先建 `Root\PawnIO` 设备节点、再装驱动"：干净系统（刚重装完）
///    上那个节点不存在，只调装驱动的 API 会直接 `ERROR_NO_SUCH_DEVINST` —— 这就是
///    2026-12-03 "重装系统后自带 PawnIO 不可用、自己装个官方的就好了" 的根因。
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
    /// 确保驱动可用，并把 `PawnIOLib.dll` 放到安装目录的 `PawnIO\` 下
    /// （主程序优先从那里加载，不再依赖官方安装器的目录）。
    /// 返回 (是否就绪, 人话说明)；不抛异常。
    /// </summary>
    public static (bool Ok, string Detail) Ensure(string installDir)
    {
        // 1) 先把库拷到程序目录：这一步不影响驱动，先做完
        string libDst = Path.Combine(installDir, PawnIoDriver.PackDirName, LibName);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(libDst)!);
            ExtractResource(LibName, libDst);
        }
        catch (Exception e)
        {
            Log.Warn(UiLoc.T("PawnIO：释放 ") + LibName + UiLoc.T(" 失败（") + e.Message + "）");
        }

        // 2) 驱动已经在（用户自己装过 / 上一版我们装过 / 节点好的）⇒ 直接返回
        var problem = PawnIoDriver.Problem();
        if (problem == 0)
        {
            Log.Info(UiLoc.T("PawnIO 已安装（") + PawnIoDriver.DescribeProblem(0) + "）");
            return (true, UiLoc.T("已安装"));
        }

        // 3) 真装一次：把嵌入的 inf/sys/cat 落成一个临时驱动包，交给共用实现
        string temp = Path.Combine(Path.GetTempPath(), "qcontrol-pawnio-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            ExtractResource("pawnio.inf", Path.Combine(temp, "pawnio.inf"));
            ExtractResource("PawnIO.sys", Path.Combine(temp, "PawnIO.sys"));
            ExtractResource("PawnIO.cat", Path.Combine(temp, "PawnIO.cat"));

            if (!PawnIoDriver.Ensure(temp, Log.Info))
                return (false, UiLoc.T("驱动安装失败：") + PawnIoDriver.DescribeProblem(PawnIoDriver.Problem()));

            Log.Info(UiLoc.T("PawnIO 驱动已安装"));
            return (true, UiLoc.T("已安装"));
        }
        catch (Exception e)
        {
            Log.Warn(UiLoc.T("PawnIO：安装异常（") + e.Message + "）");
            return (false, UiLoc.T("安装异常：") + e.Message);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* 临时目录删不掉无所谓 */ }
        }
    }

    /// <summary>把嵌入的二进制释放到指定路径（存在也覆盖：升级时要换新版）。</summary>
    private static void ExtractResource(string name, string dst)
    {
        var asm = Assembly.GetExecutingAssembly();
        string res = "QControl.Setup.pawnio." + name;
        using var s = asm.GetManifestResourceStream(res)
                      ?? throw new InvalidOperationException(UiLoc.T("安装包缺少 ") + res);
        using var f = File.Create(dst);
        s.CopyTo(f);
    }
}
