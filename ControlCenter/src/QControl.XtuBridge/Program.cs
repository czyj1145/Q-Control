using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace QControl.XtuBridge
{
    /// <summary>
    /// XTU 调优桥接（net48 常驻进程，被 Q-Control 以管理员子进程方式拉起）。
    ///
    /// **为什么需要这个独立进程**：Intel 的 `IntelOverclockingSDK.dll` 是 .NET Framework 程序集，
    /// 内部走 WCF（`System.ServiceModel 4.0.0.0`）和 `XTU3SERVICE` 通信，.NET 10 加载会直接
    /// `FileNotFoundException`（实测）。所以只能放在 net48 里跑，主程序通过 stdin/stdout 说话。
    ///
    /// **为什么不把 Intel 的 DLL 打进包**：它们是 XTU 安装包的一部分，再分发不合适。
    /// 这里用 `AssemblyResolve` 在运行时从用户机器的 XTU 安装目录加载（`Private=false` 不复制）。
    ///
    /// 协议（一行一条，纯文本，避免额外的 JSON 依赖）：
    /// <code>
    ///   GET              → OK &lt;pl1W&gt; &lt;pl2W&gt; &lt;locked&gt;
    ///   SET &lt;pl1&gt; &lt;pl2&gt;   → OK &lt;pl1W&gt; &lt;pl2W&gt; &lt;locked&gt;   |  ERR &lt;原因&gt;
    ///   PING             → PONG
    ///   QUIT             → BYE
    /// </code>
    /// 启动后第一行固定输出 `READY`（Q-Control 用它判断桥接是否就绪）。
    /// </summary>
    internal static class Program
    {
        // XTU 的旋钮 ID（Intel KnobMetadata，实测于 7.14.2.135）
        private const uint IdPl1 = 48;   // Turbo Boost Power Max
        private const uint IdPl2 = 47;   // Turbo Boost Short Power Max
        private const uint IdLock = 80;  // Overclocking Lock
        // 电压偏移（mV，支持负值 ⇒ 能降压）。⚠️ 没有"核心电压偏移"这一项：
        // 13 代 HX 的 XTU 只暴露 Cache / E-Core Cache / SA 三路，核心电压要走 VF 曲线（且只能加不能减）。
        private const uint IdCacheOffset = 79;    // Processor Cache Voltage Offset
        private const uint IdEcoreOffset = 10003; // E-Core Cache Voltage Offset
        private const uint IdSaOffset = 85;       // System Agent Voltage Offset
        // 大核倍频：XTU 按"同时活跃的核心数"分成 8 档（1C..8C）。
        // ⚠️ 实测这些控件在 BIOS 未放开 OC 时是 `Enabled=False`：Tune 返回 true 但 ProposedValue 不动。
        private static readonly uint[] RatioIds = { 29, 30, 31, 32, 42, 43, 96, 97 };

        private static string _xtuDir;

        private static int Main()
        {
            // ⚠️ 挂 resolve 与"调用 RunBridge"必须在**同一个不碰 Intel 类型的方法**里：
            //    只要 Main 的方法体引用了 SDK 类型，JIT 编译 Main 时就会去加载它，
            //    AssemblyResolve 根本来不及生效（实测过，会直接 FileNotFoundException）。
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            _xtuDir = FindXtuDir();
            if (_xtuDir == null)
            {
                Console.WriteLine("READY NOXTU");
                return 2;
            }
            return RunBridge();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int RunBridge()
        {
            try
            {

                // 这一步首次调用约 2~3 秒（要跟 XTU3SERVICE 建 WCF 连接），所以做成常驻
                Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning =
                    Intel.Overclocking.SDK.Tuning.TuningLibrary.Instance;
                if (!tuning.InitializeCheck())
                {
                    try { tuning.Initialize(); } catch (Exception ex) { Console.WriteLine("READY INITFAIL " + ex.GetType().Name); return 3; }
                }
                if (!tuning.InitializeCheck())
                {
                    Console.WriteLine("READY INITFAIL notavailable");
                    return 3;
                }

                Console.WriteLine("READY OK");
                Console.Out.Flush();

                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;

                    if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("BYE");
                        Console.Out.Flush();
                        return 0;
                    }
                    if (line.Equals("PING", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("PONG");
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.Equals("GET", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(ReadState(tuning));
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.Equals("GETV", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(ReadVoltage(tuning));
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.Equals("GETR", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(ReadRatio(tuning));
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.StartsWith("SETR", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(ApplyRatio(tuning, line));
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.StartsWith("SETV", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(ApplyVoltage(tuning, line));
                        Console.Out.Flush();
                        continue;
                    }
                    if (line.StartsWith("SET", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(Apply(tuning, line));
                        Console.Out.Flush();
                        continue;
                    }

                    Console.WriteLine("ERR unknown-command");
                    Console.Out.Flush();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERR fatal " + ex.GetType().Name + ": " + ex.Message);
                Console.Out.Flush();
                return 1;
            }

            return 0;
        }

        /// <summary>把 Intel 的程序集从 XTU 安装目录拉进来（Client 与 Drivers 都有，优先 Client）。</summary>
        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            if (_xtuDir == null) _xtuDir = FindXtuDir();
            if (_xtuDir == null) return null;

            var simple = new AssemblyName(args.Name).Name + ".dll";
            foreach (var sub in new[] { "Client", "Drivers", "" })
            {
                var p = Path.Combine(_xtuDir, sub, simple);
                if (File.Exists(p))
                {
                    try { return Assembly.LoadFrom(p); } catch { }
                }
            }
            return null;
        }

        private static string FindXtuDir()
        {
            foreach (var p in new[]
            {
                @"C:\Program Files\Intel\Intel(R) Extreme Tuning Utility",
                @"C:\Program Files (x86)\Intel\Intel(R) Extreme Tuning Utility",
            })
            {
                if (File.Exists(Path.Combine(p, "Client", "IntelOverclockingSDK.dll"))) return p;
            }

            // 非默认安装位置：顺注册表找
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Intel\Intel(R) Extreme Tuning Utility"))
                {
                    var dir = k?.GetValue("InstallDir") as string ?? k?.GetValue("Path") as string;
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
            catch { }

            return null;
        }

        private static string ReadState(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning)
        {
            try
            {
                var ctrls = tuning.GetAvailableControls();
                if (ctrls == null || ctrls.Count == 0) ctrls = tuning.RescanAvailableControls();
                if (ctrls == null) return "ERR no-controls";

                decimal pl1 = -1, pl2 = -1;
                var have1 = false;
                var have2 = false;
                var locked = false;

                foreach (var c in ctrls)
                {
                    if (c.Id == IdPl1) { pl1 = (decimal)c.ActiveValue; have1 = true; }
                    else if (c.Id == IdPl2) { pl2 = (decimal)c.ActiveValue; have2 = true; }
                    else if (c.Id == IdLock) { locked = Convert.ToInt32(c.ActiveValue) != 0; }
                }

                if (!have1 || !have2) return "ERR missing-pl";
                return string.Format("OK {0} {1} {2}",
                    (int)Math.Round(pl1), (int)Math.Round(pl2), locked ? 1 : 0);
            }
            catch (Exception ex)
            {
                return "ERR read " + ex.GetType().Name;
            }
        }

        /// <summary>读大核倍频：返回 8 档里的最大值 + 是否可编辑（Enabled）。</summary>
        private static string ReadRatio(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning)
        {
            try
            {
                var ctrls = tuning.GetAvailableControls();
                if (ctrls == null || ctrls.Count == 0) ctrls = tuning.RescanAvailableControls();
                if (ctrls == null) return "ERR no-controls";

                var max = -1;
                var enabled = false;
                var found = 0;
                foreach (var c in ctrls)
                {
                    if (Array.IndexOf(RatioIds, c.Id) < 0) continue;
                    found++;
                    var v = (int)Math.Round(Convert.ToDecimal(c.ActiveValue));
                    if (v > max) max = v;
                    try { if (Convert.ToBoolean(c.Enabled)) enabled = true; } catch { }
                }

                if (found == 0) return "ERR missing-ratio";
                return string.Format("OK {0} {1}", max, enabled ? 1 : 0);
            }
            catch (Exception ex)
            {
                return "ERR readr " + ex.GetType().Name;
            }
        }

        /// <summary>把 8 档统一设成同一个倍频（抹平 Turbo 阶梯 ⇒ 就是"锁全核倍频"）。</summary>
        private static string ApplyRatio(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning, string line)
        {
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return "ERR usage SETR <ratio>";

            int ratio;
            if (!int.TryParse(parts[1], out ratio)) return "ERR bad-number";
            if (ratio < 24 || ratio > 60) return "ERR range";

            try
            {
                var proposals = new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal>();
                foreach (var id in RatioIds)
                    proposals.Add(new Intel.Overclocking.SDK.Tuning.ClientTuningProposal { Id = id, Value = ratio });

                bool reboot;
                var ok = tuning.Tune(proposals, out reboot);
                if (!ok)
                {
                    foreach (var p in proposals)
                    {
                        try { tuning.Tune(new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal> { p }, out reboot); }
                        catch { }
                    }
                }

                // 倍频的 ProposedValue 才是"待生效值"，ActiveValue 要重启后才变 ⇒ 验证用前者
                return ReadRatioPending(tuning, ratio);
            }
            catch (Exception ex)
            {
                return "ERR tuner " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>写后校验：8 档的 ProposedValue 是否都等于目标值。</summary>
        private static string ReadRatioPending(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning, int target)
        {
            try
            {
                var ctrls = tuning.GetAvailableControls();
                if (ctrls == null || ctrls.Count == 0) ctrls = tuning.RescanAvailableControls();
                if (ctrls == null) return "ERR no-controls";

                var max = -1;
                var enabled = false;
                var matched = 0;
                var total = 0;
                foreach (var c in ctrls)
                {
                    if (Array.IndexOf(RatioIds, c.Id) < 0) continue;
                    total++;
                    decimal pv;
                    try { pv = Convert.ToDecimal(c.ProposedValue); } catch { pv = Convert.ToDecimal(c.ActiveValue); }
                    var v = (int)Math.Round(pv);
                    if (v > max) max = v;
                    if (v == target) matched++;
                    try { if (Convert.ToBoolean(c.Enabled)) enabled = true; } catch { }
                }

                if (total == 0) return "ERR missing-ratio";
                // 只有 8 档全部落到目标值才算成功（Enabled=False 时一个都不会变）
                var okFlag = matched == total;
                return string.Format("OK {0} {1} {2}", max, enabled ? 1 : 0, okFlag ? 1 : 0);
            }
            catch (Exception ex)
            {
                return "ERR readrp " + ex.GetType().Name;
            }
        }

        /// <summary>读三路电压偏移（mV）。</summary>
        private static string ReadVoltage(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning)
        {
            try
            {
                var ctrls = tuning.GetAvailableControls();
                if (ctrls == null || ctrls.Count == 0) ctrls = tuning.RescanAvailableControls();
                if (ctrls == null) return "ERR no-controls";

                int cache = 0, ecore = 0, sa = 0;
                var hc = false; var he = false; var hs = false;
                foreach (var c in ctrls)
                {
                    if (c.Id == IdCacheOffset) { cache = (int)Math.Round((decimal)c.ActiveValue); hc = true; }
                    else if (c.Id == IdEcoreOffset) { ecore = (int)Math.Round((decimal)c.ActiveValue); he = true; }
                    else if (c.Id == IdSaOffset) { sa = (int)Math.Round((decimal)c.ActiveValue); hs = true; }
                }
                if (!hc && !he && !hs) return "ERR missing-v";
                return string.Format("OK {0} {1} {2}", cache, ecore, sa);
            }
            catch (Exception ex)
            {
                return "ERR readv " + ex.GetType().Name;
            }
        }

        /// <summary>写 Cache 与 E-Core Cache 两路（同一个 mV 值，跟用户在 XTU 里的习惯一致）。</summary>
        private static string ApplyVoltage(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning, string line)
        {
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return "ERR usage SETV <cacheMv>";

            int mv;
            if (!int.TryParse(parts[1], out mv)) return "ERR bad-number";
            if (mv < -1000 || mv > 0) return "ERR range";   // 只允许降压/归零，避免误加电压

            try
            {
                var proposals = new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal>
                {
                    new Intel.Overclocking.SDK.Tuning.ClientTuningProposal { Id = IdCacheOffset, Value = mv },
                    new Intel.Overclocking.SDK.Tuning.ClientTuningProposal { Id = IdEcoreOffset, Value = mv },
                };

                bool reboot;
                var ok = tuning.Tune(proposals, out reboot);
                if (!ok)
                {
                    foreach (var p in proposals)
                    {
                        try { tuning.Tune(new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal> { p }, out reboot); }
                        catch { }
                    }
                }

                // 同上：Tune 返回 false 不代表没写进去，读回说了算
                return ReadVoltage(tuning);
            }
            catch (Exception ex)
            {
                return "ERR tunev " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static string Apply(Intel.Overclocking.SDK.Tuning.ITuningLibrary tuning, string line)
        {
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3) return "ERR usage SET <pl1> <pl2>";

            decimal v1, v2;
            if (!decimal.TryParse(parts[1], out v1) || !decimal.TryParse(parts[2], out v2))
                return "ERR bad-number";

            try
            {
                var proposals = new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal>
                {
                    new Intel.Overclocking.SDK.Tuning.ClientTuningProposal { Id = IdPl1, Value = v1 },
                    new Intel.Overclocking.SDK.Tuning.ClientTuningProposal { Id = IdPl2, Value = v2 },
                };

                bool reboot;
                var ok = tuning.Tune(proposals, out reboot);
                if (!ok)
                {
                    // 批量被拒时逐条重试：一条失败不该把整批算死
                    foreach (var p in proposals)
                    {
                        try { tuning.Tune(new List<Intel.Overclocking.SDK.Tuning.ClientTuningProposal> { p }, out reboot); }
                        catch { }
                    }
                }

                // ⚠️ 不拿 Tune 的返回值当结论：实测批量部分失败时会返回 false，
                //    但值其实已经写进去了（读回是目标值）。一律以读回为准。
                return ReadState(tuning);
            }
            catch (Exception ex)
            {
                return "ERR tune " + ex.GetType().Name + ": " + ex.Message;
            }
        }
    }
}
