namespace QControl.Core.Power;

/// <summary>Write path selected only by an exact, calibrated AMD platform identity.</summary>
public enum AmdPowerWritePath { None, Ec, Smu }

public sealed record AmdPowerDeviceProfile(string Cpu, string BoardManufacturer, string BoardProduct,
                                           string BiosVersion, AmdPowerWritePath WritePath)
{
    // Experimental: this is the only physical machine validated so far.
    // Add a profile only after collecting and validating that exact platform's protocol.
    private static readonly AmdPowerDeviceProfile[] Profiles =
    [
        new("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP118", AmdPowerWritePath.Ec)
    ];

    public static AmdPowerDeviceProfile? Select(string? cpu, string? boardManufacturer,
                                                 string? boardProduct, string? biosVersion)
        => Profiles.FirstOrDefault(p =>
            cpu?.Contains(p.Cpu, StringComparison.OrdinalIgnoreCase) == true
            && string.Equals(boardManufacturer?.Trim(), p.BoardManufacturer, StringComparison.OrdinalIgnoreCase)
            && string.Equals(boardProduct?.Trim(), p.BoardProduct, StringComparison.OrdinalIgnoreCase)
            && string.Equals(biosVersion?.Trim(), p.BiosVersion, StringComparison.OrdinalIgnoreCase));
}
