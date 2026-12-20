using QControl.Core.Localization;

namespace QControl.Core.Ec;

/// <summary>
/// 「原厂控制中心正在跑，EC 通道被它占着」的判定 —— **纯逻辑**，进程枚举由调用方做。
///
/// <para>
/// 为什么这不算"保守"而必须硬拦（2026-12-06 现场反馈）：广达这套固件的 EC 通道只有
/// 一条 —— `root\wmi` 的 <c>RW_GMWMI</c>，它的 <c>BufferBytes</c> 是**跨进程共享的单槽
/// 32 字节缓冲区**，写→Put→重取读回三步非原子，也没有任何跨进程锁。原厂
/// <c>ControlCenterDaemon.exe</c> 后台跑着用户风扇曲线（反编译 3.0.0.16 实证：
/// <c>SetFanSpeedWMI</c> + timer），我们也在同一条通道上每拍读状态、按曲线写 UFA。
/// 两边同时 Put 的结果是**把对方的命令顶掉**：
/// </para>
/// <list type="bullet">
/// <item>轻的：回帧不是自己那条命令的应答（回显对不上）⇒ 我们"读不到信息"，
///   原厂界面上数字乱跳 / 卡住；</item>
/// <item>重的：固件正在处理一条命令时被另一条覆盖，EC 卡在半条命令上不吐字节 ⇒
///   之后所有 ACPI EC 事务（含关机那条）一起等超时 —— 用户看到的就是
///   「关机/重启必须长按电源键」，而 EC 的状态要**拔掉电源、长按 30 秒**才清得掉。</item>
/// </list>
///
/// <para>
/// 所以只要原厂**碰 EC** 的进程在跑，我们一条命令都不发（**读也不发** —— 读同样要
/// 写缓冲区再 Put，一样会踩到对方在途的那条）。退出原厂软件后自动恢复，不需要重启我们。
/// </para>
///
/// <para>
/// ⚠️ 名单只收**碰 EC 的三只**。`HkeyOSDSvis.exe` / `HkeyUserPS.exe`（提示条 OSD）
/// 实测不碰这条通道 —— 把它们算进来，会让"只装了原厂 OSD 的机器"整台变成只读，
/// 那是把正常的机器误判成冲突（本机就装着这两个进程，一直共存无碍）。
/// </para>
///
/// <para>
/// ⚠️ 判定看**进程在不在**，不看它此刻有没有在发命令：daemon 的发送节奏由温度/计时器
/// 决定，我们无法可靠地"只躲开它发包的那几毫秒"。宁可整段让开。
/// </para>
/// </summary>
public static class EcContention
{
    /// <summary>
    /// 会经 <c>RW_GMWMI</c> 读写 EC 的原厂进程（小写比较，与 <c>VendorControl</c> 的名单同源）。
    /// </summary>
    public static readonly string[] EcClients =
    [
        "controlcenter.exe",          // 主界面：读数 + 切档 + 背光 + 风扇
        "controlcenterdaemon.exe",    // 后台守护：用户风扇曲线的执行者（界面关了它还在写）
        "cdsosrv.exe",                // 原厂的配套服务进程
    ];

    /// <summary>这个名字是不是"碰 EC 的原厂进程"（大小写不敏感）。</summary>
    public static bool IsEcClient(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && Array.IndexOf(EcClients, name.Trim().ToLowerInvariant()) >= 0;

    /// <summary>
    /// 现在能不能发命令。返回 null = 通道归我们；否则返回**给用户看的理由**（也用作异常文案）。
    ///
    /// <paramref name="running"/> 是"此刻在跑的原厂进程名"（可以是真实大小写，也可以是全小写）。
    /// 只挑出名单里的那几只 —— 别的原厂进程（OSD 等）不参与判定。
    /// </summary>
    public static string? Reason(IEnumerable<string?> running)
    {
        var hit = new List<string>();
        foreach (var raw in running)
        {
            if (!IsEcClient(raw)) continue;
            var name = raw!.Trim();
            // 同一个进程名只报一次（快照里可能重复出现）
            if (!hit.Exists(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
                hit.Add(name);
        }
        if (hit.Count == 0) return null;

        return Loc.T("原厂控制中心正在运行（") + string.Join(Loc.IsEnglish ? ", " : "、", hit) + Loc.T("），它和我们共用同一条 EC 通道（WMI RW_GMWMI 的单槽缓冲区，没有跨进程锁）：")
             + Loc.T("两边同时发命令会互相顶掉，严重时 EC 会卡在半条命令上 —— ")
             + Loc.T("关机/重启卡住、风扇失控就是这么来的。")
             + Loc.T("所以这里暂停全部 EC 通信（读也不发），退出原厂软件后自动恢复。");
    }
}
