using System.Diagnostics;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// `/selftest`：在临时沙箱里把整套安装流程跑一遍。
///
/// 为什么要它：安装/卸载是"一提权就动系统"的东西，出错往往是静默的（快捷方式少一个、
/// 卸载项少一个值、配置没种进去）。这份自检**不需要管理员**：所有路径都通过
/// `/root=` 重定向到临时目录，注册表只写 HKCU 的一个临时键，跑完自己清干净。
///
/// 唯一拒绝执行的情况：控制中心正在运行 —— 自检不会为了测试去关掉用户正在用的实例。
///
/// 退出码：0 全过 / 1 有失败（失败明细见日志 `%TEMP%\QControl.Setup.selftest.log`）。
/// </summary>
internal static class SelfTest
{
    public static int Run(SetupOptions parsed)
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "qcontrol-selftest-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var options = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + Path.Combine(sandbox, "app")]);
        _ = parsed;   // 命令行参数在这里用不上（沙箱路径是自定的），留着只为签名一致

        var pass = 0;
        var fail = 0;

        void Check(string name, Func<string?> body)
        {
            try
            {
                var problem = body();
                if (problem is null)
                {
                    pass++;
                    Log.Info($"[  OK  ] {name}");
                }
                else
                {
                    fail++;
                    Log.Error($"[ FAIL ] {name} —— {problem}");
                }
            }
            catch (Exception ex)
            {
                fail++;
                Log.Error($"[ FAIL ] {name} —— {ex.GetType().Name}: {ex.Message}");
            }
        }

