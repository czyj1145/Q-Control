using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>当前进程是不是管理员。安装/卸载都必须提权（清单里已声明 requireAdministrator）。</summary>
internal static class Admin
{
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 真正的安装/卸载动作。**界面只负责调这里、把进度画出来** —— 所有会动系统的
/// 事都在这一个文件里，方便读、也方便 `/silent` 和向导共用同一套实现。
///
/// 装到哪：
///   · 程序     → `%ProgramFiles%\Q-Control`（普通用户只读，防止改 exe 提权）
///   · 配置+日志 → `%ProgramData%\Q-Control`（授权 Users 可写 —— 见 <see cref="GrantDataWrite"/>）
///   · 快捷方式 → 所有用户的开始菜单 / 桌面
///   · 卸载项   → HKLM\...\Uninstall\QControl
/// </summary>
internal static class Installer
{
    // ================================================================ 安装

    /// <summary>
    /// 装完返回非 null 的警告文案（当前只有一种：冒烟验证未通过 —— 文件已装好但可能暂时
    /// 起不来，见 <see cref="SmokeCheck"/>）。调用方（静默路）要把它带进安装状态与日志。
    /// </summary>
    public static string? Install(SetupOptions o, bool desktopShortcut,
                                  IProgress<SetupProgress>? progress, CancellationToken ct)
    {
        if (!Payload.HasPayload)
            throw new SetupException(UiLoc.T("安装包里没有程序文件（payload.zip 缺失）。这是打包错误，请重新获取安装包。"));

        // 进程间互斥（2027-01）：软件内自动更新（/silent）和手动双击安装包（向导）没有共同
        // 入口拦截，撞在一起就是两个提权安装器同时写同一安装目录和事务目录。事务日志能防
        // "装坏"，但两笔交错提交可能互相把对方的 backup 当成自己的收走 —— 从源头挡住。
        // 沙箱自检（/root=）跳过：自检并行跑、不碰真实安装目录，不该被真实安装互斥挡住。
        using var guard = o.RootOverride is null ? InstallGuard.TryAcquire() : null;
        if (o.RootOverride is null && guard is null)
            throw new SetupException(UiLoc.T("另一个安装程序正在运行，请等它结束后再试。"));

        // 上次若提交到一半崩了/被强杀了，先恢复旧版再判断"装前版本"，否则会把新版本
        // 误认成旧版、把混装目录当成正常安装继续往上盖。
        RecoverPending(o);

        var installDir = o.InstallDir;
        // 运行时安装的版本与"是否要重启才生效"：后者供冒烟验证失败时说明原因。
        string? runtimeVersion = null;
        var runtimeReboot = false;
        // 覆盖安装 vs 全新安装、以及"装前的版本"都必须在动文件**之前**取：
        // 解包之后这个目录一定"像安装目录"、旧 exe 也已被覆盖，再判就全是升级。
        var overwriting = SetupOptions.LooksLikeInstallDir(installDir);
        var previousVersion = ReadInstalledVersion(o);
        // 上一版的程序文件清单也必须在解包**之前**读：解包之后清单会被新文件覆盖
        // （即使清单本身不在载荷里，也要先拿到"上一版装了哪些程序文件"）。
        var previousManifest = InstallManifest.Read(installDir);
        Log.Info(UiLoc.T($"安装开始：{installDir}（来源：{o.InstallDirSource}，覆盖安装={overwriting}，旧版本={previousVersion ?? "无"}，旧清单={(previousManifest is null ? "无" : previousManifest.Count + " 项")}）"));

        // ⚠️ 先确认这个目录能装（2026-11-23 审查发现）：`/dir=` 是用户/脚本给的，
        //    而下面的 CleanStale 会删掉"不在载荷清单里"的文件 —— 指到一个已有内容的目录
        //    （D:\Games、D:\Program Files）就等于把人家清空，还报"安装成功"。
        //    判据与卸载一致（LooksLikeInstallDir）；只有用户数据/载荷文件的目录仍允许。
        EnsureInstallableDir(installDir);

        // ---- 0. 运行环境 -----------------------------------------------------
        // 主程序是**框架依赖**发布（约 2 MB，见 QControl.App.csproj），机器上得有
        // .NET 10 桌面运行时。安装版**替用户装好**（2026-10-28 定；绿色版没有安装器，
        // 只能靠使用说明把用户带到官网自己装）。
        //
        // 放在最前面是刻意的：缺运行时/下载失败时，用户那台正在跑的控制中心一点都没被打扰
        // —— 而不是"先把你正在用的程序关掉，再说下载失败"。
        // 沙箱自检（/root=）跳过：自检不该去装系统级运行时，也不该联网。
        if (o.RootOverride is null)
        {
            ct.ThrowIfCancellationRequested();
            (runtimeVersion, runtimeReboot) = DotnetRuntime.EnsureInstalled(progress, 1, 34, ct);
        }
        else
        {
            Log.Info(UiLoc.T("沙箱自检：跳过运行时检查（不联网、不装系统组件）"));
        }

        // ---- 1. 同卷暂存 + 完整性校验（此刻目标目录一个字节都没动） -------------
        // 必须先校验、再停旧程序：解压失败时用户正在用的实例不该被白白关掉。
        ct.ThrowIfCancellationRequested();
        progress?.Report(new SetupProgress(35, UiLoc.T("正在暂存并校验程序文件…")));
        using var staged = Payload.Stage(installDir, progress, 38, 74, ct);

        // ---- 2. 校验通过后才让正在跑的实例自己退出 -----------------------------
        progress?.Report(new SetupProgress(75, UiLoc.T("正在停止已运行的控制中心…")));
        // 沙箱（/selftest）里不碰真实进程：自检是为了验证安装流程，不该顺手关掉用户正在用的实例。
        // 等待放宽到 30 秒：游戏/EC 争用下主程序交回风扇可能慢一点，不能十几秒就判死。
        if (o.RootOverride is null && !StopRunning(TimeSpan.FromSeconds(30), out var stopReason))
            throw new SetupException(
                UiLoc.T("控制中心正在运行，暂时无法覆盖安装：\n")
                + (stopReason ?? UiLoc.T("请先在托盘图标上右键退出，然后重试。"))
                + "\n\n" + UiLoc.T("本次安装没有改动现有版本，请稍后重试。"));

        // ---- 3. 事务提交：文件、登记、入口一起成或一起退 ------------------------
        var txn = staged.BeginTransaction();
        try
        {
            // 快照必须在动第一刀之前取：注册表版本登记与快捷方式是用户判断"装没装上"的入口。
            InstallSnapshot.Capture(o, txn);

            progress?.Report(new SetupProgress(78, UiLoc.T("正在写入程序文件…")));
            staged.CommitFiles(txn, ct);

            // ---- 3b. 清掉上一版留下的文件 --------------------------------------
            // ⚠️ 旧版本（自包含时代的布局）把 240 多个运行时 dll 平铺在安装目录根、其余收进
            //    bin\。清理也走事务：删不掉的留给退出后的批处理，失败的整笔能退回去。
            progress?.Report(new SetupProgress(86, UiLoc.T("正在清理旧版本文件…")));
            CleanStale(installDir, previousManifest, txn);

            // ---- 4. 配置目录 + 种子配置 ----------------------------------------
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SetupProgress(88, UiLoc.T("正在初始化配置目录…")));
            SeedConfig(o);

            // ---- 4b. PawnIO 驱动（PCH 温度 / CPU 电压 / PL1·PL2 的唯一来源）------
            // 让用户自己去官网下载安装等于把核心功能挂在一次额外操作上 —— 安装器本来
            // 就是管理员、本来就在装东西，顺手装上（见 PawnIoInstall 的类注释）。
            // 沙箱自检跳过：自检不该往系统里装驱动。
            if (o.RootOverride is null)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new SetupProgress(89, UiLoc.T("正在准备传感器驱动…")));
                var (pawnOk, pawnNote) = PawnIoInstall.Ensure(installDir);
                if (pawnOk) Log.Info("PawnIO：" + pawnNote);
                else Log.Warn(UiLoc.T("PawnIO 未就绪（PCH 温度 / CPU 电压 / PL1·PL2 会整行隐藏）：") + pawnNote);
            }
            else
            {
                Log.Info(UiLoc.T("沙箱自检：跳过 PawnIO 驱动安装"));
            }

            // ---- 5. 卸载程序副本 / 快捷方式 / 卸载项 / 清单 -----------------------
            progress?.Report(new SetupProgress(92, UiLoc.T("正在写入卸载程序…")));
            CopySelf(installDir, txn);

            progress?.Report(new SetupProgress(95, UiLoc.T("正在创建快捷方式…")));
            CreateShortcuts(o, desktopShortcut, txn);

