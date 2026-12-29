using QControl.Core.Devices;
using QControl.Core.Ec;

namespace QControl.Hal.Wmi;

/// <summary>
/// EC 传输层抽象：生产实现是 <see cref="GmWmi"/>（WMI ACPI 通道），测试可用假实现
/// 验证 <see cref="Ec.EcHal"/> 的门禁、参数钳制与读写流程，不触碰真实硬件。
/// </summary>
public interface IEcTransport : IDisposable
{
    EcSpec Spec { get; }
    string? ChannelReason { get; }
    double DefaultGap { get; set; }
    double ReadGap { get; set; }
    double BurstGap { get; set; }
    EcBreaker Breaker { get; }
    string? LastError { get; }
    EcStats Stats { get; }
    EcLinkState BreakerState();
    (bool Ok, string? Detail) Available();
    byte[] Exchange(byte[] request, ushort group, ushort sub, bool verifyEcho,
        double? gap = null, int? attempts = null, bool isWrite = false, bool escape = false);
    IDisposable WriteBurst(double gap);
    byte[] PeekBuffer();
}
