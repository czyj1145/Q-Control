namespace QControl.Core.Devices;

/// <summary>
/// 「显卡模式摆哪几档、能不能写、写之前要不要再问一句」的唯一判定处。
///
/// <para>
/// 事实前提（2026-12-01 复核）：`1/2/3` 是广达 `0x0203` 的固定枚举（反编译原厂
/// ControlCenter v3.0.0.25 印证），**档位种类不会猜错**；猜不出来的只有"这台有没有这一档"。
/// `0x0202` 的 a4/a6（原厂 GetHardwareStatus 的 IsSupportHSR / IsSupportDDS）在半数机型上
/// 根本没填对（本机 a6 读 1，实际正跑独显直连），只能当单向证据，不能拿来枚举。
/// </para>
///
/// <para>
/// 所以规则分两种机器：
/// <list type="bullet">
///   <item><b>已验证机型</b>：只画档案声明过的档位（作者在原厂控制台看过）。准确、无噪音。</item>
///   <item><b>未适配机型</b>：三档都摆出来，但每档都是「未验证」，第一次写要勾选确认；
///         写成功后按机器记一次 ack（<see cref="GfxModeMemo"/>），之后不再重复问。
///         固件到底认不认这一档只有重启后才知道 —— `0x0203` 写后回读读到的是上次开机的
///         SAPD 旧值，不能拿来记 accepted/rejected。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 这里的函数**只管判定**，不碰硬件也不读文件：调用方把证据递进来，方便单测钉死。
/// </para>
/// </summary>
public static class GfxModePolicy
{
    /// <summary>广达 `0x0203` 的合法枚举：1=混合输出 / 2=独显直连 / 3=集显输出。</summary>
    public static readonly int[] AllModes = [1, 2, 3];

    /// <summary>
    /// 界面该画哪几档（升序）。已验证 = 档案声明的；未适配 = 三档全给。两边都摘掉
    /// 备忘里标成 rejected 的档位（目前没有运行时写入方，仅为兼容既有备忘保留）。
    /// <paramref name="hasCommand"/> = 档案有没有声明 0x0203（false ⇒ 一档都不画）。
    /// </summary>
    public static List<int> Drawable(IEnumerable<int> declared, bool verified,
                                     IEnumerable<int>? rejected = null, bool hasCommand = true)
    {
        // ⚠️ 机型档案没声明 `ec.cmd.gfx`（caps.gfx_switch=false）⇒ 一档都不摆。
        //    未适配机型"三档全给"的前提是这台机器确实有 0x0203 这条命令，
        //    不能把"没有命令"误当成"命令存在、只是不知道有哪些档"。
        if (!hasCommand) return [];
        var rej = Clean(rejected);
        var modes = verified ? Clean(declared) : [.. AllModes];
        modes.RemoveAll(rej.Contains);
        return modes;
    }

    /// <summary>
    /// 后端放行哪些档位：档案声明的 ∪ 备忘记过接受的 ∪ （未适配机型的三档），再摘掉 rejected。
    /// rejected 优先级最高 —— 备忘明确标过不存在，就不该再放行一次。
    /// <paramref name="hasCommand"/> 为 false 时一档都不放行（这台没有 0x0203）。
    /// </summary>
    public static List<int> Writable(IEnumerable<int> declared, bool verified,
                                     IEnumerable<int>? accepted = null, IEnumerable<int>? rejected = null,
                                     bool hasCommand = true)
    {
        if (!hasCommand) return [];
        var rej = Clean(rejected);
        var modes = Clean(declared);
        foreach (var m in Clean(accepted)) if (!modes.Contains(m)) modes.Add(m);
        if (!verified) foreach (var m in AllModes) if (!modes.Contains(m)) modes.Add(m);
        modes.Sort();
        modes.RemoveAll(rej.Contains);
        return modes;
    }

    /// <summary>
    /// 这一档写之前要不要用户显式勾选确认。
    /// 已验证机型不问（档案就是证据）；未适配机型**三档一律要勾**，勾过一次、
    /// 写成功后按机器记进备忘（<see cref="GfxModeMemo.Acknowledge"/>），之后不再问 ——
    /// 用户认的是"这台机器的风险"，不是"某一个档位"。
    /// </summary>
    public static bool NeedsCheck(bool verified, bool acknowledged) => !verified && !acknowledged;

    /// <summary>档位是否算「已验证」（界面上要打角标：已验证的档位不标，剩下的标「未验证」）。</summary>
    public static bool IsProven(IEnumerable<int> declared, bool verified, int mode,
                                IEnumerable<int>? accepted = null)
        => verified ? Clean(declared).Contains(mode) : Clean(accepted).Contains(mode);

    private static List<int> Clean(IEnumerable<int>? modes)
    {
        if (modes is null) return [];
        var list = new List<int>();
        foreach (var m in modes)
            if (m is >= 1 and <= 3 && !list.Contains(m)) list.Add(m);
        list.Sort();
        return list;
    }
}
