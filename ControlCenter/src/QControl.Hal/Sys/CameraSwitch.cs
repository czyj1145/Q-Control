using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Hal.Sys;

/// <summary>
/// 摄像头开关：把摄像头设备**启用 / 禁用**（原厂 `MyGPUFunc.SwitchDevice` + `DisableHardware` 的同一套做法）。
///
/// <para>
/// 为什么是禁用设备而不是"遮挡画面"：这是原厂那套的实现 —— 设备从系统里消失后，
/// 任何程序都打不开，物理上等于拔了。恢复只能由我们再启用，或者设备管理器里手动开。
/// </para>
///
/// <para>
/// 识别规则（原厂 `Camera.ini` 的 HWID 表）：`USB\VID_0408&PID_2094 / 209D / 50D1`，
/// 再并上 `Class == Camera` 的设备 —— 只看 VID 会漏掉换了模组的同模具机，
/// 只看类名又可能收进虚拟摄像头，两条并集更稳。
/// </para>
///
/// <para>
/// ⚠️ 需要管理员。⚠️ 禁用后设备**不在"在位"列表里**，所以启用时必须不带 `DIGCF_PRESENT` 重新枚举。
/// </para>
/// </summary>
public static class CameraSwitch
{
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_ALLCLASSES = 0x04;

    private const uint DIF_PROPERTYCHANGE = 0x12;
    private const uint DICS_ENABLE = 0x01;
    private const uint DICS_DISABLE = 0x02;
    private const uint DICS_FLAG_GLOBAL = 0x01;

    private const uint SPDRP_HARDWAREID = 0x01;
    private const uint SPDRP_CLASS = 0x07;
    private const uint SPDRP_FRIENDLYNAME = 0x0C;

    /// <summary>原厂 `Camera.ini` 里的三个模组（VID 都是 0408）。</summary>
    private static readonly string[] KnownPids = ["PID_2094", "PID_209D", "PID_50D1"];