            progress?.Report(new SetupProgress(98, UiLoc.T("正在登记卸载信息…")));
            WriteUninstallEntry(o);

            // 清单也必须进事务：它是下次覆盖/卸载认领文件的依据，不能只剩旧内容。
            progress?.Report(new SetupProgress(99, UiLoc.T("正在记录程序文件清单…")));
            txn.BackupOnly(InstallManifest.PathOf(installDir), "manifest");
            WriteInstallManifest(installDir);

            // ---- 6. 覆盖安装的"更新完成"纸条 ------------------------------------
            // 只有**静默**那一路才可能有交接标记（软件内自动更新先 WriteMarker）：
            // 那条的结果由 Program.RunSilent 写、并负责把程序拉回来，这里不插手，
            // 免得两边抢同一份文件。向导安装不看标记 —— 上次更新在 UAC 前崩掉留下的
            // 残留标记不该把这次手动覆盖安装的提示吞掉。
            if (overwriting && o.RootOverride is null
                && !(o.Silent && UpdateHandoff.ReadMarker() is not null))
            {
                try
                {
                    UpdateHandoff.WriteResult(true, SetupOptions.Version, null, previousVersion);
                    Log.Info(UiLoc.T("已写入更新完成提示（覆盖安装）"));
                }
                catch (Exception ex)
                {
                    // 纸条写不出来不该把已经装好的程序说成失败。
                    Log.Warn(UiLoc.T("写入更新完成提示失败（不影响安装）：") + ex.Message);
                }
            }

