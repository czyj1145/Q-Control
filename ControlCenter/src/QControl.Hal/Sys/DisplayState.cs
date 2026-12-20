using System.Runtime.InteropServices;
using QControl.Core.Localization;

namespace QControl.Hal.Sys;

/// <summary>
/// 内建屏（控制台显示）当前是亮着还是关着。订阅 `GUID_CONSOLE_DISPLAY_STATE` 电源事件：
/// 注册时系统立刻回报一次当前值，之后每次熄屏 / 亮屏 / 变暗各回调一次；这里只把它缓存成一个 int。
///
/// 为什么需要它（2026-12-15 反馈「闲置一会儿键盘灯暗掉之后再也不亮，只有重启程序才好」）：
/// 熄屏 / 锁屏 / 睡眠之后 EC 会把 `0x0100` 的键盘亮度重置成 0。背光跟随只认「相对上一拍变了」
/// 就是用户按了 FN 亮度键 —— 不区分「用户按的」与「系统把屏关了 EC 顺手清零的」，
/// 于是把 EC 的 0 记成"用户关灯"，亮度自愈从此不敢补，`state\backlight.json` 也被写成 0，
/// 下次启动直接按"上次关着灯"跳过。要知道那一刻屏幕是不是关着，就得靠这条系统通知。
///
/// 三条边界（与 <see cref="LidSwitch"/> 同一套规矩）：
///   ① 回调在**系统线程**上：只做一次 `Interlocked.Exchange`，绝不碰 UI、不阻塞、不抛；
///   ② 注册失败或系统不报这个事件 ⇒ <see cref="IsOn"/> 一直是 null，调用方当"不知道"处理
///      （按屏幕亮着算，不抑制用户操作）—— 拿不准就别装作知道；
///   ③ 委托必须自己保引用，否则 GC 之后系统会回调到野指针。
/// </summary>
public static class DisplayState
{
    /// <summary>`GUID_CONSOLE_DISPLAY_STATE`：Data = 0 关 / 1 亮 / 2 变暗（变暗仍算亮着）。</summary>
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    /// <summary>`DEVICE_NOTIFY_CALLBACK`：用回调（而不是窗口 / 服务句柄）收通知。</summary>
    private const uint DeviceNotifyCallback = 2;

    /// <summary>`PBT_POWERSETTINGCHANGE`。</summary>
    private const int PbtPowerSettingChange = 0x8013;

    /// <summary>`POWERBROADCAST_SETTING` 里 Data 的偏移：GUID(16) + DataLength(4)。</summary>
    private const int DataOffset = 20;

    private static readonly object Gate = new();

    // ⚠️ 静态字段持有委托：不保引用的话 GC 一收，系统回调就是野指针。
    private static DisplayNotifyCallback? _callback;

    private static bool _subscribed;

    /// <summary>-1 = 还不知道 / 0 = 关着 / 1 = 亮着（含变暗）。</summary>
    private static int _state = -1;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DisplayNotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid, uint flags, ref NotifyParameters recipient, out IntPtr handle);

    /// <summary>
    /// 屏幕是否亮着。**null = 不知道**（没订阅成功 / 这台机器不报这个事件），
    /// 调用方不要把它当 false。
    /// </summary>
    public static bool? IsOn => _state switch
    {
        1 => true,
        0 => false,
        _ => null,
    };

    /// <summary>
    /// 订阅一次（幂等）。⚠️ 注册调用本身就会同步回调一次当前状态，
    /// 所以 `_subscribed` 必须**先置位**再注册，否则那次回调会看到"还没订阅"。
    /// </summary>
    public static void EnsureSubscribed()
    {
        if (_subscribed) return;

        lock (Gate)
        {
            if (_subscribed) return;
            _subscribed = true;

            try
            {
                _callback = OnNotify;
                var parameters = new NotifyParameters
                {
                    Callback = Marshal.GetFunctionPointerForDelegate(_callback),
                    Context = IntPtr.Zero,
                };

                // ⚠️ 不能直接 `ref` 静态只读字段（CS0199），先抄一份到局部
                var guid = ConsoleDisplayState;
                var rc = PowerSettingRegisterNotification(
                    ref guid, DeviceNotifyCallback, ref parameters, out _);

                if (rc != 0)
                    Console.WriteLine(Loc.T($"[light] 订阅屏幕开关状态失败（PowerSettingRegisterNotification={rc}）：")
                                      + Loc.T("熄屏时 EC 把亮度清零会被当成用户关灯"));
                else
                    Console.WriteLine(Loc.T("[light] 已订阅屏幕开关状态（熄屏 / 亮屏会实时回报）"));
            }
            catch (Exception e)
            {
                // 老系统没有这个导出 / 权限异常 ⇒ 当"不知道"，按屏幕亮着处理
                Console.WriteLine(Loc.T("[light] 订阅屏幕开关状态异常：") + e.Message);
            }
        }
    }

    /// <summary>⚠️ 系统线程回调：只读两个整数、写一个 int，不做任何会抛的事。</summary>
    private static uint OnNotify(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type != PbtPowerSettingChange || setting == IntPtr.Zero) return 0;
            if (Marshal.ReadInt32(setting, 16) < 4) return 0;          // DataLength（DWORD）

            // Data：0 = 关，1 = 亮，2 = 变暗（变暗仍算亮着，不能抑制用户操作）
            var value = Marshal.ReadInt32(setting, DataOffset);
            Interlocked.Exchange(ref _state, value == 0 ? 0 : 1);
        }
        catch
        {
            // 系统线程上绝不能往外抛
        }
        return 0;
    }
}