    /// <summary>
    /// 现在影不影响使用：一台"未禁用"的摄像头都算开。
    ///
    /// ⚠️ 不能用"枚举里有它"来判：`DIGCF_PRESENT` **包含被禁用的设备**（只是 problem 码变成
    /// `CM_PROB_DISABLED`），所以必须读设备节点状态，否则禁用后状态永远显示"开着"。
    ///
    /// <c>found</c> = 这台机器上认到的摄像头节点总数（**含被禁用的**），
    /// 用来区分"关掉了"和"根本没有摄像头"——只看 `devices` 的话两者都是空数组，
    /// 界面就会在没有摄像头的机器上摆一个永远打不开的开关。
    /// </summary>
    public static JsonObject State()
    {
        var set = Open(present: true);
        if (set == IntPtr.Zero)
            return new JsonObject { ["ok"] = false, ["on"] = false, ["found"] = 0, ["devices"] = new JsonArray(), ["error"] = LastWin32() };

        try
        {
            var all = Enumerate(set);
            var names = new List<string>();
            foreach (var d in all)
            {
                if (IsDisabled(d.DevInst)) continue;
                var data = d;
                names.Add(RegProp(set, ref data, SPDRP_FRIENDLYNAME) ?? "摄像头");
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["on"] = names.Count > 0,
                ["found"] = all.Length,
                ["devices"] = ToArray(names),
            };
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    /// <summary>
    /// 开 / 关。返回 `{ok, on, changed, devices, error?}`。
    /// `changed` = 这次真的动了几个设备（本来就是目标状态时是 0，属幂等，不是失败）。
    ///
    /// ⚠️ 每动一个设备就**重新枚举一遍**：设备状态一变，旧设备信息集里的 handle 就过期
    ///    （实测第二次 `CallClassInstaller` 回 `0xe000020b` = 设备实例不存在）。
    /// </summary>
    public static JsonObject Set(bool on)
    {
        lock (ChangeGate) return Change(on);
    }

    private static readonly object ChangeGate = new();
    private static int _revision;
    public static int Revision => Volatile.Read(ref _revision);

    // Fn 按键与界面共用同一把锁。固件的相机位只用于识别按键，
    // 用户在 Windows 中禁用设备并不会改变那个位。
    public static JsonObject Toggle()
    {
        lock (ChangeGate)
        {
            var before = State();
            if (before["ok"]?.GetValue<bool>() != true || before["found"]?.GetValue<int>() is not > 0)
            {
                before["ok"] = false;
                before["error"] ??= "未检测到摄像头";
                return before;
            }
            return Change(!before["on"]!.GetValue<bool>());
        }
    }

    private static JsonObject Change(bool on)
    {
        try { return SetCore(on); }
        finally { Interlocked.Increment(ref _revision); }
    }

    private static JsonObject SetCore(bool on)
    {
        var changed = 0;
        var failed = new List<string>();

        for (var guard = 0; guard < 8; guard++)
        {
            var set = Open(present: !on);        // 开 → 找"不在位"的；关 → 找"在位"的
            if (set == IntPtr.Zero)
            {
                failed.Add("枚举设备失败：" + LastWin32());
                break;
            }

            try
            {
                // 目标 = 现在状态与 on 相反的设备（禁用的设备也还在 present 列表里，靠状态位筛）
                var target = Enumerate(set).FirstOrDefault(d => IsDisabled(d.DevInst) == on);
                if (target.cbSize == 0) break;                  // 没有可动的了
                var (ok, err) = ChangeState(set, ref target, on);
                if (!ok) { failed.Add(err); break; }
                changed++;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        var after = State();
        var isOn = after["on"]?.GetValue<bool>() == true;
        var found = after["found"]?.GetValue<int>() ?? 0;
        // 想开却一个设备都没有：这不是"幂等成功"，而是这次什么都没做到。
        // 以前 ok 只看 failed.Count，error 里写了"没有找到摄像头设备"却仍回 ok:true，
        // 调用方（FN 键 OSD / POST /api/camera）只判 ok ⇒ 误报"已开启"。
        // 现在按 found（含被禁用的节点）判：一台都认不到才算"没有摄像头"，
        // 认到了却没开成属于另一种失败，得说另一种话。
        var noDevice = found == 0;
        // 回读必须和**目标状态**比，不能只判"想开却没开成"：
        // 以前 on=false（关）这一侧没有任何判据，8 轮耗尽或禁用静默无效时
        // failed 为空、isOn 仍为 true ⇒ ok:true，OSD 报"已关闭"而摄像头还活着。
        // 这是隐私相关的假报，比"多报一次失败"严重得多。
        var notAsWanted = isOn != on;
        return new JsonObject
        {
            ["ok"] = failed.Count == 0 && !noDevice && !notAsWanted,
            ["on"] = isOn,
            ["found"] = found,
            ["changed"] = changed,
            ["devices"] = after["devices"]?.DeepClone(),
            ["error"] = failed.Count > 0
                ? string.Join("；", failed.Take(3))
                : (noDevice ? "没有找到摄像头设备"
                            : (notAsWanted
                                ? (on ? "设备认到了，但没能启用（可能需要管理员权限）"
                                      : "设备还在位，禁用没生效（可能需要管理员权限）")
                                : null)),
        };
    }

    // ================================================================ 枚举

    private static IntPtr Open(bool present)
    {
        var empty = Guid.Empty;
        var flags = DIGCF_ALLCLASSES | (present ? DIGCF_PRESENT : 0);
        var set = SetupDiGetClassDevsW(ref empty, null, IntPtr.Zero, flags);
        return set == new IntPtr(-1) ? IntPtr.Zero : set;
    }

    /// <summary>
    /// 取出摄像头设备。**类优先**：`Class == Camera` 是真正的成像设备；
    /// 只有一台都找不到时才退回硬件 ID（`VID_0408` + 已知 PID）——
    /// 因为同一个模组还有父节点 `USB Composite Device`（类 = USB），
    /// 先按 ID 匹配会把它也一起禁用（实测会留下一个"USB"残留，状态判断就不准了）。
    /// </summary>
    private static SP_DEVINFO_DATA[] Enumerate(IntPtr set)
    {
        var byClass = new List<SP_DEVINFO_DATA>();
        var byId = new List<SP_DEVINFO_DATA>();

        for (uint i = 0; ; i++)
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiEnumDeviceInfo(set, i, ref data)) break;

            var cls = RegProp(set, ref data, SPDRP_CLASS);
            if (string.Equals(cls, "Camera", StringComparison.OrdinalIgnoreCase))
            {
                byClass.Add(data);
                continue;
            }

            var hwid = RegProp(set, ref data, SPDRP_HARDWAREID);
            if (hwid is not null)
            {
                var upper = hwid.ToUpperInvariant();
                if (upper.Contains("VID_0408") && KnownPids.Any(upper.Contains)) byId.Add(data);
            }
        }

        return (byClass.Count > 0 ? byClass : byId).ToArray();
    }

    /// <summary>设备节点是不是"被禁用"（`CM_PROB_DISABLED = 22`）。</summary>
    private static bool IsDisabled(uint devInst)
    {
        if (CM_Get_DevNode_Status(out var status, out var problem, devInst, 0) != 0) return false;
        const uint DnHasProblem = 0x00000400;
        const uint CmProbDisabled = 22;
        return (status & DnHasProblem) != 0 && problem == CmProbDisabled;
    }

    private static (bool Ok, string Error) ChangeState(IntPtr set, ref SP_DEVINFO_DATA data, bool on)
    {
        var p = new SP_PROPCHANGE_PARAMS
        {
            ClassInstallHeader = new SP_CLASSINSTALL_HEADER
            {
                cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                InstallFunction = DIF_PROPERTYCHANGE,
            },
            StateChange = on ? DICS_ENABLE : DICS_DISABLE,
            Scope = DICS_FLAG_GLOBAL,
            HwProfile = 0,
        };

        if (!SetupDiSetClassInstallParamsW(set, ref data, ref p, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
            return (false, "SetClassInstallParams：" + LastWin32());
        if (!SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, set, ref data))
            return (false, "CallClassInstaller：" + LastWin32());
        return (true, "");
    }

    // ================================================================ 属性

    /// <summary>读 REG_SZ / REG_MULTI_SZ 属性；多字符串用 '\0' 拼成一串（供 Contains 匹配）。</summary>
    private static string? RegProp(IntPtr set, ref SP_DEVINFO_DATA data, uint prop)
    {
        var size = 4096u;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, prop, out _, buf, size, ref size))
                return null;
            // 返回的 size 是字节数（含结尾 '\0'），按字符数取
            var chars = (int)(size / 2);
            var s = Marshal.PtrToStringUni(buf, chars) ?? "";
            return s.Replace('\0', '|').Trim('|');
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static JsonArray ToArray(IEnumerable<string> names)
    {
        var arr = new JsonArray();
        foreach (var n in names) arr.Add(JsonValue.Create(n));
        return arr;
    }

    private static string LastWin32()
    {
        var code = Marshal.GetLastWin32Error();
        return code == 0 ? "未知错误" : new Win32Exception(code).Message + $"（{code}）";
    }

    // ================================================================ Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator,
                                                      IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
        uint property, out uint regType, IntPtr buffer, uint size, ref uint required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParamsW(IntPtr set, ref SP_DEVINFO_DATA data,
        ref SP_PROPCHANGE_PARAMS p, uint size);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set,
                                                         ref SP_DEVINFO_DATA data);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem,
                                                    uint devInst, uint flags);
}