            txn.Commit();
            staged.Detach();
        }
        catch (Exception ex)
        {
            // 恢复顺序：先登记/入口，再文件。恢复没完成就抛错，静默路的 RestartAfterInstall
            // 见到挂起事务会拒绝重启，绝不让新旧混装的那份被拉起来。
            string? rollbackProblem = null;
            try
            {
                InstallSnapshot.Restore(o, txn.Info);
                txn.Rollback();
            }
            catch (Exception rb)
            {
                rollbackProblem = rb.Message;
                Log.Error(rb);
            }
            staged.Detach();

            if (rollbackProblem is not null)
                throw new SetupException(ex.Message + UiLoc.T("\n\n恢复旧版本失败：") + rollbackProblem);
            throw;
        }
        finally
        {
            txn.Dispose();
        }

        // ---- 7. 冒烟验证：装完的程序要真的能起来 -------------------------------
        // 之前的链路在"运行时检测通过 + 事务提交"就算成功，程序能不能被运行时拉起来
        // 没人验证 —— 装完打不开（要重启才生效 / hostfxr 被别的 dotnet 根带偏 / 运行时
        // 残缺）全都无声。文件已装好、事务已提交，验证失败**不算安装失败、不回滚**，
        // 只把问题与自救路径作为警告返回（静默路带进安装状态与日志）。
        string? warning = null;
        if (o.RootOverride is null)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SetupProgress(99, UiLoc.T("正在验证新装的程序能运行…")));
            var exe = Path.Combine(installDir, SetupOptions.MainExe);
            var (smokeOk, timedOut, smokeCode, smokeOut) = SmokeCheck.Run(exe, "--cli help");
            if (timedOut)
            {
                // 慢 ≠ 坏：冷启动 + 杀软扫描可能拖过 15 秒，按能运行放行，只记一笔
                Log.Warn(UiLoc.T("启动验证超时未返回（可能被杀软拖慢），按能运行处理"));
            }
            else if (smokeOk)
            {
                Log.Info(UiLoc.T("新装的程序启动验证通过")
                         + (runtimeVersion is null ? "" : "（" + runtimeVersion + "）"));
            }
            else if (SmokeCheck.LooksLikeRuntimeFailure(smokeCode, smokeOut))
            {
                // 运行时类故障（hostfxr / 缺框架）：机器上"检测得到运行时"是假象，
                // 自动修复（卸残留登记 + 重装）后再验一次。文件已装好不回滚；
                // 修不好也照旧给出说明，只是说明里带上"已自动修复仍未通过"。
                Log.Warn(UiLoc.T("启动验证显示运行时类故障，开始自动修复运行时（先卸残留登记再重装）"));
                try
                {
                    DotnetRuntime.Repair(progress, 96, 98, ct);
                    progress?.Report(new SetupProgress(99, UiLoc.T("运行时修复完成，再次验证启动…")));
                    var (ok2, timedOut2, code2, _) = SmokeCheck.Run(exe, "--cli help");
                    if (ok2 || timedOut2)
                    {
                        Log.Info(UiLoc.T("运行时修复后启动验证通过"));
                    }
                    else
                    {
                        warning = SmokeCheck.Problem(code2, runtimeReboot, DotnetDesktopRuntime.RebootPending)
                                  + UiLoc.T("\n\n已自动修复过一次运行时，仍未通过。建议重启系统后再试一次。");
                        Log.Error(warning);
                    }
                }
                catch (Exception re)
                {
                    warning = SmokeCheck.Problem(smokeCode, runtimeReboot, DotnetDesktopRuntime.RebootPending)
                              + UiLoc.T("\n\n自动修复运行时失败：") + re.Message;
                    Log.Error(warning);
                }
            }
            else
            {
                // 安装日志的路径在这里补（SmokeCheck.Problem 保持纯函数可单测）
                warning = SmokeCheck.Problem(smokeCode, runtimeReboot, DotnetDesktopRuntime.RebootPending)
                          + UiLoc.T("\n\n重启或手动安装后仍打不开的话，把这份安装日志发给我们：") + Log.Path;
                Log.Error(warning);
            }

            if (warning is not null && warning.IndexOf(Log.Path, StringComparison.Ordinal) < 0)
                warning += UiLoc.T("\n\n把这份安装日志发给我们：") + Log.Path;
        }
        else
        {
            Log.Info(UiLoc.T("沙箱自检：跳过启动验证"));
        }

        progress?.Report(new SetupProgress(100, UiLoc.T("安装完成")));
        Log.Info(UiLoc.T("安装完成"));
        return warning;
    }

    /// <summary>
    /// 动文件前读出本机当前装的版本：先认卸载项，读不到再退回磁盘上的 exe。
    /// 这是区分"升级"和"同版重装 / 降级"的唯一依据 —— 没有它，装上一个旧包
    /// 也会被当成"更新完成"（装完的版本当然等于安装包版本）。
    /// 读不到就返回 null：主程序遇到空旧版本维持老判据，不把排障场景弄得更糟。
    /// </summary>
    public static string? ReadInstalledVersion(SetupOptions o)
    {
        try
        {
            using var key = o.UninstallRootKey.OpenSubKey(o.UninstallKeyPath);
            if (key?.GetValue("DisplayVersion") is string s && s.Trim().Length > 0)
                return s.Trim();
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("读卸载项版本失败（退回 exe 版本）：") + ex.Message);
        }

        try
        {
            var exe = Path.Combine(o.InstallDir, SetupOptions.MainExe);
            if (File.Exists(exe))
            {
                var pv = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
                if (!string.IsNullOrWhiteSpace(pv)) return pv.Trim();
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("读旧 exe 版本失败：") + ex.Message);
        }
        return null;
    }

    /// <summary>恢复上一笔未完成的覆盖安装事务（向导 / 静默 / 重启前共用）。</summary>
    public static bool RecoverPending(SetupOptions o)
        => Payload.RecoverPending(o.InstallDir, info => InstallSnapshot.Restore(o, info));

    /// <summary>
    /// 启动入口是否可用：主程序确实在安装目录里且非空。恢复完成之前不认它 ——
    /// 半截文件即使能起进程，也是用户最恨的"装完反而起不来"。
    /// </summary>
    public static bool EntryIsUsable(SetupOptions o)
    {
        try
        {
            var exe = Path.Combine(o.InstallDir, SetupOptions.MainExe);
            return File.Exists(exe) && new FileInfo(exe).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把 `model.json` 种到配置目录（**只在不存在时**：升级安装绝不能覆盖用户配置）。
    ///
    /// 为什么要种：主程序找不到 model.json 会退回"纯桩模式"（界面全是旧快照），
    /// 那不是"能用"的状态；而它自己并不会凭空生成这个文件。
    ///
    /// 为什么载荷里**故意不含** model.json：主程序找配置的顺序是"exe 目录向上 → ProgramData"。
    /// 要是安装目录里也躺一份，就会先命中 Program Files 里那份 —— 那里普通用户写不进去，
    /// 保存设置会静默失败。所以安装版只在 ProgramData 有一份（便携版才放在 exe 旁边）。
    /// </summary>
    private static void SeedConfig(SetupOptions o)
    {
        var dataDir = o.DataDir;
        Directory.CreateDirectory(dataDir);
        GrantDataWrite(dataDir);

        var modelPath = Path.Combine(dataDir, "model.json");
        if (File.Exists(modelPath))
        {
            Log.Info(UiLoc.T("配置已存在，保留：") + modelPath);
            return;
        }

        var seed = Payload.ReadModelBytes()
            ?? throw new SetupException(UiLoc.T("安装包里没有默认配置（model.json）。这是打包错误。"));
        File.WriteAllText(modelPath, seed);
        Log.Info(UiLoc.T("已写入默认配置：") + modelPath);
    }


    /// <summary>
    /// 给配置目录授 `Users:(OI)(CI)M`。
    ///
    /// 为什么必须授：配置和日志要能被**普通用户进程**写。不授的话，从 Planner 直接双击
    /// 起来的只读实例一改设置就失败，日志也会静默闭嘴（FileLog 写失败一次就再也不写）。
    ///
    /// 为什么只授 ProgramData 这一处、不授 Program Files：那里是可执行文件。让普通用户
    /// 能改 exe，再加上自启任务跑的是 HighestAvailable 令牌 —— 那就是一条标准的本地提权路径。
    ///
    /// 用 SID（`*S-1-5-32-545`）而不是 "Users"：中文系统上组名是"Users"没错，但换了
    /// 语言/本地化策略就可能对不上，SID 永远对。
    /// </summary>
    private static void GrantDataWrite(string dataDir)
    {
        var rc = RunHidden("icacls.exe", $"\"{dataDir}\" /grant *S-1-5-32-545:(OI)(CI)M /T /C /Q", 30000);
        if (rc != 0) Log.Warn(UiLoc.T($"icacls 返回 {rc}：配置目录可能无法被普通用户写入（{dataDir}）"));
        else Log.Info(UiLoc.T("配置目录已授权 Users 修改：") + dataDir);
    }

    /// <summary>
    /// 清掉上一版留下、本版不再需要的程序文件。
    ///
    /// 两条路，原则都是"只删能证明归属的文件"：
    ///   · **有上一版清单**：只删清单里列出、且本版载荷已经没有的文件。清单外的
    ///     用户文件（model.json / devices / 备份 / 自己放的工具）一概不碰。
    ///   · **无清单的旧版本**：只删能确认是旧版程序的文件（旧启动器 QControl.Silent.*、
    ///     旧安装器副本 QControl.Setup.exe、0.1.0 的 HWiNFO 说明 txt、旧自包含布局的
    ///     运行时文件、以及本版载荷里的已知程序文件名）。不做"目录里多出来的都删"。
    ///
    /// ⚠️ 删不掉是**预期内**的情况：从安装目录里的卸载程序重装时，安装目录里的
    ///    `Uninstall.exe` 正被自己占用。这类文件收集起来交给退出后的临时批处理。
    /// </summary>
    private static void CleanStale(string installDir, HashSet<string>? previousManifest, InstallTransaction txn)
    {
        var keep = Payload.EntryRelativePaths();
        if (keep.Count == 0)
        {
            Log.Warn(UiLoc.T("读不到载荷清单，跳过残留清理（升级安装可能留下旧文件）"));
            return;
        }

        var locked = new List<string>();
        var removed = 0;

        if (previousManifest is not null)
        {
            // 有清单：差集只从上一版清单里取，绝不枚举安装目录里的其他文件
            foreach (var rel in previousManifest)
            {
                if (keep.Contains(rel)) continue;
                if (IsUserData(rel) || IsManagedInstallFile(rel)) continue;
                if (!InstallManifest.TryResolveInside(installDir, rel, out var full))
                {
                    Log.Warn(UiLoc.T($"清单条目越出安装目录，已忽略：{rel}"));
                    continue;
                }
                if (!File.Exists(full)) continue;
                TryDeleteStaleFile(full, rel, locked, ref removed, txn);
            }
        }
        else
        {
            // 无清单旧版本：只清能确认归属的旧版程序文件，用户文件和未知文件保留
            foreach (var file in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
            {
                var rel = Compat.GetRelativePath(installDir, file).Replace('\\', '/');
                if (keep.Contains(rel)) continue;
                if (IsUserData(rel) || IsManagedInstallFile(rel)) continue;
                if (!IsLegacyProgramFile(rel, keep)) continue;
                if (!InstallManifest.TryResolveInside(installDir, rel, out var full)) continue;
                TryDeleteStaleFile(full, rel, locked, ref removed, txn);
            }
        }

        // 空了的老目录也一并收掉（例如新版不再生成的 zh-Hant\ 里要是只剩空壳）
        // ⚠️ 用户目录（logs\ / devices\ / backup\ / tools\ 等）例外：空着也留着
        RemoveEmptyDirectories(installDir, includeRoot: false, skipUserDataDirs: true, txn);

        Log.Info(UiLoc.T($"清理旧版本残留（{(previousManifest is null ? "无清单旧版" : "按上一版清单")}）：删除 {removed} 个文件，占用中 {locked.Count} 个"));
        if (locked.Count > 0) ScheduleDeleteFiles(locked);
    }

    private static void TryDeleteStaleFile(string full, string rel, List<string> locked,
                                           ref int removed, InstallTransaction txn)
    {
        try
        {
            // 挪进 backup 而不是直接删：回滚时这些"上一版残留"也要原样回来。
            txn.RemoveFile(full, "stale");
            removed++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            locked.Add(full);                       // 正被占用（多半是安装器自己）
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T($"清理残留失败（{rel}）：{ex.Message}"));
        }
    }

    /// <summary>
    /// 安装完成后记录本版程序文件清单（载荷里的文件 + 卸载程序副本 + 安装目录里的卸载快捷方式
    /// + 清单自身）。清单条目全部是安装目录内的相对路径。
    /// </summary>
    private static void WriteInstallManifest(string installDir)
    {
        var entries = new List<string>();
        foreach (var rel in Payload.EntryRelativePaths())
        {
            if (File.Exists(Path.Combine(installDir, rel.Replace('/', Path.DirectorySeparatorChar))))
                entries.Add(rel);
        }

        foreach (var rel in new[]
                 {
                     SetupOptions.SetupExeName,
                     SetupOptions.UninstallLinkName + ".lnk",
                 })
        {
            if (File.Exists(Path.Combine(installDir, rel))) entries.Add(rel);
        }
        entries.Add(InstallManifest.FileName);

        if (InstallManifest.Write(installDir, entries))
            Log.Info(UiLoc.T($"已记录程序文件清单：{entries.Count} 项"));
        else
            Log.Warn(UiLoc.T("程序文件清单没写成（不影响本次安装，但下次覆盖安装/卸载会按无清单旧版保守处理）"));
    }

    /// <summary>安装器自己管理、每次安装都会重写/重建的文件：残留清理时跳过。</summary>
    private static bool IsManagedInstallFile(string rel)
        => rel.Equals(InstallManifest.FileName, StringComparison.OrdinalIgnoreCase)
           || rel.Equals(SetupOptions.SetupExeName, StringComparison.OrdinalIgnoreCase)
           || rel.Equals(SetupOptions.UninstallLinkName + ".lnk", StringComparison.OrdinalIgnoreCase);

    /// <summary>把精简卸载器写到安装目录，卸载项指向这份副本。</summary>
    private static void CopySelf(string installDir, InstallTransaction txn)
    {
        var target = Path.Combine(installDir, SetupOptions.SetupExeName);
        // net48 没有 Environment.ProcessPath，只能问主模块要路径
        var self = Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrEmpty(self) && File.Exists(self)
            && string.Equals(Path.GetFullPath(self), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            return;                                  // 就是从安装目录里重装的：不用自己拷自己

        // 优先写不带 payload.zip 的精简卸载器：安装目录里已有解压后的程序文件，
        // 再让卸载程序自带一份压缩全程序纯属重复（约 2.5 MB）。
        if (Payload.ReadUninstallBytes() is { } slim)
            txn.WriteBytes(slim, target, "self");
        else if (!string.IsNullOrEmpty(self) && File.Exists(self))
            txn.CopyFile(self!, target, "self");
        else
        {
            Log.Warn(UiLoc.T("拿不到安装器自身路径，跳过卸载程序副本"));
            return;
        }
        Log.Info(UiLoc.T("卸载程序已就位：") + target);
    }

    private static void CreateShortcuts(SetupOptions o, bool desktop, InstallTransaction txn)
    {
        // 唯一的入口就是主程序：它自己会先试 HighestAvailable 任务（零 UAC），
        // 没有任务才 runas 自己一次 —— 旧版本由静默启动器代劳的那套逻辑。
        var target = Path.Combine(o.InstallDir, SetupOptions.MainExe);
        var icon = target;

        // 快捷方式也是"启动入口"：覆盖它之前先把旧 .lnk 收进事务，失败时一起退回。
        void Create(string lnk, string path, string args, string workDir, string description)
        {
            txn.EnsureParent(lnk);
            txn.BackupOnly(lnk, "shortcut");
            Shortcut.Create(lnk, path, args, workDir, description, path);
        }

        Create(Path.Combine(o.ProgramMenuDir, SetupOptions.ShortcutName + ".lnk"),
               target, SetupOptions.ShortcutArgs, o.InstallDir, SetupOptions.ProductName);

        // 「卸载」跟启动项放同一个开始菜单文件夹。
        // 为什么必须有：注册表卸载项只在「设置 → 应用」里能看到，而绝大多数人找卸载
        // 入口是翻开始菜单 —— 缺了这一项，用户的第一反应就是"这软件没卸载程序"。
        // 指向安装目录里的副本（不是下载的那个安装包），所以下载文件删了也能卸。
        if (File.Exists(o.InstalledSetupExe))
        {
            var uninstallLinkName = SetupOptions.UninstallLinkName + ".lnk";
            Create(Path.Combine(o.ProgramMenuDir, uninstallLinkName),
                   o.InstalledSetupExe, "/uninstall", o.InstallDir,
                   UiLoc.T("卸载 ") + SetupOptions.ProductName);
            Create(Path.Combine(o.InstallDir, uninstallLinkName),
                   o.InstalledSetupExe, "/uninstall", o.InstallDir,
                   UiLoc.T("卸载 ") + SetupOptions.ProductName);
        }
        else
        {
            Log.Warn(UiLoc.T("没有卸载程序副本，跳过「卸载」快捷方式：") + o.InstalledSetupExe);
        }

        if (desktop)
        {
            Create(Path.Combine(o.DesktopDir, SetupOptions.ShortcutName + ".lnk"),
                   target, SetupOptions.ShortcutArgs, o.InstallDir, SetupOptions.ProductName);
        }
    }

    private static void WriteUninstallEntry(SetupOptions o)
    {
        // 正常情况：指向安装目录里的副本（下载的安装包删了也能卸）。
        // 万一副本没拷成（被占用 / 权限），**退回**当前正在跑的这份安装包 —— 宁可指向
        // 一个会被用户删掉的路径，也不能在「应用和功能」里留一条点了没反应的死链。
        var uninstallExe = File.Exists(o.InstalledSetupExe)
            ? o.InstalledSetupExe
            : Process.GetCurrentProcess().MainModule?.FileName ?? o.InstalledSetupExe;

        if (!string.Equals(uninstallExe, o.InstalledSetupExe, StringComparison.OrdinalIgnoreCase))
            Log.Warn(UiLoc.T("卸载项退回指向当前安装包（安装目录里没有副本）：") + uninstallExe);

        // 加引号 —— Program Files 有空格，不加就必然失败。
        var uninstall = $"\"{uninstallExe}\" /uninstall";

        using var key = o.UninstallRootKey.CreateSubKey(o.UninstallKeyPath, writable: true)
            ?? throw new SetupException(UiLoc.T("写卸载项注册表失败（权限不足？）"));
        key.SetValue("DisplayName", SetupOptions.ProductName, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("DisplayVersion", SetupOptions.Version, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("Publisher", SetupOptions.Publisher, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("InstallLocation", o.InstallDir, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("DisplayIcon", Path.Combine(o.InstallDir, SetupOptions.MainExe) + ",0", Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("UninstallString", uninstall, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("QuietUninstallString", uninstall + " /silent", Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("Comments", UiLoc.T("广达模具 EC 控制中心：风扇曲线 / 性能模式 / 灯效 / 显卡超频"), Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", EstimateSizeKb(o.InstallDir), Microsoft.Win32.RegistryValueKind.DWord);
        Log.Info(UiLoc.T("卸载项已写入：") + o.UninstallKeyPath);
    }

    /// <summary>目录占用（KB）：给界面显示"当前占用"、给卸载项的 EstimatedSize 用。</summary>
    public static int EstimateSizeKb(string dir)
    {
        try
        {
            var bytes = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                                 .Sum(f => new FileInfo(f).Length);
            return (int)Math.Min(int.MaxValue, bytes / 1024);
        }
        catch
        {
            return 0;
        }
    }

    // ================================================================ 卸载

    public static void Uninstall(SetupOptions o, bool purgeData,
                                 IProgress<SetupProgress>? progress, CancellationToken ct)
    {
        // 与安装同一把互斥：卸载和安装同时动一个目录同样不可收拾（见 Install 里的说明）。
        using var guard = o.RootOverride is null ? InstallGuard.TryAcquire() : null;
        if (o.RootOverride is null && guard is null)
            throw new SetupException(UiLoc.T("另一个安装程序正在运行，请等它结束后再试。"));

        var installDir = o.InstallDir;
        Log.Info(UiLoc.T($"卸载开始：{installDir}（来源：{o.InstallDirSource}，删除配置={purgeData}）"));

        // 先读清单再动任何东西：后面删快捷方式会删掉安装目录里的卸载 .lnk，
        // 但清单本身和程序文件列表要在此之前拿到。
        var manifest = InstallManifest.Read(installDir);
        var ours = manifest is not null || SetupOptions.LooksLikeInstallDir(installDir);
        if (manifest is not null)
            Log.Info(UiLoc.T($"已读取程序文件清单：{manifest.Count} 项"));
        else if (Directory.Exists(installDir))
            Log.Warn(UiLoc.T("安装目录里没有程序文件清单，按无清单旧版本只清理能确认归属的文件"));

        progress?.Report(new SetupProgress(4, UiLoc.T("正在停止控制中心…")));
        // 停不掉也继续：卸载不该被一个卡住的进程永远卡死。沙箱里同样跳过（见 Install 里那条注释）
        if (o.RootOverride is null) StopRunning(TimeSpan.FromSeconds(10));

        // 原厂自启恢复：Q-Control 的「抑制原厂开机自启」会禁用原厂计划任务、把
        // hkosdservice 改成手动并停掉；卸载只删自己的任务，不还原这两处的话
        // 用户卸完原厂控制中心仍不自启、托盘也不出现。必须在删配置目录之前做
        // （要从 model.json 读回原服务启动类型并把抑制开关清掉）。
        if (o.RootOverride is null)
        {
            progress?.Report(new SetupProgress(15, UiLoc.T("正在恢复原厂自启设置…")));
            VendorRelease.Restore(o);
        }

        progress?.Report(new SetupProgress(20, UiLoc.T("正在删除自启任务…")));
        // 沙箱自检里跳过：那个任务从来没被建过（建任务是主程序的事），删它只会去调
        // schtasks.exe —— 而受控环境（企业策略、CI 沙箱）经常直接禁止启动它，
        // 于是"删一个不存在的任务"反倒把整个卸载流程卡在这里。
        if (o.RootOverride is null) DeleteTask();

        progress?.Report(new SetupProgress(35, UiLoc.T("正在删除快捷方式…")));
        DeleteShortcuts(o);

        progress?.Report(new SetupProgress(50, UiLoc.T("正在移除卸载信息…")));
        try
        {
            o.UninstallRootKey.DeleteSubKeyTree(o.UninstallKeyPath, throwOnMissingSubKey: false);
            Log.Info(UiLoc.T("卸载项已移除"));
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("移除卸载项失败：") + ex.Message);
        }

        if (purgeData)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SetupProgress(65, UiLoc.T("正在删除配置与日志…")));
            TryDeleteDirectory(o.DataDir);
            // 安装目录里的用户数据（便携版 model.json / devices / 备份 / 日志等）也在勾选清除时一并清掉；
            // 未勾选时它们不在程序文件清单里，下面的删除根本不会碰它们。
            if (ours) DeleteUserDataInInstallDir(installDir);
        }

        progress?.Report(new SetupProgress(80, UiLoc.T("正在删除程序文件…")));
        // ⚠️ 只删**程序文件清单**里登记的文件（无清单旧版只删能确认归属的旧版文件），
        //    再把清空后为空的目录逐层收掉。**不再 rmdir /s /q 整目录**：
        //    安装目录里可能放着用户自己的 model.json、devices\ 本机档案、备份和工具，
        //    递归删除不进回收站，认错目录或顺手带走用户数据都不可逆。
        var locked = new List<string>();
        var removed = 0;

        if (ours)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (manifest is not null)
            {
                foreach (var rel in manifest)
                {
                    if (IsUserData(rel)) continue;
                    if (!InstallManifest.TryResolveInside(installDir, rel, out var full))
                    {
                        Log.Warn(UiLoc.T($"清单条目越出安装目录，已忽略：{rel}"));
                        continue;
                    }
                    targets.Add(full);
                }
            }
            else
            {
                // 无清单旧版本：只清能确认归属的旧版程序文件
                var payload = Payload.EntryRelativePaths();
                try
                {
                    if (Directory.Exists(installDir))
                    {
                        foreach (var file in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
                        {
                            var rel = Compat.GetRelativePath(installDir, file).Replace('\\', '/');
                            if (IsUserData(rel)) continue;
                            if (!IsLegacyProgramFile(rel, payload)) continue;
                            if (!InstallManifest.TryResolveInside(installDir, rel, out var full)) continue;
                            targets.Add(full);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(UiLoc.T("枚举旧版程序文件失败：") + ex.Message);
                }
            }

            // 安装器自己管理的文件：即使旧清单里没登记，也要一并收掉（存在才删）
            foreach (var rel in new[]
                     {
                         InstallManifest.FileName,
                         SetupOptions.SetupExeName,
                         SetupOptions.UninstallLinkName + ".lnk",
                     })
            {
                if (InstallManifest.TryResolveInside(installDir, rel, out var full) && File.Exists(full))
                    targets.Add(full);
            }

            // 运行时生成的 API 令牌文件（.api-token-<端口>）属于程序运行产物，卸载时收掉；
            // 只认这个明确前缀，不动用户自己的其他文件。
            try
            {
                if (Directory.Exists(installDir))
                {
                    foreach (var file in Directory.EnumerateFiles(installDir, ".api-token-*", SearchOption.TopDirectoryOnly))
                        targets.Add(file);
                }
            }
            catch { /* 枚举失败不影响卸载 */ }

            foreach (var full in targets)
            {
                try
                {
                    if (!File.Exists(full)) continue;
                    File.Delete(full);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    locked.Add(full);           // 被自己占用（多半是 Uninstall.exe）或仍被别的进程占用
                }
                catch (Exception ex)
                {
                    Log.Warn(UiLoc.T($"删除程序文件失败（{full}）：{ex.Message}"));
                }
            }

            // 删除清理后为空的目录；未选择清除用户数据时，用户目录本身也保留
            RemoveEmptyDirectories(installDir, includeRoot: true, skipUserDataDirs: !purgeData);

            if (locked.Count > 0)
            {
                var dirs = CollectDirectoryCandidates(installDir, skipUserDataDirs: !purgeData);
                ScheduleDeleteFilesAndEmptyDirs(locked, dirs);
            }
        }
        else if (Directory.Exists(installDir))
        {
            Log.Warn(UiLoc.T($"安装目录里没有 Q-Control 程序，不删除其中任何内容（{installDir}）"));
            TryDeleteEmptyDirectory(installDir);
        }
        else
        {
            Log.Info(UiLoc.T("安装目录已不存在，无需删除：") + installDir);
        }

        progress?.Report(new SetupProgress(100, UiLoc.T("卸载完成")));
        if (Directory.Exists(installDir))
            Log.Info(UiLoc.T($"卸载完成：已删除 {removed} 个程序文件；目录中仍有用户数据或非程序文件，已保留：{installDir}"));
        else
            Log.Info(UiLoc.T($"卸载完成：已删除 {removed} 个程序文件，安装目录已清空删除"));
    }

    /// <summary>清除安装目录里属于 Q-Control 用户数据的文件（仅在用户明确勾选「同时删除配置与日志」时调用）。</summary>
    private static void DeleteUserDataInInstallDir(string installDir)
    {
        try
        {
            if (!Directory.Exists(installDir)) return;
            foreach (var file in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
            {
                var rel = Compat.GetRelativePath(installDir, file).Replace('\\', '/');
                if (!IsUserData(rel)) continue;
                try { File.Delete(file); }
                catch (Exception ex) { Log.Warn(UiLoc.T($"删除用户数据失败（{rel}）：{ex.Message}")); }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("清理安装目录用户数据失败：") + ex.Message);
        }
    }

    /// <summary>
    /// 只删**空**目录。用在"用户指的目录里没找到 Q-Control 程序"这条路上：
    /// 空壳可以顺手收掉，里面有东西就一定不是我们该删的（可能是用户自己的文件，
    /// 也可能是他填错了盘符）。
    /// </summary>
    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                Log.Info(UiLoc.T("已删除空目录：") + dir);
            }
            else
            {
                Log.Warn(UiLoc.T("目录非空且不像安装目录，保留原样：") + dir);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T($"删除空目录失败（{dir}）：{ex.Message}"));
        }
    }

    /// <summary>
    /// 安装目录能不能动：`/dir=` 指到一个"不是本程序"的非空目录时直接拒绝。
    ///
    /// 覆盖安装会按上一版清单清理废弃程序文件（无清单旧版只清能确认归属的旧文件），
    /// 这个动作建立在用户输入目录上就必须先验身份 —— 判据与卸载一致
    /// （<see cref="SetupOptions.LooksLikeInstallDir"/>）。只有用户数据/载荷文件的目录仍允许。
    /// </summary>
    private static void EnsureInstallableDir(string dir)
    {
        if (!Directory.Exists(dir)) return;              // 新目录：后面 CreateDirectory

        // 既有安装：按清单/已知旧文件清理，属于正常升级
        if (SetupOptions.LooksLikeInstallDir(dir)) return;

        var keep = Payload.EntryRelativePaths();
        if (keep.Count == 0) return;                     // 读不到清单时 CleanStale 也会跳过

        var strangers = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Compat.GetRelativePath(dir, file).Replace('\\', '/');
            if (keep.Contains(rel) || IsUserData(rel)) continue;
            strangers.Add(rel);
            if (strangers.Count >= 5) break;
        }
        if (strangers.Count == 0) return;                // 空目录 / 只有用户数据或载荷文件

        var sb = new StringBuilder();
        sb.AppendLine("这个目录里已经有别的东西，看起来不是 Q-Control 的安装目录：");
        sb.AppendLine();
        foreach (var s in strangers) sb.AppendLine("  · " + s);
        if (strangers.Count >= 5) sb.AppendLine("  · …");
        sb.AppendLine();
        sb.AppendLine("装到这里会把它们删掉。请换一个空目录（例如 D:\\Program Files\\Q-Control），");
        sb.Append(UiLoc.T("或先把这些文件移走再装。"));
        throw new SetupException(sb.ToString());
    }

    /// <summary>
    /// 0.1.0 的载荷里带了这个占位说明。
    /// 它只是上一版的**程序文件**，升级时该收掉；
    /// 同一个目录里用户真放了自己的工具，那是他的东西，仍然留着。
    /// 只按文件名认这一份，不做"那个目录里全是残留"这类推断。
    /// </summary>
    private const string LegacyHwinfoNote = "把 HWiNFO64.exe 放在这里.txt";

    private static bool IsLegacyHwinfoNote(string rel)
    {
        if (!rel.StartsWith("HWiNFO/", StringComparison.OrdinalIgnoreCase)
            && !rel.StartsWith("tools/HWiNFO/", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = rel.Substring(rel.LastIndexOf('/') + 1);
        return name.Equals(LegacyHwinfoNote, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 无清单旧版本里**能确认属于 Q-Control 旧版程序**的文件：
    ///   · 本版载荷里出现的已知程序文件名（旧版也会有这些文件）；
    ///   · 旧静默启动器 `QControl.Silent.*`、旧安装器副本 `QControl.Setup.*`；
    ///   · 0.1.0 留在 HWiNFO 目录里的说明 txt；
    ///   · 旧自包含布局平铺在根目录或 `bin\` 的 .NET 运行时文件、`zh-Hans\`/`zh-Hant\` 卫星程序集。
    /// 其他名字（用户自己的文件、未知 dll）一律不认，宁可少删。
    /// </summary>
    private static bool IsLegacyProgramFile(string rel, HashSet<string> payloadEntries)
    {
        if (payloadEntries.Contains(rel)) return true;
        if (IsLegacyHwinfoNote(rel)) return true;

        var norm = rel.Replace('\\', '/');
        var lastSlash = norm.LastIndexOf('/');
        var fileName = lastSlash < 0 ? norm : norm.Substring(lastSlash + 1);

        if (lastSlash < 0)
        {
            if (fileName.Equals("QControl.Setup.exe", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("QControl.Setup.exe.config", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("QControl.Setup.pdb", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("QControl.exe.config", StringComparison.OrdinalIgnoreCase))
                return true;
            if (fileName.StartsWith("QControl.Silent.", StringComparison.OrdinalIgnoreCase)) return true;
        }

        // 0.2.x 的旧布局把程序集收进 bin\
        if (norm.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
            && norm.IndexOf('/', 4) < 0
            && (fileName.StartsWith("QControl.", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("BlackSharp.Core.dll", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("DiskInfoToolkit.dll", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("System.Management.dll", StringComparison.OrdinalIgnoreCase)))
            return true;

        return IsLegacyRuntimeFile(norm);
    }

    /// <summary>旧自包含布局里的 .NET / WPF 运行时文件（根目录或 bin\，以及 zh-* 卫星程序集）。</summary>
    private static bool IsLegacyRuntimeFile(string rel)
    {
        var lower = rel.Replace('\\', '/').ToLowerInvariant();
        if (lower.StartsWith("zh-hans/", StringComparison.Ordinal) || lower.StartsWith("zh-hant/", StringComparison.Ordinal))
            return lower.EndsWith(".resources.dll", StringComparison.Ordinal);

        string name;
        if (lower.IndexOf('/') < 0) name = lower;
        else if (lower.StartsWith("bin/", StringComparison.Ordinal) && lower.IndexOf('/', 4) < 0) name = lower.Substring(4);
        else return false;

        if (!name.EndsWith(".dll", StringComparison.Ordinal) && !name.EndsWith(".exe", StringComparison.Ordinal))
            return false;

        return name.StartsWith("system.", StringComparison.Ordinal)
            || name.StartsWith("microsoft.", StringComparison.Ordinal)
            || name.StartsWith("api-ms-win-", StringComparison.Ordinal)
            || name.StartsWith("ext-ms-win-", StringComparison.Ordinal)
            || name.StartsWith("presentation", StringComparison.Ordinal)
            || name.StartsWith("windowsbase", StringComparison.Ordinal)
            || name.StartsWith("uiautomation", StringComparison.Ordinal)
            || name.StartsWith("accessibility", StringComparison.Ordinal)
            || name.StartsWith("mscor", StringComparison.Ordinal)
            || name.StartsWith("netstandard", StringComparison.Ordinal)
            || name.StartsWith("coreclr", StringComparison.Ordinal)
            || name.StartsWith("clrjit", StringComparison.Ordinal)
            || name.StartsWith("hostfxr", StringComparison.Ordinal)
            || name.StartsWith("hostpolicy", StringComparison.Ordinal)
            || name.StartsWith("clrcompression", StringComparison.Ordinal)
            || name.StartsWith("wpfgfx", StringComparison.Ordinal)
            || name.StartsWith("penimc", StringComparison.Ordinal)
            || name.StartsWith("d3dcompiler", StringComparison.Ordinal)
            || name.StartsWith("vcruntime", StringComparison.Ordinal)
            || name.StartsWith("msquic", StringComparison.Ordinal)
            || name.StartsWith("ucrtbase", StringComparison.Ordinal)
            || name.StartsWith("windowsformsintegration", StringComparison.Ordinal)
            || name == "createdump.exe"
            || name == "apphost.exe"
            || name == "singlefilehost.exe";
    }

    /// <summary>
    /// 安装目录里**属于用户、不属于程序**的文件：清理旧版本 / 卸载时必须放过。
    ///
    /// 为什么要这份白名单：安装版把配置放在 `%ProgramData%`，但便携版（以及从便携版转过来用的人）
    /// 会在 exe 旁边留一份 `model.json`、`devices\` 本机档案、日志/历史、用户备份；
    /// 旧版工具目录里则可能放着用户自己的文件。清理是为了收掉上一版的**程序文件** ——
    /// 顺手删掉用户改过的配置、本机档案或备份，就变成"装个新版把数据弄丢了"。
    /// </summary>
    private static bool IsUserData(string rel)
    {
        var r = rel.Replace('\\', '/');

        if (r.Equals("model.json", StringComparison.OrdinalIgnoreCase)
            || r.StartsWith("model.json.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IsUnderTop(r, "devices")      // 本机档案（一键采集 devices\*.json）
            || IsUnderTop(r, "logs")
            || IsUnderTop(r, "history")   // 历史采样档（2026-10-31）：便携版落在 app\history\
            || IsUnderTop(r, "state")
            || IsUnderTop(r, "backup")    // 用户备份目录（多种常见命名）
            || IsUnderTop(r, "backups")
            || IsUnderTop(r, "备份")
            || IsUnderTop(r, "user-backup")
            || IsUnderTop(r, "userdata"))
            return true;

        // 任意位置的常见备份后缀（model.json.bak / *.backup 等）
        var lastSlash = r.LastIndexOf('/');
        var name = lastSlash < 0 ? r : r.Substring(lastSlash + 1);
        if (name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".backup", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".orig", StringComparison.OrdinalIgnoreCase))
            return true;

        // 那个目录里剩下的用户文件留着，但我们自己写的说明 txt 例外（见 IsLegacyHwinfoNote）
        return !IsLegacyHwinfoNote(r)
               && (IsUnderTop(r, "HWiNFO")
                   || IsUnderTop(r, "tools/HWiNFO"));
    }

    private static bool IsUnderTop(string rel, string top)
        => rel.Equals(top, StringComparison.OrdinalIgnoreCase)
           || rel.StartsWith(top + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 目录版白名单：这几个顶层目录（及它们下面）不因为"空了"被删掉。
    ///
    /// ⚠️ 旧版 HWiNFO 目录 **不在**这里：说明 txt 收掉后目录空了就该一起消失，
    ///    否则 0.1.0 升级上来永远留一个空壳（2026-11-30 报的就是这个）。
    ///    目录里还有用户自己的可执行文件时不算空，自然留得住。
    /// </summary>
    private static bool IsUserDataDir(string rel)
    {
        var r = rel.Replace('\\', '/');
        return IsUnderTop(r, "logs")
            || IsUnderTop(r, "history")
            || IsUnderTop(r, "tools")
            || IsUnderTop(r, "devices")
            || IsUnderTop(r, "state")
            || IsUnderTop(r, "backup")
            || IsUnderTop(r, "backups")
            || IsUnderTop(r, "备份")
            || IsUnderTop(r, "user-backup")
            || IsUnderTop(r, "userdata");
    }

    /// <summary>
    /// 逐层删掉**已经为空**的目录（最深优先）。只删空目录，不递归删内容 ——
    /// 目录里还有用户数据/未知文件时 `rd`/Delete 失败，原样保留。
    /// </summary>
    private static void RemoveEmptyDirectories(string rootDir, bool includeRoot, bool skipUserDataDirs,
                                               InstallTransaction? txn = null)
    {
        try
        {
            if (!Directory.Exists(rootDir)) return;

            var dirs = Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories)
                                .OrderByDescending(d => d.Length)
                                .ToList();
            foreach (var dir in dirs)
            {
                var rel = Compat.GetRelativePath(rootDir, dir).Replace('\\', '/');
                if (skipUserDataDirs && IsUserDataDir(rel)) continue;
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        if (txn is not null) txn.RemoveEmptyDir(dir);
                        else Directory.Delete(dir);
                    }
                }
                catch { /* 非空/被占用都正常，留着不影响 */ }
            }

            if (includeRoot)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(rootDir).Any()) Directory.Delete(rootDir);
                }
                catch { /* 非空（有用户数据）或被占用：保留 */ }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("清理空目录失败：") + ex.Message);
        }
    }

    /// <summary>延迟脚本里要尝试 `rd` 的目录（最深优先，最后是安装目录本身）。</summary>
    private static List<string> CollectDirectoryCandidates(string installDir, bool skipUserDataDirs)
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(installDir)) return list;

            foreach (var dir in Directory.EnumerateDirectories(installDir, "*", SearchOption.AllDirectories)
                                          .OrderByDescending(d => d.Length))
            {
                var rel = Compat.GetRelativePath(installDir, dir).Replace('\\', '/');
                if (skipUserDataDirs && IsUserDataDir(rel)) continue;
                list.Add(dir);
            }
            list.Add(installDir);
        }
        catch { /* 拿不到就只删文件 */ }
        return list;
    }

    private static void DeleteTask()
    {
        var rc = RunHidden("schtasks.exe", $"/delete /tn \"\\{SetupOptions.TaskName}\" /f", 20000);
        Log.Info(UiLoc.T($"schtasks /delete 返回 {rc}（0=删掉了，非 0 通常是本来就没有）"));
    }

    private static void DeleteShortcuts(SetupOptions o)
    {
        foreach (var lnk in new[]
                 {
                     Path.Combine(o.ProgramMenuDir, SetupOptions.ShortcutName + ".lnk"),
                     Path.Combine(o.ProgramMenuDir, SetupOptions.UninstallLinkName + ".lnk"),
                     Path.Combine(o.DesktopDir, SetupOptions.ShortcutName + ".lnk"),
                     Path.Combine(o.InstallDir, SetupOptions.UninstallLinkName + ".lnk"),   // 安装目录里那份
                 })
        {
            try
            {
                if (File.Exists(lnk)) { File.Delete(lnk); Log.Info(UiLoc.T("已删除：") + lnk); }
            }
            catch (Exception ex)
            {
                Log.Warn(UiLoc.T($"删除快捷方式失败（{lnk}）：{ex.Message}"));
            }
        }

        // 开始菜单那个文件夹只装我们两个快捷方式：清空后要一起收掉，否则留下一个空壳文件夹
        try
        {
            if (Directory.Exists(o.ProgramMenuDir) && !Directory.EnumerateFileSystemEntries(o.ProgramMenuDir).Any())
            {
                Directory.Delete(o.ProgramMenuDir);
                Log.Info(UiLoc.T("已删除开始菜单文件夹：") + o.ProgramMenuDir);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T($"删除开始菜单文件夹失败（{o.ProgramMenuDir}）：{ex.Message}"));
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); Log.Info(UiLoc.T("已删除目录：") + dir); }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T($"删除目录失败（{dir}）：{ex.Message}"));
        }
    }

    /// <summary>
    /// 等本进程退出后再删掉被占用的程序文件，并逐层收掉因此变空的目录。
    ///
    /// ⚠️ 这里**不能**再用 `rmdir /s /q` 整目录删：安装目录里可能保留着用户数据
    ///    （model.json / devices\ / 备份 / 自己放的工具）。脚本只删清单里没删掉的那几个
    ///    文件，然后对目录逐个执行不带 `/s` 的 `rd` —— 只删空目录，目录里还有任何
    ///    用户文件时 `rd` 失败、原样保留。
    ///
    /// 三个坑同以前：
    ///   1. 不能用 `timeout /t 2`（无控制台的 cmd 里立刻返回），用 ping 等 1 秒。
    ///   2. 不能只删一次：用户可能停在「卸载完成」页占着 Uninstall.exe；轮询重试到
    ///      这些文件真的消失（上限约 60 秒）。
    ///   3. 脚本工作目录不能落在待删目录里（见 <see cref="StartDetachedScript"/>）。
    /// </summary>
    private static void ScheduleDeleteFilesAndEmptyDirs(IReadOnlyCollection<string> files, IReadOnlyCollection<string> dirs)
    {
        var body = new StringBuilder();
        body.Append("for /l %%i in (1,1,60) do (\r\n");
        foreach (var f in files) body.Append($"  del /f /q {Quote(f)} 2>nul\r\n");
        foreach (var d in dirs) body.Append($"  rd {Quote(d)} 2>nul\r\n");
        // 所有被占用的文件都消失后就可以收工（用户数据占着目录时 rd 会自然失败并保留）
        body.Append("  if not exist ");
        for (var i = 0; i < files.Count; i++)
        {
            if (i > 0) body.Append(" if not exist ");
            body.Append(Quote(files.ElementAt(i)));
        }
        body.Append(" goto qc_done\r\n");
        body.Append("  ping -n 2 127.0.0.1 >nul\r\n");          // 等 1 秒再试（ping 比 timeout 可靠）
        body.Append(")\r\n");
        body.Append(":qc_done\r\n");
        foreach (var d in dirs) body.Append($"rd {Quote(d)} 2>nul\r\n");
        body.Append("del /f /q \"%~f0\"\r\n");
        body.Append("rd \"%~dp0\" 2>nul\r\n");

        StartDetachedScript("qcontrol-uninstall-", "@echo off\r\n" + body);
        Log.Info(UiLoc.T($"已安排退出后删除 {files.Count} 个占用中的程序文件，并清理 {dirs.Count} 个空目录（每秒重试，最多约 60 秒）"));
    }

    /// <summary>
    /// 本进程退出后再删这批文件（现在删不掉 = 被自己占用）。升级安装时用来收掉上一版
    /// 清单里已废弃、但此刻仍被占用的文件。
    ///
    /// 同样是"重试到删掉为止"：`timeout` 在无窗口 cmd 里不可用（见
    /// <see cref="ScheduleDeleteFilesAndEmptyDirs"/>），只删一轮的话，还握着句柄的那几个
    /// 文件会一直留在安装目录里，与新版混在一起。
    /// </summary>
    private static void ScheduleDeleteFiles(IReadOnlyCollection<string> files)
    {
        var body = new StringBuilder();
        body.Append("for /l %%i in (1,1,15) do (\r\n");
        foreach (var f in files) body.Append($"  del /f /q {Quote(f)} 2>nul\r\n");
        body.Append("  ping -n 2 127.0.0.1 >nul\r\n");
        body.Append(")\r\n");
        body.Append("del /f /q \"%~f0\"\r\n");
        body.Append("rd \"%~dp0\" 2>nul\r\n");

        StartDetachedScript("qcontrol-cleanup-", "@echo off\r\n" + body);
        Log.Info(UiLoc.T($"已安排退出后删除 {files.Count} 个占用中的旧文件（每轮重试，最多约 15 秒）"));
    }

    /// <summary>
    /// 把路径包成批处理里的双引号参数，并**转义 `%`**。
    ///
    /// `cmd.exe` 在双引号内照样展开 `%VAR%`：安装目录 / 旧文件名里只要有一个 `%`，
    /// 脚本执行的就是另一条命令（`%TEMP%` 会被替换成临时目录，`%"` 之类的组合还可能把
    /// 引号提前闭合）。批处理里字面 `%` 的写法是 `%%` —— 这是唯一可靠的做法，
    /// 别指望 `^` 或引号能挡住它（2026-12-06 审查 S5）。
    /// </summary>
    private static string Quote(string path) => "\"" + path.Replace("%", "%%") + "\"";

    /// <summary>
    /// 延迟清理脚本的落点：`%ProgramData%\Q-Control\setup-tmp\`，并且**只给管理员/SYSTEM 写权限**。
    ///
    /// 为什么不再用 `Path.GetTempPath()`（2026-12-06 审查 S5）：那个目录当前用户可写，
    /// 而脚本最后由**管理员**的 cmd.exe 执行、且 cmd 是逐行重读磁盘的 ——
    /// 低权限进程在轮询窗口里改一下文件，就等于拿到一段管理员执行的代码。
    /// 这里先建目录、再用 icacls 断开继承并只授 SYSTEM + Administrators 完全控制，
    /// 本机其他用户对脚本连写都写不进去。加固失败也继续（至少不在 %TEMP% 里）。
    /// </summary>
    private static string ScriptDir(string? runId = null)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();     // 极端兜底
        var dir = Path.Combine(root, "Q-Control", "setup-tmp");

        // ProgramData\Q-Control 对普通用户是可写的。若 setup-tmp 被预先换成联接点，
        // 提权的 icacls 与后面的脚本写入都会落到攻击者指定的位置 ⇒ 提权执行他的代码。
        Directory.CreateDirectory(dir);
        RejectLink(dir);

        // S-1-5-18 = SYSTEM，S-1-5-32-544 = Administrators（SID 不随系统语言变）
        var rc = RunHidden("icacls.exe",
            $"\"{dir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F /C /Q", 15000);
        if (rc != 0) Log.Warn(UiLoc.T($"清理脚本目录加固失败（icacls 返回 {rc}）：{dir}"));
        if (runId is null) return dir;

        // ⚠️ 每次脚本独占一层随机子目录。脚本结尾的 rd "%~dp0" 只删自己这一层：
        // 共用一层时，删安装目录的脚本与删占用文件的脚本并发，先结束的那个会把
        // 另一个仍在逐行读取的脚本所在目录删掉，后一个常常半路停住、清理没做完。
        var run = Path.Combine(dir, "run-" + runId);
        Directory.CreateDirectory(run);
        RejectLink(run);
        return run;
    }

    /// <summary>路径已经是链接 / 联接点就拒绝（提权进程不能顺着它写脚本）。</summary>
    private static void RejectLink(string path)
    {
        if ((new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new SetupException(UiLoc.T("清理脚本目录被换成了符号链接 / 联接点，已拒绝写脚本：") + path);
    }

    /// <summary>写一个临时 .cmd 并在隐藏窗口里放它自己跑（脚本末尾会把自己也删掉）。</summary>
    private static void StartDetachedScript(string prefix, string content)
    {
        try
        {
            var id = Guid.NewGuid().ToString("N");
            var dir = ScriptDir(id);
            var cmd = Path.Combine(dir, prefix + id + ".cmd");
            // 加固之后再核一次：目录在检查与写盘之间被人换成链接的窗口里，宁可不写。
            RejectLink(dir);
            File.WriteAllText(cmd, content, Encoding.Default);   // cmd.exe 认的是 OEM 代码页

            var psi = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                // ⚠️ 工作目录必须挪出安装目录。卸载器是从安装目录里双击起来的，不指定的话
                //    cmd 继承它的 CWD —— 而"当前目录落在某个目录里"会让该目录**无法删除**
                //    （rmdir 报"另一个程序正在使用此文件"，哪怕里面一个文件都不剩）。
                //    取脚本目录的**上一级**：脚本末尾要 `rd` 掉自己那一层，
                //    当前目录落在里面的话连空目录都收不掉。
                WorkingDirectory = Path.GetDirectoryName(dir) ?? dir,
                Arguments = $"/c \"{cmd}\"",
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("安排后台清理失败：") + ex.Message);
        }
    }

    // ================================================================ 停止实例

    /// <summary>
    /// 让正在运行的控制中心**自己**退出。
    ///
    /// ⚠️ 优先用 `/api/app/quit` 让程序自己把风扇交回去 —— `taskkill /F` 会跳过 on_quit。
    /// 但用户机器上确实存在「请求退出也不退」的僵死实例（2027-01-02：v0.5.2 更新下载
    /// 无限递归把栈打爆，进程半僵，任务管理器强杀成了唯一的路）。对这种实例等下去只是
    /// 把安装卡死，所以等满 <paramref name="wait"/> 仍没退时**自动升级为强制结束**：
    ///
    /// · 只按 PID 杀主实例，风扇恢复代理留在名单外 —— 主进程一死，它会把风扇交回
    ///   EC 固件再自行退出（v0.3.5 起常驻，兜底正是为这一刻准备的）；
    /// · 区分不了代理时按映像名全杀：风扇可能停在最后转速，新版启动会按租约恢复，
    ///   比让安装永远卡死强；
    /// · 明确拒绝退出的（`ok:false`，如交回风扇失败被拦下）仍然不杀，如实报原因 ——
    ///   那是活着的程序在说「现在不能退」，杀了风扇就没人管。
    ///
    /// 返回 false 时 <paramref name="reason"/> 说明原因。
    /// </summary>
    public static bool StopRunning(TimeSpan wait) => StopRunning(wait, out _);

    public static bool StopRunning(TimeSpan wait, out string? reason)
    {
        reason = null;
        if (!AnyRunning()) return true;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var resp = http.PostAsync($"http://127.0.0.1:{SetupOptions.Port}/api/app/quit", null)
                              .GetAwaiter().GetResult();
            var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            // 主程序拒绝退出时回 200 + ok:false（还带原因）：再等也不会退，直接如实报出来。
            if (LooksRefused(body, out var why))
            {
                reason = why ?? UiLoc.T("控制中心拒绝退出");
                Log.Warn(UiLoc.T("控制中心拒绝退出：") + reason);
                return false;
            }
            Log.Info(UiLoc.T("已请求控制中心退出（/api/app/quit）"));
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("请求退出失败（可能端口被改过）：") + ex.Message);
        }

        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline)
        {
            if (!AnyRunning()) return true;
            Thread.Sleep(250);
        }
        if (!AnyRunning()) return true;

        // 等满仍没退：能走到这里的都是「请求送达了却退不动」或「请求都送不到」的僵死实例。
        ForceKillStale();

        // 主进程被杀后风扇恢复代理要交回风扇再退出，多给它一点时间。
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (!AnyRunning()) return true;
            Thread.Sleep(250);
        }

        reason = UiLoc.T($"等了 {wait.TotalSeconds:F0} 秒控制中心还没有退出，自动结束也没有成功；"
                         + UiLoc.T("请在任务管理器结束 QControl 后重试"));
        Log.Warn(reason);
        return false;
    }

    /// <summary>
    /// 强制结束无响应的主实例。按 PID 精确杀（WMI 查命令行区分代理）；WMI 不可用时
    /// 退回按映像名全杀 —— 宁可让新版启动后再恢复风扇，也不能让僵进程永远挡着安装。
    /// </summary>
    private static void ForceKillStale()
    {
        var exeName = Path.GetFileName(SetupOptions.MainExe);
        try
        {
            var targets = InstallerProcessFilter.KillTargets(QueryProcesses(exeName));
            if (targets.Count == 0)
            {
                Log.Warn(UiLoc.T("没有找到可结束的主进程（只剩风扇恢复代理，等它交回后自行退出）"));
                return;
            }
            foreach (var pid in targets)
                RunHidden("taskkill.exe", $"/F /PID {pid}", 10000);
            Log.Warn(UiLoc.T("控制中心长时间没有退出，已强制结束（风扇恢复代理会交回风扇后自行退出）"));
        }
        catch (Exception ex)
        {
            // 查不了命令行（WMI 受损等）：退回按映像名全杀，代理的兜底交给新版启动恢复
            Log.Warn(UiLoc.T("无法区分风扇恢复代理（") + ex.Message + UiLoc.T("），改为按映像名结束"));
            RunHidden("taskkill.exe", $"/F /IM {exeName}", 10000);
        }
    }

    /// <summary>列出同名实例的 (pid, 命令行)。命令行读不到时为 null（会按主实例处理）。</summary>
    internal static IReadOnlyList<(int Pid, string? CommandLine)> QueryProcesses(string exeName)
    {
        var result = new List<(int, string?)>();
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = \"" + exeName + "\"");
        foreach (var o in searcher.Get())
        {
            using var mo = o;
            var pid = Convert.ToInt32(mo["ProcessId"], System.Globalization.CultureInfo.InvariantCulture);
            var cmd = mo["CommandLine"] as string;
            result.Add((pid, cmd));
        }
        return result;
    }

    /// <summary>`/api/app/quit` 的响应是不是「明确拒绝退出」：只认 ok:false，并把 error 原文取出来。</summary>
    private static bool LooksRefused(string? body, out string? why)
    {
        why = null;
        if (string.IsNullOrEmpty(body)) return false;
        if (!Regex.IsMatch(body, "\"ok\"\\s*:\\s*false")) return false;

        var m = Regex.Match(body, "\"error\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        if (m.Success)
        {
            try { why = Regex.Unescape(m.Groups[1].Value); }
            catch { why = m.Groups[1].Value; }
        }
        return true;
    }

    /// <summary>
    /// 有没有在跑的控制中心。`Process.GetProcessesByName` 返回的每只都持有句柄，
    /// 这里要一并释放 —— 轮询循环 10 秒能调 40 次，不释放就是一堆等终结器回收的句柄
    /// （2026-11-23 审查）。只取个数，不碰进程本身。
    /// </summary>
    private static bool AnyRunning()
    {
        var procs = Process.GetProcessesByName("QControl");
        try
        {
            return procs.Length > 0;
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    /// <summary>
    /// **主实例**还活着吗（排除风扇恢复代理）？给重启后的存活确认用：
    /// 代理同名（`--fan-recovery-agent`），只看进程名会把「代理还没退」当成「主程序还在」，
    /// 从而错过该修运行时的时机。
    /// </summary>
    internal static bool MainInstanceAlive()
    {
        try
        {
            var exeName = Path.GetFileName(SetupOptions.MainExe);
            return InstallerProcessFilter.KillTargets(QueryProcesses(exeName)).Count > 0;
        }
        catch
        {
            // WMI 不可用：退回按进程名，宁可不干预也别误修
            return AnyRunning();
        }
    }

    // ================================================================ 杂项

    /// <summary>跑一个不弹窗的命令，返回退出码（拿不到进程时返回 -1）。</summary>
    public static int RunHidden(string exe, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return -1;

            // ⚠️ 必须先**异步**把两个管道排空，再等退出。
            //    旧写法是先 `ReadToEnd()` 再 `WaitForExit(timeout)`：
            //      · `ReadToEnd` 在子进程不退出时永不返回 ⇒ 后面的超时形同虚设；
            //      · stdout 读完了但 stderr 写满 4 KB 管道时会互等 ⇒ 死锁。
            //    真实触发场景：`icacls /T /C` 在大量拒绝项上狂写 stderr、`schtasks` 被组策略挂住。
            //    症状是安装向导停在「正在初始化配置目录…」永远不动，而此时目录已经被覆盖 —— 半装状态。
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { /* 已经退了 */ }
                Log.Warn(UiLoc.T($"{exe} 超时（{timeoutMs} ms），已终止"));
                return -1;
            }

            var stdout = so.GetAwaiter().GetResult();
            var stderr = se.GetAwaiter().GetResult();
            if (stdout.Trim().Length > 0) Log.Info($"{exe}: {stdout.Trim()}");
            if (stderr.Trim().Length > 0) Log.Warn($"{exe}: {stderr.Trim()}");
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T($"{exe} 执行失败：{ex.Message}"));
            return -1;
        }
    }
}
