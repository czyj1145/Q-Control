namespace QControl.Core.Ec;

/// <summary>
/// ACPI WR_EC only. One explicit one-byte transaction: no retry, no fallback to
/// another port, and no draining of another client's output buffer.
/// </summary>
public sealed class EcRamWriter(Func<byte> status, Action beginWrite, Action<byte> sendData,
                                 Func<long> milliseconds)
{
    private const byte Obf = 1, Ibf = 2, BurstOrEvent = 0x70, CmdWriteEc = 0x81;
    private const int TimeoutMs = 20;

    public void WriteByte(byte address, byte value)
    {
        var s = status();
        if ((s & (Obf | Ibf | BurstOrEvent)) != 0)
            throw new IOException($"EC 忙或有待处理事件（0x{s:X2}），未发送写命令（地址 0x{address:X2}）。");
        beginWrite();
        Wait(nameof(beginWrite));
        sendData(address);
        Wait("address");
        sendData(value);
        Wait("value");

        void Wait(string stage)
        {
            var start = milliseconds();
            while (true)
            {
                var current = status();
                if ((current & (Obf | BurstOrEvent)) != 0)
                    throw new IOException($"EC 事务异常（0x{current:X2}，{stage}，地址 0x{address:X2}），停止写入，不重试。");
                if ((current & Ibf) == 0) return;
                var elapsed = milliseconds() - start;
                if (elapsed >= TimeoutMs)
                    throw new TimeoutException($"EC 写入超时（{stage}，地址 0x{address:X2}，"
                        + $"状态 0x{current:X2}，阶段等待 {elapsed} ms），停止写入，不重试。");
                Thread.SpinWait(32);
            }
        }
    }

}
