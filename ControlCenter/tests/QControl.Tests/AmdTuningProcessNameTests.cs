using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// AMD 外部调校工具进程名判定：会改写 CPU 功耗限值的程序算"在跑"，
/// 常驻服务 / 驱动进程与无关进程不算。
/// </summary>
public class AmdTuningProcessNameTests
{
    [Theory]
    [InlineData("RyzenMaster.exe", "Ryzen Master")]
    [InlineData("AMD Ryzen Master.exe", "Ryzen Master")]
    [InlineData("ryzenadj.exe", "RyzenAdj")]
    [InlineData("RyzenAdj_win64.exe", "RyzenAdj")]
    [InlineData("UXTU.exe", "UXTU")]
    [InlineData("GHelper.exe", "G-Helper")]
    [InlineData("G-Helper.exe", "G-Helper")]
    public void 已知调校工具算在跑(string name, string tool)
        => Assert.Equal(tool, AmdTuningProcessName.ToolName(name));

    [Theory]
    [InlineData("AMDRyzenMasterService.exe")]
    [InlineData("RyzenMasterDriver.exe")]
    [InlineData("GHelperService.exe")]
    [InlineData("ThrottleStop.exe")]
    [InlineData("XTU.exe")]
    [InlineData("QControl.exe")]
    [InlineData("HWiNFO64.exe")]
    [InlineData("LogHelper.exe")]
    [InlineData("DebugHelper.exe")]
    [InlineData("TagHelper.exe")]
    [InlineData("LuxTuner.exe")]
    [InlineData("FluxTuner.exe")]
    [InlineData("MyRyzenMasterNotes.exe")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void 服务驱动与无关进程不算(string? name)
        => Assert.Null(AmdTuningProcessName.ToolName(name));
}
