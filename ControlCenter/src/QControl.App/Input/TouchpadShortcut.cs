using System.Runtime.InteropServices;

namespace QControl.App.Input;

/// <summary>Windows 精准触控板的系统组合键 Ctrl + Win + F24。状态由调用者回读确认。</summary>
internal static class TouchpadShortcut
{
    // INPUT 的联合体按 MOUSEINPUT（最大的成员）对齐，在 x86 / x64 分别为 28 / 40 字节。
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Kind;
        public Payload Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Payload
    {
        [FieldOffset(0)] public ushort Key;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(0)] public MouseInput SizeAndAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    internal static bool Send()
    {
        const ushort ctrl = 0x11, win = 0x5B, f24 = 0x87;
        const uint extended = 1, up = 2;
        // 不释放用户正在按的修饰键。
        foreach (var key in new[] { 0x10, ctrl, 0x12, win, 0x5C, f24 })
            if (GetAsyncKeyState(key) < 0) return false;

        static Input Key(ushort key, uint flags = 0) =>
            new() { Kind = 1, Data = new() { Key = key, Flags = flags } };
        Input[] inputs = [Key(ctrl), Key(win,extended), Key(f24), Key(f24,up), Key(win,extended | up), Key(ctrl,up)];
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }
}
