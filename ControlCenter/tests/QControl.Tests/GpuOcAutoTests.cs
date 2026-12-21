using System.Text.Json.Nodes;
using QControl.Core.Display;

namespace QControl.Tests;

/// <summary>
/// 显卡超频的跨重启记忆（`presets.gpu_oc`）与重放决策。
///
/// 为什么单独测：这条路径**开机自动写 GPU 硬件**，判错一次就是"默认态偷偷动了机器"。
/// 三个必须钉死的事实：① 缺键 / 手改坏 = 关闭；② 越界值回到边界内；③ 没开、0/0、
/// 显卡读不到、已经是该值 —— 四种情况都**不许写**。
/// </summary>
public class GpuOcAutoTests
{
    private static JsonObject Presets(string? json)
        => json is null ? new JsonObject() : (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void 缺节等于关闭()
    {
        var cfg = GpuOcAuto.Read(Presets(null));
        Assert.False(cfg.Enabled);
        Assert.True(cfg.IsNoop);
    }

    [Fact]
    public void 只有core没有enabled也算关闭()
    {
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"core":150,"mem":300}}"""));
        Assert.False(cfg.Enabled);
        Assert.Equal(150, cfg.Core);
        Assert.Equal(300, cfg.Mem);
    }

    [Fact]
    public void 读到完整配置()
    {
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"enabled":true,"core":150,"mem":400}}"""));
        Assert.True(cfg.Enabled);
        Assert.Equal(150, cfg.Core);
        Assert.Equal(400, cfg.Mem);
        Assert.False(cfg.IsNoop);
    }

    [Theory]
    [InlineData(9999, 9999, 1000, 3000)]      // 超过上限：钳回边界
    [InlineData(-9999, -9999, -1000, -1000)]  // 低于下限
    public void 越界值钳到边界(int core, int mem, int wantCore, int wantMem)
    {
        var json = "{\"gpu_oc\":{\"enabled\":true,\"core\":" + core
                   + ",\"mem\":" + mem + "}}";
        var cfg = GpuOcAuto.Read(Presets(json));
        Assert.Equal(wantCore, cfg.Core);
        Assert.Equal(wantMem, cfg.Mem);
    }

    [Fact]
    public void 天文数字先钳后转_不会变成下限的大幅降压()
    {
        // 1e300 能过有限性检查；旧写法先 (int) 会溢出成 int.MinValue，再钳到 -1000 / -1000。
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"enabled":true,"core":1e300,"mem":1e300}}"""));

        Assert.Equal(1000, cfg.Core);
        Assert.Equal(3000, cfg.Mem);
    }

    [Fact]
    public void 类型不对当零不抛()
    {
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"enabled":"yes","core":"abc","mem":null}}"""));
        // "yes" 不是 truthy 的写法（只认 true/1）—— 手改出来的值按"没开启"处理
        Assert.False(cfg.Enabled);
        Assert.Equal(0, cfg.Core);
        Assert.Equal(0, cfg.Mem);
    }

    [Fact]
    public void 字符串true也算开启()
    {
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"enabled":"true","core":50,"mem":100}}"""));
        Assert.True(cfg.Enabled);
    }

    // ---------------------------------------------------------------- 最后生效值

    [Fact]
    public void 最后一次写成功的值单独记()
    {
        var cfg = GpuOcAuto.Read(Presets(
            """{"gpu_oc":{"enabled":true,"core":0,"mem":0,"last_core":150,"last_mem":400}}"""));
        Assert.True(cfg.Enabled);
        Assert.True(cfg.IsNoop);          // 目标是空的（刚重启还没重放）
        Assert.True(cfg.HasLast);         // 但记得上次真正写进去的是什么
        Assert.Equal(150, cfg.LastCore);
        Assert.Equal(400, cfg.LastMem);
    }

    [Fact]
    public void 老配置没有last时退回core和mem()
    {
        var cfg = GpuOcAuto.Read(Presets("""{"gpu_oc":{"enabled":true,"core":150,"mem":400}}"""));
        Assert.Equal(150, cfg.LastCore);
        Assert.Equal(400, cfg.LastMem);
    }

    [Fact]
    public void last越界同样钳回边界()
    {
        var cfg = GpuOcAuto.Read(Presets(
            """{"gpu_oc":{"enabled":true,"core":100,"mem":200,"last_core":99999,"last_mem":-99999}}"""));
        Assert.Equal(1000, cfg.LastCore);
        Assert.Equal(-1000, cfg.LastMem);
    }

    // ---------------------------------------------------------------- 重放决策

    private static readonly GpuOcAuto On = new(true, 150, 400);

    [Fact]
    public void 没开启就不写()
    {
        var p = GpuOcReplay.Plan(new GpuOcAuto(false, 150, 400), gpuAvailable: true, 0, 0);
        Assert.False(p.Write);
        Assert.Contains("没有开启", p.Why);
    }

    [Fact]
    public void 记住的是零就不写()
    {
        var p = GpuOcReplay.Plan(new GpuOcAuto(true, 0, 0), gpuAvailable: true, 0, 0);
        Assert.False(p.Write);
        Assert.Contains("0 / 0", p.Why);
    }

    [Fact]
    public void 显卡读不到就不写()
    {
        var p = GpuOcReplay.Plan(On, gpuAvailable: false, null, null);
        Assert.False(p.Write);
        Assert.Contains("读不到", p.Why);
    }

    [Fact]
    public void 已经是该值就不写_幂等()
    {
        var p = GpuOcReplay.Plan(On, gpuAvailable: true, 150, 400);
        Assert.False(p.Write);
        Assert.Contains("已经是", p.Why);
    }

    [Fact]
    public void 重启后归零_照写()
    {
        var p = GpuOcReplay.Plan(On, gpuAvailable: true, 0, 0);
        Assert.True(p.Write);
        Assert.Equal(150, p.Core);
        Assert.Equal(400, p.Mem);
        Assert.Contains("+150", p.Why);
        Assert.Contains("+400", p.Why);
    }

    [Fact]
    public void 只读到一个域时保守照写()
    {
        // 显存读不到（liveMem = null）：不能因为"核心已经等于目标"就跳过整次重放
        var p = GpuOcReplay.Plan(On, gpuAvailable: true, 150, null);
        Assert.True(p.Write);
    }

    [Fact]
    public void 负偏移的文案不带正号()
    {
        var p = GpuOcReplay.Plan(new GpuOcAuto(true, -100, -200), gpuAvailable: true, 0, 0);
        Assert.True(p.Write);
        Assert.Contains("-100", p.Why);
        Assert.DoesNotContain("+-", p.Why);
    }
}