        void WriteText(string path, string text)
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllText(path, text);
        }

        Log.Info(UiLoc.T("沙箱：") + sandbox);
        Directory.CreateDirectory(sandbox);

        // ---------------------------------------------------------- 载荷
        Check("版本号不是占位值", () => SetupOptions.Version == "0.0.0" ? "还是 0.0.0，VERSION 没被读进来" : null);

        Check("载荷已嵌入", () => Payload.HasPayload ? null
            : "payload.zip 没嵌进来（先跑 src\\pack-release.cmd 生成 dist\\_payload）");

        Check("载荷规模合理", () =>
        {
            var mb = Payload.UncompressedSize() / 1048576d;
            // 框架依赖之后载荷只有 2 MB 上下。这里防的是"打包脚本把运行时又塞回来了"
            // 或者"载荷是空的"这两种量级错误，不是卡某个精确值。
            if (mb <= 0) return "载荷是空的";
            return mb > 40 ? $"解包后有 {mb:F0} MB —— 像是又把运行时打进去了（应为 2 MB 上下）" : null;
        });

        Check("默认配置可解析", () =>
        {
            var text = Payload.ReadModelBytes();
            if (text is null) return "model.json 没嵌进来";

            // net48 没有 System.Text.Json，System.Web.Extensions 又会把 System.Web 拖进
            // XAML 编译器的程序集解析（编译直接失败），所以这里用一个几十行的结构校验：
            // 括号配平 + 字符串闭合。真正要防的是"载荷截断/半截文件"，那正是它能抓到的；
            // 语义解析交给主程序（它读不动会另存 .broken，不会用错数据）。
            var broken = JsonStructureProblem(text);
            if (broken is not null) return "model.json 结构不完整：" + broken;

            foreach (var key in new[] { "presets", "factory_specs" })
                if (!text.Contains("\"" + key + "\"")) return "model.json 缺顶层键 " + key;
            return null;
        });

        // 运行时只报告不判定：开发机装了、用户的干净机器没装，两种都是"正常"。
        Log.Info(DotnetRuntime.IsInstalled
            ? UiLoc.T($"[ INFO ] {DotnetRuntime.StatusLine()}（本机安装时会跳过下载）")
            : UiLoc.T($"[ INFO ] {DotnetRuntime.StatusLine()}（本机装的话会走下载分支）"));
        Log.Info(UiLoc.T("[ INFO ] 运行时的默认安装位置：") + DotnetRuntime.DefaultRoot);

        // ---------------------------------------------------------- 联网（可选）
        // 只有 `/selftest /net` 才跑：它会真的下 55 MB。
        // 为什么要单独验：发行包只有 1 MB，干净机器上"能不能把运行时拉下来"就是命门，
        // 而这段代码在开发机上永远走不到（开发机必然装着 .NET 10）。
        if (parsed.NetworkTests)
        {
            Check("运行时安装包可下载", () =>
            {
                var target = Path.Combine(sandbox, "windowsdesktop-runtime-probe.exe");
                DotnetRuntime.DownloadForTest(target, CancellationToken.None);

                if (!File.Exists(target)) return "下载后没有文件";
                var size = new FileInfo(target).Length;
                if (size < 20L * 1024 * 1024) return $"只有 {size / 1048576d:F1} MB，像是下到了一半或是错误页";

                // 头两个字节必须是 MZ：重定向到登录页/拦截页时长度也可能很大，得看内容
                using (var fs = File.OpenRead(target))
                {
                    if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') return "下下来的不是 PE 文件（被重定向到网页了？）";
                }

                Log.Info(UiLoc.T($"       运行时安装包 {size / 1048576d:F1} MB，PE 头正常"));
                File.Delete(target);
                return null;
            });
        }

        // ---------------------------------------------------------- 快捷方式
        Check("快捷方式可创建", () =>
        {
            var lnk = Path.Combine(sandbox, "shortcut-probe", "probe.lnk");
            Shortcut.Create(lnk, Path.Combine(Environment.SystemDirectory, "notepad.exe"), "",
                            Environment.SystemDirectory, "自检", Environment.SystemDirectory + "\\notepad.exe");
            if (!File.Exists(lnk)) return ".lnk 没生成（IShellLink 互操作有问题）";
            var size = new FileInfo(lnk).Length;
            return size < 200 ? $".lnk 只有 {size} 字节，多半是空壳" : null;
        });

        // ---------------------------------------------------------- 注册表
        Check("注册表可写（HKCU 临时键）", () =>
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\QControl\SelfTest");
            if (key is null) return "建不了临时键";
            key.SetValue("probe", "1");
            var read = key.GetValue("probe") as string;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\QControl", throwOnMissingSubKey: false);
            return read == "1" ? null : "写进去读不出来";
        });

        // ---------------------------------------------------------- 全流程
        // 沙箱里跑：不会去碰真实进程（Installer 里 RootOverride 非空时跳过 StopRunning），
        // 所以即使你此刻正开着控制中心，自检也照跑不误。
        {
            Check("安装全流程", () =>
            {
                // ⚠️ 分两步，别合并：真实升级场景里这个目录**已经是安装目录**（有 QControl.exe），
                //    2026-11-23 加的 EnsureInstallableDir 守卫才认它；直接往空目录里塞一堆
                //    陌生文件再装，会被当成"/dir= 指错了地方"当场拒绝（自检从那天起一直是红的）。
                Installer.Install(options, desktopShortcut: true, progress: null, CancellationToken.None);

                // 安装完成时必须记录程序文件清单
                if (!File.Exists(InstallManifest.PathOf(options.InstallDir)))
                    return "安装完成但没有记录程序文件清单";
                var firstManifest = InstallManifest.Read(options.InstallDir);
                if (firstManifest is null || firstManifest.Count == 0)
                    return "程序文件清单为空或读不回来";
                if (!firstManifest.Contains(SetupOptions.MainExe)) return "程序文件清单里没有主程序";
                if (!firstManifest.Contains(SetupOptions.SetupExeName)) return "程序文件清单里没有卸载程序副本";
                if (!firstManifest.Contains(InstallManifest.FileName)) return "程序文件清单里没有清单自身";

                // 模拟上一版清单里登记过、本版载荷已不再包含的旧文件：
                // 覆盖安装只能清理这些清单里的废弃文件。
                firstManifest.Add("System.Private.CoreLib.dll");
                firstManifest.Add("old-layout/leftover.dll");
                if (!InstallManifest.Write(options.InstallDir, firstManifest))
                    return "写模拟旧清单失败";
                var staleRoot = Path.Combine(options.InstallDir, "System.Private.CoreLib.dll");
                var staleDir = Path.Combine(options.InstallDir, "old-layout");
                File.WriteAllText(staleRoot, "stale");
                Directory.CreateDirectory(staleDir);
                File.WriteAllText(Path.Combine(staleDir, "leftover.dll"), "stale");

                // 首次安装：种子配置必须原样落到 %ProgramData%（默认配置，不是本机采集的档）。
                // 比对的是**字节内容**而不是"文件存在" —— 存在但内容不对，主程序照样用错配置。
                var modelPath = Path.Combine(options.DataDir, "model.json");
                var seedText = Payload.ReadModelBytes();
                if (seedText is null) return "安装包里读不到种子配置";
                if (!File.Exists(modelPath)) return "首次安装没有写入 model.json";
                if (File.ReadAllText(modelPath) != seedText)
                    return "首次安装写入的配置与安装包种子不一致";

                // 覆盖安装的保留契约：先把用户改过的配置放进去，再装一遍。
                // 用一段一眼可辨的标记文本，而不是"默认配置"—— 若被种子覆盖，比对必然失败。
                const string userConfig = "{\"presets\":{\"ui\":{\"theme\":\"user-marker\"}},\"factory_specs\":{},\"saved_at\":0}";
                File.WriteAllText(modelPath, userConfig);

                // 安装目录里的用户数据：model.json、devices\ 本机档案、用户备份、
                // 以及用户自己放在安装目录里的第三方工具，覆盖安装时都必须原样保留。
                WriteText(Path.Combine(options.InstallDir, "model.json"), "user model");
                WriteText(Path.Combine(options.InstallDir, "devices", "my-laptop.json"), "user profile");
                WriteText(Path.Combine(options.InstallDir, "backup", "user-backup.json"), "user backup");
                WriteText(Path.Combine(options.InstallDir, "model.json.bak"), "user model backup");
                var userHwinfo = Path.Combine(options.InstallDir, "HWiNFO");
                Directory.CreateDirectory(userHwinfo);
                File.WriteAllText(Path.Combine(userHwinfo, "HWiNFO64.exe"), "user's own copy");

                var sw = Stopwatch.StartNew();
                Installer.Install(options, desktopShortcut: true, progress: null, CancellationToken.None);
                sw.Stop();
                Log.Info(UiLoc.T($"       安装耗时 {sw.Elapsed.TotalSeconds:F1}s"));

                if (File.Exists(staleRoot))
                    return "上一版清单里的废弃文件没被清掉 —— 覆盖安装后会新旧文件混在一起";
                if (Directory.Exists(staleDir))
                    return "上一版清单废弃文件清掉后的空目录没被收掉";
                if (!File.Exists(Path.Combine(userHwinfo, "HWiNFO64.exe")))
                    return "用户自己放的第三方目录被当成残留删掉了 —— 升级不能动用户数据";
                if (!File.Exists(Path.Combine(options.InstallDir, "model.json"))
                    || File.ReadAllText(Path.Combine(options.InstallDir, "model.json")) != "user model")
                    return "覆盖安装把安装目录里的 model.json 删了或改了";
                if (!File.Exists(Path.Combine(options.InstallDir, "devices", "my-laptop.json"))
                    || File.ReadAllText(Path.Combine(options.InstallDir, "devices", "my-laptop.json")) != "user profile")
                    return "覆盖安装把 devices\\ 本机档案删了或改了";
                if (!File.Exists(Path.Combine(options.InstallDir, "backup", "user-backup.json"))
                    || File.ReadAllText(Path.Combine(options.InstallDir, "backup", "user-backup.json")) != "user backup")
                    return "覆盖安装把用户备份目录删了或改了";
                if (!File.Exists(Path.Combine(options.InstallDir, "model.json.bak"))
                    || File.ReadAllText(Path.Combine(options.InstallDir, "model.json.bak")) != "user model backup")
                    return "覆盖安装把 model.json.bak 删了或改了";
                var afterOverwrite = InstallManifest.Read(options.InstallDir);
                if (afterOverwrite is null) return "覆盖安装后清单丢失";
                if (afterOverwrite.Contains("System.Private.CoreLib.dll")
                    || afterOverwrite.Contains("old-layout/leftover.dll"))
                    return "新清单里仍残留已废弃条目";

                foreach (var exe in new[]
                         {
                             Path.Combine(options.InstallDir, SetupOptions.MainExe),
                             options.InstalledSetupExe,
                         })
                {
                    if (!File.Exists(exe)) return "安装目录里缺 " + Path.GetFileName(exe);
                    if (new FileInfo(exe).Length == 0) return Path.GetFileName(exe) + " 是 0 字节";
                }

                // 全程序只有一个 exe。升级安装后还留着旧 launcher ⇒ 残留清理没生效，
                // 或者载荷里又混进了它。
                if (File.Exists(Path.Combine(options.InstallDir, "QControl.Silent.exe")))
                    return "安装目录里还留着旧的 QControl.Silent.exe（自启会指到它）";

                // ⚠️ 这两条是 2026-10-28「瘦身」的守门员：框架依赖之后安装目录根只该有
                //    十来个文件（自己的 6 个 + System.Management + tests\ 与卸载程序副本）。
                //    如果哪天又冒出上百个运行时 dll，说明有人把 --self-contained 改回来了，
                //    安装体积会一夜回到 138 MB。
                var dlls = Directory.EnumerateFiles(options.InstallDir, "*.dll", SearchOption.TopDirectoryOnly).ToList();
                if (dlls.Count > 10)
                    return $"安装目录根有 {dlls.Count} 个 dll（框架依赖下应 ≤10）—— 是不是又改成自包含发布了？";
                if (!File.Exists(Path.Combine(options.InstallDir, "QControl.deps.json")))
                    return "缺 QControl.deps.json —— 框架依赖的程序靠它找共享框架";

                // 缺了它主程序直接 FATAL 退出（"双击没反应"的老事故）
                if (!File.Exists(Path.Combine(options.InstallDir, "tests", "fixtures", "status.json")))
                    return "缺 tests\\fixtures\\status.json —— 主程序会启动即退出";

                if (!File.Exists(modelPath))
                    return "配置目录里没有种下 model.json（主程序会退成纯桩模式）";
                if (File.ReadAllText(modelPath) != userConfig)
                    return "覆盖安装覆盖了用户配置 —— %ProgramData% 下的 model.json 必须保留";

                foreach (var lnk in new[]
                         {
                             Path.Combine(options.ProgramMenuDir, SetupOptions.ShortcutName + ".lnk"),
                             Path.Combine(options.ProgramMenuDir, SetupOptions.UninstallLinkName + ".lnk"),
                             Path.Combine(options.DesktopDir, SetupOptions.ShortcutName + ".lnk"),
                         })
                    if (!File.Exists(lnk)) return "快捷方式缺失：" + lnk;

                using var key = options.UninstallRootKey.OpenSubKey(options.UninstallKeyPath);
                if (key is null) return "卸载项没写进注册表";

                var name = key.GetValue("DisplayName") as string;
                if (name != SetupOptions.ProductName) return $"DisplayName 不对：{name}";

                var uninstall = key.GetValue("UninstallString") as string ?? "";
                if (!uninstall.Contains(SetupOptions.SetupExeName) || !uninstall.StartsWith("\"", StringComparison.Ordinal))
                    return "UninstallString 没指向安装目录里的卸载程序（或没加引号）：" + uninstall;

                var version = key.GetValue("DisplayVersion") as string;
                if (version != SetupOptions.Version) return $"DisplayVersion 与程序版本不一致：{version} vs {SetupOptions.Version}";

                return null;
            });

            // 2026-10-30 加（用户报障："卸载不会自动识别安装路径，导致无法卸载"）。
            // 装到**自定义目录**之后，不带 /dir= 的卸载必须自己把那个目录找回来 ——
            // 靠的是写进注册表的 InstallLocation，而不是默认的 Program Files\Q-Control。
            // 这条要是红了，用户点卸载就等于"删了个不存在的目录 + 丢掉卸载项"。
            Check("卸载能自动找回安装位置", () =>
            {
                var probed = SetupOptions.Parse(["/root=" + sandbox, "/uninstall"]);

                if (!string.Equals(probed.InstallDir, options.InstallDir, StringComparison.OrdinalIgnoreCase))
                    return $"探测到 {probed.InstallDir}（{probed.InstallDirSource}），实际装在 {options.InstallDir}";
                if (probed.DetectedDir is null) return "没识别到既有安装（DetectedDir 为空）";

                Log.Info(UiLoc.T($"       识别来源：{probed.DetectedSource}"));
                return null;
            });

            Check("卸载全流程", () =>
            {
                Installer.Uninstall(options, purgeData: true, progress: null, CancellationToken.None);

                // 目录删除是交给临时批处理做的（进程自己删不掉正在跑的 exe），所以要等
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline)
                {
                    var gone = !Directory.Exists(options.InstallDir)
                               && !Directory.Exists(options.DataDir)
                               && !Directory.Exists(options.ProgramMenuDir)
                               && !File.Exists(Path.Combine(options.DesktopDir, SetupOptions.ShortcutName + ".lnk"));
                    using var key = options.UninstallRootKey.OpenSubKey(options.UninstallKeyPath);
                    if (gone && key is null) return null;
                    Thread.Sleep(300);
                }

                return "卸载后仍有残留（目录 / 快捷方式 / 卸载项）";
            });

            Check("清单相对路径必须落在安装目录内", () =>
            {
                var probeDir = Path.Combine(sandbox, "manifest-probe");
                Directory.CreateDirectory(probeDir);

                if (InstallManifest.TryResolveInside(probeDir, "..\\escape.txt", out _))
                    return "接受了 ..\\ 越界路径";
                if (InstallManifest.TryResolveInside(probeDir, "sub/../../escape.txt", out _))
                    return "接受了嵌套越界路径";
                if (InstallManifest.TryResolveInside(probeDir, Path.Combine(sandbox, "escape.txt"), out _))
                    return "接受了绝对路径";
                if (InstallManifest.TryResolveInside(probeDir, "/escape.txt", out _))
                    return "接受了根相对路径";
                if (InstallManifest.TryResolveInside(probeDir, "C:\\Windows\\win.ini", out _))
                    return "接受了盘符路径";
                if (!InstallManifest.TryResolveInside(probeDir, "sub\\file.txt", out var inside)
                    || !inside.StartsWith(probeDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return "拒绝了合法的目录内相对路径";
                return null;
            });

            // 无清单的旧版本：只能清理能确认归属的旧版程序文件，用户/未知文件不能碰。
            Check("无清单旧版本只清理可确认归属的旧版文件", () =>
            {
                var dir = Path.Combine(sandbox, "legacy");
                Directory.CreateDirectory(dir);
                WriteText(Path.Combine(dir, "QControl.exe"), "old main");   // 让 LooksLikeInstallDir 认得它

                var legacyFiles = new[]
                {
                    "QControl.Silent.exe",
                    "QControl.Silent.dll",
                    "QControl.Setup.exe",
                    "System.Private.CoreLib.dll",
                    "bin/System.Private.CoreLib.dll",
                    "HWiNFO/把 HWiNFO64.exe 放在这里.txt",
                };
                foreach (var rel in legacyFiles) WriteText(Path.Combine(dir, rel.Replace('/', '\\')), "legacy");

                var userFiles = new[]
                {
                    "model.json",
                    "devices/local.json",
                    "backup/user.zip",
                    "model.json.bak",
                    "notes.txt",
                    "leftover.dll",
                    "HWiNFO/HWiNFO64.exe",
                };
                foreach (var rel in userFiles) WriteText(Path.Combine(dir, rel.Replace('/', '\\')), "user:" + rel);

                var opt = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + dir]);
                Installer.Install(opt, desktopShortcut: false, progress: null, CancellationToken.None);

                foreach (var rel in legacyFiles)
                    if (File.Exists(Path.Combine(dir, rel.Replace('/', '\\'))))
                        return "无清单旧版的可确认旧文件没被清掉：" + rel;
                foreach (var rel in userFiles)
                {
                    var path = Path.Combine(dir, rel.Replace('/', '\\'));
                    if (!File.Exists(path)) return "无清单旧版清理误删了用户/未知文件：" + rel;
                    if (File.ReadAllText(path) != "user:" + rel) return "无清单旧版清理改动了用户文件：" + rel;
                }
                if (InstallManifest.Read(dir) is null) return "升级后没有记录新清单";

                Installer.Uninstall(opt, purgeData: true, progress: null, CancellationToken.None);
                return null;
            });

            // 卸载：没勾选「同时删除配置与日志」时，安装目录和配置目录里的用户数据都必须保留；
            // 程序文件与清空后的程序目录要删干净。
            Check("卸载保留未选择清除的用户数据", () =>
            {
                var dir = Path.Combine(sandbox, "keep");
                var opt = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + dir]);
                Installer.Install(opt, desktopShortcut: false, progress: null, CancellationToken.None);

                var keepFiles = new Dictionary<string, string>
                {
                    [Path.Combine(dir, "model.json")] = "keep model",
                    [Path.Combine(dir, "devices", "local.json")] = "keep profile",
                    [Path.Combine(dir, "backup", "user-backup.json")] = "keep backup",
                    [Path.Combine(dir, "model.json.bak")] = "keep model bak",
                    [Path.Combine(opt.DataDir, "model.json")] = "keep data model",
                    [Path.Combine(opt.DataDir, "devices", "local.json")] = "keep data profile",
                    [Path.Combine(opt.DataDir, "backup", "data-backup.bak")] = "keep data backup",
                };
                foreach (var kv in keepFiles) WriteText(kv.Key, kv.Value);

                Installer.Uninstall(opt, purgeData: false, progress: null, CancellationToken.None);

                foreach (var gone in new[]
                         {
                             Path.Combine(dir, SetupOptions.MainExe),
                             Path.Combine(dir, "QControl.dll"),
                             Path.Combine(dir, SetupOptions.SetupExeName),
                             InstallManifest.PathOf(dir),
                         })
                    if (File.Exists(gone)) return "卸载后程序文件仍在：" + Path.GetFileName(gone);
                if (Directory.Exists(Path.Combine(dir, "tests")) || Directory.Exists(Path.Combine(dir, "PawnIO")))
                    return "卸载后程序子目录没被清空删除";

                foreach (var kv in keepFiles)
                {
                    if (!File.Exists(kv.Key)) return "卸载误删了未选择清除的用户数据：" + kv.Key;
                    if (File.ReadAllText(kv.Key) != kv.Value) return "卸载改动了用户数据：" + kv.Key;
                }

                using var key = opt.UninstallRootKey.OpenSubKey(opt.UninstallKeyPath);
                if (key is not null) return "卸载项没移除";
                return null;
            });

            // 无关目录里恰好有个同名 Uninstall.exe：不能被当成安装目录，内容必须原封不动。
            Check("仅存在同名 Uninstall.exe 的无关目录内容完整", () =>
            {
                var dir = Path.Combine(sandbox, "unrelated");
                WriteText(Path.Combine(dir, "Uninstall.exe"), "not our installer");
                WriteText(Path.Combine(dir, "important.txt"), "keep");
                WriteText(Path.Combine(dir, "sub", "data.bin"), "keep2");

                if (SetupOptions.LooksLikeInstallDir(dir))
                    return "仅含同名 Uninstall.exe 的目录被误判为安装目录";

                var opt = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + dir]);
                Installer.Uninstall(opt, purgeData: false, progress: null, CancellationToken.None);

                if (!Directory.Exists(dir)) return "无关目录被删除";
                if (!File.Exists(Path.Combine(dir, "Uninstall.exe"))
                    || File.ReadAllText(Path.Combine(dir, "Uninstall.exe")) != "not our installer")
                    return "无关目录里的 Uninstall.exe 被删除或改动";
                if (!File.Exists(Path.Combine(dir, "important.txt"))
                    || File.ReadAllText(Path.Combine(dir, "important.txt")) != "keep")
                    return "无关目录里的文件被删除";
                if (!File.Exists(Path.Combine(dir, "sub", "data.bin"))
                    || File.ReadAllText(Path.Combine(dir, "sub", "data.bin")) != "keep2")
                    return "无关子目录内容被删除";
                return null;
            });

            // 清单即使被改成含 ..\ 或绝对路径，也绝不能删到安装目录外的文件。
            Check("越界清单条目不会删除安装目录外的文件", () =>
            {
                var outside = Path.Combine(sandbox, "outside.txt");
                WriteText(outside, "do not delete");
                var dir = Path.Combine(sandbox, "tamper");
                Directory.CreateDirectory(dir);
                WriteText(Path.Combine(dir, "QControl.exe"), "old main");
                WriteText(Path.Combine(dir, "junk.txt"), "keep junk");

                File.WriteAllLines(InstallManifest.PathOf(dir), new[]
                {
                    "# QControl install manifest v1",
                    "QControl.exe",
                    "..\\outside.txt",
                    "sub/../../outside.txt",
                    outside,
                });

                var opt = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + dir]);
                Installer.Uninstall(opt, purgeData: false, progress: null, CancellationToken.None);

                if (!File.Exists(outside) || File.ReadAllText(outside) != "do not delete")
                    return "清单里的越界路径删到了安装目录外的文件";
                if (!File.Exists(Path.Combine(dir, "junk.txt")))
                    return "卸载删掉了清单外文件";
                if (File.Exists(Path.Combine(dir, "QControl.exe")))
                    return "清单里的合法程序文件没被删除";
                if (File.Exists(InstallManifest.PathOf(dir)))
                    return "卸载后清单没被删除";
                return null;
            });
        }

        // ---------------------------------------------------------- 覆盖安装回滚
        // 用户报障"覆盖安装失败后新旧混装"的守门员：模拟前三个文件替换成功、第四个
        // 抛 I/O 错误，要求旧文件 / 版本登记 / 启动入口一起退回原样，重试能装完。
        // 向导与静默都调用 Installer.Install，所以这一条同时覆盖两条路径。
        Check("部分替换失败可回滚并重试升级", () =>
        {
            var app = Path.Combine(sandbox, "rollback-app");
            var o = SetupOptions.Parse(["/root=" + sandbox, "/dir=" + app, "/silent"]);
            Directory.CreateDirectory(app);
            Directory.CreateDirectory(o.ProgramMenuDir);

            var oldExe = Path.Combine(app, SetupOptions.MainExe);
            var oldDll = Path.Combine(app, "QControl.dll");
            var stale = Path.Combine(app, "legacy-runtime.dll");
            File.WriteAllText(oldExe, "OLD-ENTRY");
            File.WriteAllText(oldDll, "OLD-DLL");
            File.WriteAllText(stale, "OLD-STALE");

            var lnk = Path.Combine(o.ProgramMenuDir, SetupOptions.ShortcutName + ".lnk");
            File.WriteAllText(lnk, "OLD-LINK");

            using (var key = o.UninstallRootKey.CreateSubKey(o.UninstallKeyPath, writable: true))
            {
                if (key is null) return "建不了自检卸载项";
                key.SetValue("DisplayVersion", "0.0.1-old", Microsoft.Win32.RegistryValueKind.String);
                key.SetValue("InstallLocation", app, Microsoft.Win32.RegistryValueKind.String);
            }

            Payload.CommitFaultForTest = (_, done) => done == 3
                ? new IOException("selftest: injected I/O error after 3 files")
                : null;
            try
            {
                Installer.Install(o, desktopShortcut: false, progress: null, CancellationToken.None);
                return "故障注入没有生效：安装竟然成功了";
            }
            catch (IOException) { /* 预期：提交第 4 个文件时 I/O 失败 */ }
            catch (SetupException ex) when (ex.Message.IndexOf("injected I/O error", StringComparison.Ordinal) >= 0)
            {
                /* 事务把 I/O 错误包成 SetupException 也算预期 */
            }
            finally
            {
                Payload.CommitFaultForTest = null;
            }

            if (File.ReadAllText(oldExe) != "OLD-ENTRY") return "旧版 QControl.exe 没恢复";
            if (File.ReadAllText(oldDll) != "OLD-DLL") return "旧版 QControl.dll 没恢复";
            if (!File.Exists(stale)) return "提交失败前不该清理的旧文件被删了";
            if (File.Exists(Path.Combine(app, "QControl.deps.json"))) return "这次新加的文件没被回滚删掉";
            if (File.ReadAllText(lnk) != "OLD-LINK") return "启动入口（快捷方式）没恢复到旧版";
            if (Directory.Exists(InstallTransaction.DirectoryFor(app))) return "回滚后事务现场没清掉";
            using (var key = o.UninstallRootKey.OpenSubKey(o.UninstallKeyPath))
            {
                var version = key?.GetValue("DisplayVersion") as string;
                if (version != "0.0.1-old") return $"版本登记没恢复：{version}";
                var location = key?.GetValue("InstallLocation") as string;
                if (!string.Equals(location, app, StringComparison.OrdinalIgnoreCase)) return "版本登记里的安装位置没恢复";
            }

            // 恢复完成后的重试必须能真正完成升级（不是永远卡在"上次失败"里）
            Installer.Install(o, desktopShortcut: false, progress: null, CancellationToken.None);
            if (File.ReadAllText(oldExe) == "OLD-ENTRY") return "重试后主程序仍是旧版";
            if (File.ReadAllText(lnk) == "OLD-LINK") return "重试后启动入口仍是旧版";
            using (var key = o.UninstallRootKey.OpenSubKey(o.UninstallKeyPath))
            {
                var version = key?.GetValue("DisplayVersion") as string;
                if (version != SetupOptions.Version) return $"重试后版本登记不对：{version}";
            }

            try
            {
                o.UninstallRootKey.DeleteSubKeyTree(o.UninstallKeyPath, throwOnMissingSubKey: false);
                Directory.Delete(app, recursive: true);
            }
            catch (Exception ex) { Log.Warn(UiLoc.T("回滚自检沙箱没删干净：") + ex.Message); }
            return null;
        });

        // ---------------------------------------------------------- 收尾
        try { Directory.Delete(sandbox, recursive: true); } catch { Log.Warn(UiLoc.T("沙箱没删干净：") + sandbox); }

        Log.Info("");
        Log.Info(UiLoc.T($"=== 自检结束：{pass} 通过 / {fail} 失败 ==="));
        return fail == 0 ? 0 : 1;
    }

    /// <summary>
    /// 粗粒度 JSON 结构校验：括号配平 + 字符串闭合（认得转义）。
    /// 返回问题描述，没问题返回 null。
    /// </summary>
    private static string? JsonStructureProblem(string text)
    {
        var stack = new Stack<char>();
        var inString = false;
        var escaped = false;

        foreach (var c in text)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"': inString = true; break;
                case '{': stack.Push('}'); break;
                case '[': stack.Push(']'); break;
                case '}':
                case ']':
                    if (stack.Count == 0) return "多了一个 " + c;
                    if (stack.Pop() != c) return "括号不配平（遇到 " + c + "）";
                    break;
            }
        }

        if (inString) return "字符串没有闭合（文件被截断？）";
        if (stack.Count > 0) return "还有 " + stack.Count + " 层括号没闭合（文件被截断？）";
        return null;
    }
}
