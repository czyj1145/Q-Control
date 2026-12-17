using QControl.Core.Power;

namespace QControl.Tests;

public sealed class AmdPowerDeviceProfileTests
{
    [Fact]
    public void ExactDp118IdentitySelectsEc()
    {
        var profile = AmdPowerDeviceProfile.Select("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP118");
        Assert.NotNull(profile);
        Assert.Equal(AmdPowerWritePath.Ec, profile.WritePath);
    }

    [Theory]
    [InlineData("AMD Ryzen 7 8845HS", "COLORFIRE", "R16 Pro", "DP118")]
    [InlineData("AMD Ryzen 9 9850HX", "COLORFIRE", "R16 Pro", "DP118")]
    [InlineData("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP119")]
    [InlineData("AMD Ryzen 7 8745HX", "Other", "R16 Pro", "DP118")]
    [InlineData(null, "COLORFIRE", "R16 Pro", "DP118")]
    public void UnknownIdentityHasNoWritePath(string? cpu, string? maker, string? board, string? bios)
        => Assert.Null(AmdPowerDeviceProfile.Select(cpu, maker, board, bios));
}
