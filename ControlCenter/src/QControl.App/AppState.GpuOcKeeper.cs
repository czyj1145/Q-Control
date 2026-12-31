namespace QControl.App;

/// <summary>
/// AppState 分片：**显卡超频的持续看护**（2026-12-03）。
///
/// 为什么光有开机 / 唤醒重放不够：NVML 的时钟偏移是驱动运行时状态，**不只在重启时归零** ——
/// 驱动重置（TDR 恢复）、切换显卡模式、dGPU 从深度省电态回来，都可能把它清掉。
/// 原来的做法是"开机第 8 / 20 秒各写一次，成功就收工"，之后哪怕驱动把值清了也不会再补。
/// 用户体感就是"重启后超频没了 / 过一会儿自己掉了"。
///
/// 这一层等价于 MSI Afterburner 除了"开机应用 profile"之外的那半件事：**在后台一直盯着，
/// 掉了就补**。它不改变任何语义 —— 只有用户显式打开「重启后自动应用」且记了非零值时才跑，
/// 关着时一个字节都不碰驱动。
///
/// 三条约束：
///   ① 只在服务路径启动（截图 / 自检实例不参与，否则会和常驻实例抢着写）；
///   ② 第一拍推迟到开机重放（8s / 20s）之后，避免两边同时写；
///   ③ 幂等走 <see cref="GpuOcReplay.Plan"/>：驱动里已经是这组值就一个字节都不写。
/// </summary>
public sealed partial class AppState
{
    /// <summary>看护线程只起一次（UI 反复开也不重复起）。</summary>
    private int _gpuOcKeeperStarted;

    /// <summary>看护间隔：一分钟一次。重启 / 唤醒那两枪负责"立刻"，这一层负责"掉了再补"。</summary>
    private const int GpuOcKeeperIntervalMs = 60_000;

    /// <summary>启动看护（`Program.Main` 的服务启动路径调用一次）。</summary>
    public void StartGpuOcKeeper()
    {
        if (Interlocked.Exchange(ref _gpuOcKeeperStarted, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                // 让开机重放先把第一枪打完（8s / 20s），别和它抢同一个驱动句柄
                await Task.Delay(45_000).ConfigureAwait(false);

                while (_running)
                {
                    try
                    {
                        var cfg = GpuOcAutoPref;
                        // ⚠️ 熄屏 / 电池不摸 NVML：哪怕只是"读一下当前时钟"，也会把已经进
                        //    RTD3 深度省电的 dGPU 拉起来 —— 现代待机与电池续航最伤的就是这个。
                        //    偏移真掉了也不急：回到亮屏供电后的第一拍（≤60s）就会补上，
                        //    "立刻"那两枪仍由开机 / 唤醒重放负责。
                        if (cfg.Enabled && !cfg.IsNoop
                            && QControl.Hal.Sys.DisplayState.IsOn is not false
                            && !_onBattery)
                            ReplayGpuOc("看护", quiet: true);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine(Loc.T("[gpu-oc] 看护异常（下次再试）：") + e.Message);
                    }

                    await Task.Delay(GpuOcKeeperIntervalMs).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(Loc.T("[gpu-oc] 看护线程退出：") + e.Message);
            }
        });
    }
}
