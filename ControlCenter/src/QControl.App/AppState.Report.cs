using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.App.HotKey;
using QControl.App.Mem;
using QControl.App.Osd;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Nvml;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// AppState 分片：**硬件档案、机器报表、重启**。
/// `/api/hardware`、`/api/device/report`、`/api/identity`、导出机器报告、延时重启，以及 Dispose。
/// </summary>
public sealed partial class AppState
{
    /// <summary>`/api/model` 的响应体。</summary>
    public JsonObject ModelView() => _model.View(Current.Summary());

    /// <summary>
    /// `GET /api/hardware`。采集要跑十几条 WMI 查询（八组并行后实测 ~120 ms），同步做会让
    /// 这个 GET 卡住；而且它开机后基本不变，采一次就够。
    ///
    /// 所以：**没采过就起后台线程采，这一帧先回 busy**，界面显示「读取中…」并轮询；
    /// 点「刷新」走 `POST /api/hardware/refresh`。
    ///
    /// 首次请求等全量帧就绪后再采，避免打开其他页面就加载硬件档案依赖。
    /// </summary>
    public JsonObject HardwareInfo()
    {
        JsonObject? snap;
        lock (_hwLock) snap = _hwProfile;

        // ⚠️ 非采集期间也要带 `busy:false`：早先实现那边这个键一直存在，
        //    缺了界面拿不到"采集结束"的信号（P7 A/B 对账时抓到的字段缺口）。
        if (snap is not null && !_hwBusy)
        {
            var copy = (JsonObject)snap.DeepClone();
            copy["busy"] = false;
            return copy;
        }
        if (!_hwBusy)
        {
            if (_frame is { Full: true, Failed: false } frame)
                StartHardwareCollection(frame.Node, force: false);
            else if (!_hardwareRequested || !FullSnapshotDue())
            {
                // 合并轮询需求。首帧失败时，后续请求仍可重新拉起全量采样。
                _hardwareRequested = true;
                DemandFullSnapshot();
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["busy"] = true,
            ["at"] = snap?["at"]?.DeepClone(),
            // ⚠️ 必须 DeepClone：这些节点已经挂在 snap 上了，
            //    直接挂进新对象会抛 "The node already has a parent"。
            ["groups"] = snap?["groups"]?.DeepClone() ?? new JsonArray(),
        };
    }

    private MachineOdmInfo? _odm;
    private bool _odmProbed;

    /// <summary>
    /// 综合模具厂判定（"广达" / "清华同方" / "比亚迪" / …），给关于页提示"本机是不是广达模具、是什么模具"。
    /// 两条证据：SMBIOS 整机厂（<see cref="Identity"/>，认得出同方 / 比亚迪）+ 显卡 ODM
    /// （硬件档案缓存那行，或现场读一条 <c>Win32_VideoController.PNPDeviceID</c>），交给
    /// <see cref="MachineOdm.Resolve"/> —— 整机厂优先，显卡 ODM 兜底。
    ///
    /// 关于页是概览页，不能为了一句提示触发八组硬件档案预热；身份和显卡 ID 都是单条只读查询，
    /// 结果进程内只算一次。读不到给 <see cref="OdmVerdict.Unknown"/>，界面不提示、不假装知道。
    /// </summary>
    public MachineOdmInfo CachedOdm()
    {
        if (_odmProbed) return _odm!;
        var smbios = Identity();
        var sysVendor = smbios["system_vendor"]?.ToJsonString();
        var boardVendor = smbios["board_vendor"]?.ToJsonString();
        // JsonValue 的 ToJsonString 带引号，解成纯字符串再比对
        static string? Unquote(string? s)
        {
            if (s is null) return null;
            try { return System.Text.Json.JsonSerializer.Deserialize<string>(s); }
            catch { return null; }
        }
        var gpuOdm = GpuOdmFromHardwareCache() ?? GpuOdmFromWmi();
        _odm = MachineOdm.Resolve(Unquote(sysVendor), Unquote(boardVendor), gpuOdm);
        _odmProbed = true;
        return _odm!;
    }

    private string? GpuOdmFromWmi()
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher(
                "SELECT PNPDeviceID FROM Win32_VideoController WHERE PNPDeviceID LIKE 'PCI%'");
            using var rows = s.Get();
            foreach (System.Management.ManagementObject mo in rows)
            {
                using (mo)
                {
                    var pnp = mo["PNPDeviceID"] as string;
                    var name = GpuOdm.NameOf(pnp);
                    if (name != GpuOdm.Unknown) return name;
                }
            }
        }
        catch { /* 读不到就当不知道，不影响关于页 */ }
        return null;
    }

    private string? GpuOdmFromHardwareCache()
    {
        JsonObject? snap;
        lock (_hwLock) snap = _hwProfile;
        if (snap?["groups"] is not JsonArray groups) return null;
        foreach (var g in groups)
        {
            if (g?["id"]?.ToJsonString() is not { } gid || gid != "\"gpu\"") continue;
            if (g["rows"] is not JsonArray rows) continue;
            foreach (var row in rows)
            {
                if (row?["k"]?.ToJsonString() is not { } k || k != "\"显卡 ODM\"") continue;
                var v = row["v"]?.ToJsonString();
                if (v is null) return null;
                try { return System.Text.Json.JsonSerializer.Deserialize<string>(v); }
                catch { return null; }
            }
        }
        return null;
    }

    private volatile bool _hardwareRequested;

    public bool RefreshHardware(bool force = false)
    {
        if (_hwBusy) return false;
        return StartHardwareCollection(HasCachedStatus ? CachedFullStatus() : null, force);
    }

    private bool StartHardwareCollection(JsonObject? status, bool force)
    {
        lock (_hwLock)
        {
            _hardwareRequested = false;
            if (_hwBusy || (_hwProfile is not null && !force)) return false;
            _hwBusy = true;
        }

        var t = new Thread(() =>
        {
            try
            {
                var snap = HardwareProfile.Collect(_model, status);
                lock (_hwLock) _hwProfile = snap;
            }
            catch { /* 采集失败：保留旧结果，下轮再试 */ }
            finally { lock (_hwLock) _hwBusy = false; }
        })
        { IsBackground = true, Name = "hwprofile" };
        try { t.Start(); }
        catch
        {
            lock (_hwLock) _hwBusy = false;
            throw;
        }
        return true;
    }

    /// <summary>
    /// `GET /api/device`：完整机型报告。
    /// 身份只采一次就缓存 —— `identify()` 在早先实现也是进程级缓存，
    /// 而且它读注册表（十来次 RegOpenKey）没必要每次请求都跑。
    /// </summary>
    public JsonObject DeviceReport()
    {
        var dev = Current;
        var ident = Identity();

        // identity 那一段不是把 ident 原样丢给界面：`vendor_registry` 内部是
        // {项目号: bool}、`wmi_classes` 也是，界面要的是"命中了哪些"的列表。
        var reg = new JsonArray();
        if (ident["vendor_registry"] is JsonObject vr)
            foreach (var (k, v) in vr)
                if (v?.GetValue<bool>() == true) reg.Add(k);

        var wmi = new JsonObject();
        if (ident["wmi_classes"] is JsonObject wc)
            foreach (var (k, v) in wc)
                wmi[k] = v?.GetValue<bool>() == true;

        var identity = new JsonObject
        {
            ["system_vendor"] = ident["system_vendor"]?.DeepClone(),
            ["system_product"] = ident["system_product"]?.DeepClone(),
            ["system_family"] = ident["system_family"]?.DeepClone(),
            ["board_vendor"] = ident["board_vendor"]?.DeepClone(),
            ["board_product"] = ident["board_product"]?.DeepClone(),
            ["bios_vendor"] = ident["bios_vendor"]?.DeepClone(),
            ["bios_version"] = ident["bios_version"]?.DeepClone(),
            ["acpi_pnp0c14"] = ident["acpi_pnp0c14"]?.DeepClone(),
            ["wmi_classes"] = wmi,
            ["vendor_registry"] = reg,
        };

        var profiles = new JsonArray();
        foreach (var p in DeviceResolver.AllProfiles)
            // DeviceProfile 没有强类型 Name/Verified —— 从 Raw 里取。
            // （它只强类型化了匹配要用的字段，其它保持原样透传。）
            profiles.Add(new JsonObject
            {
                ["id"] = p.Id,
                ["name"] = p.Raw["name"]?.GetValue<string>() ?? p.Id,
                ["verified"] = p.Raw["verified"]?.GetValue<bool>() ?? false,
                ["priority"] = p.Priority,
            });

        var outObj = new JsonObject
        {
            ["identity"] = identity,
            ["device"] = dev.View(),
            ["profiles"] = profiles,
            // EC 自己报的几件事（只读）：型号 SKU、固件能力等级、固件默认曲线编号。
            // 适配别的机型时这三条最省事 —— 不用等谁来猜"这台固件认不认自定义风扇"。
            ["ec"] = EcSelfReport(),
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        };

        // 写不了的时候**必须说明为什么**，否则界面只能干瞪眼。
        if (!dev.WritesAllowed)
        {
            outObj["warning"] = !dev.EcCapable
                ? "本机没有可用的 EC 命令表 —— 控制中心不会向 EC 写入任何东西。"
                : !dev.MachineTrusted
                    ? $"此机型（{dev.Name}）尚未完成适配：EC 读写已停用（读取亦不执行）。"
                      + "请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序启用。"
                    : dev.ProfileWrites
                        ? "EC 写入已在设置页「EC 控制」里关闭 —— 只做只读展示。"
                        : $"这台机器用的是本机采集出来的档案（未复核）—— EC 写入默认关闭，"
                          + "可在设置页「EC 控制」里打开。";
        }

        return outObj;
    }

    /// <summary>
    /// EC 自报的三项（全只读）：`sku` / `fw_iface` + `fw_caps` / `fan_default`。
    ///
    /// 为什么单独成段而不并进 <c>device</c>：`device` 是**档案说的**（这台该是什么样），
    /// 这一段是**固件自己说的**（这台实际报什么）。两者打架时（SKU 与档案的
    /// `fans_by_sku` 不符、固件说不支持自定义风扇而档案说支持）就是一个明确的适配线索。
    ///
    /// ⚠️ 读不到就**不写该键**，绝不填 0 或 false —— 0 也是合法 SKU / 等级，
    /// 界面拿它当"固件说不支持"就会得出反向结论。
    /// </summary>
    private JsonObject EcSelfReport()
    {
        var ec = new JsonObject();
        if (!Current.EcCapable) return ec;

        try
        {
            if (_ec.ProbeSkuOnce() is { } sku) ec["sku"] = sku;
            if (_ec.FwIface is { } fw)
            {
                ec["fw_iface"] = fw;
                // 三项能力的判据照抄原厂（见 FwIfaceCaps 的注释），只当证据，不用来开关界面。
                ec["fw_caps"] = FwIfaceCaps.From(fw).ToJson();
            }
        }
        catch { /* 探测本身失败：留空，让界面按"读不到"处理 */ }

        // 固件默认曲线编号：与 SKU / 风扇路数互相印证的一票，读不到就不写
        try
        {
            var fd = _ec.ReadFanDefaultCurve();
            ec["fan_default"] = new JsonObject { ["id"] = fd["id"]?.DeepClone() };
        }
        catch { /* 没声明这条命令 / EC 忙：缺这一项 */ }

        return ec;
    }

    // ================================================================ 机型适配报告

    /// <summary>程序版本（「关于」页与适配报告同一来源；SourceLink 的 "+abc1234" 后缀去掉）。</summary>
    public static string AppVersion { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var asm = typeof(AppState).Assembly;
        var ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? asm.GetName().Version?.ToString()
                  ?? "未标注";
        var plus = ver.IndexOf('+');
        return plus > 0 ? ver[..plus] : ver;
    }

    /// <summary>
    /// 身份指纹（注册表 + SMBIOS + 可选 `root\WMI` 类探测）。
    ///
    /// 进程内缓存：读十来次注册表，没必要每次请求都跑。`deep: true` 表示"连 WMI 兼容类也探"
    /// （100~300 ms）—— 只有适配报告需要它，别在启动路径上用。
    ///
    /// ⚠️ **出口必须 `DeepClone()`**（2026-11-08 真机踩到）：缓存里的 `JsonObject` 只要被
    ///    调用方塞进另一个 `JsonObject`（报告就是 `report["identity"] = …`），它就**有父亲了**；
    ///    下一次再往别的对象里塞，会直接抛
    ///    `InvalidOperationException: The node already has a parent`。
    ///    症状极具误导性：**第二次**导出机型报告必然是 500，第一次好好的。
    ///    所以规矩是「缓存的节点永远不许出缓存」，不是在这儿补一次克隆。
    /// </summary>
    public JsonObject Identity(bool deep = false)
    {
        if (_ident is { } cached && (!deep || (cached["wmi_classes"] as JsonObject)?.Count > 0))
            return (JsonObject)cached.DeepClone();

        // ⚠️ 新采出来的这份**同样**要克隆再交出去。旧写法 `return _ident = Collect()`
        //    让缓存与调用方拿着同一个节点：调用方一把它塞进 report，缓存里的 _ident
        //    就跟着有了父亲，之后被改、或被挂到别处都会污染缓存。规矩是
        //    「缓存的节点永远不许出缓存」，命中分支和新建分支一个都不能漏。
        _ident = MachineIdent.Collect(deep);
        return (JsonObject)_ident.DeepClone();
    }

    /// <summary>
    /// `POST /api/app/machine-report`：采一份「机型适配报告」（见 <see cref="MachineReport"/>）。
    ///
    /// <paramref name="save"/> = true 落盘成 `logs/adopt-*.json` + `.txt`；false 只在响应里
    /// 带回全文（界面「复制到剪贴板」用，不产生垃圾文件）。
    ///
    /// ⚠️ **慢**（注册表盲扫 + 几条 EC 往返 + 硬件档案 ≈ 1~2 s），调用方必须放后台线程。
    /// ⚠️ 采集全程只读：不写 EC、不改配置。哪段采不到会写进 `text` 的「采集说明」，不编数据。
    /// </summary>
    public JsonObject ExportMachineReport(bool save)
    {
        var report = MachineReport.Collect(this, AppVersion);
        var text = MachineReport.ToText(report);

        var outObj = new JsonObject { ["ok"] = true, ["text"] = text };

        if (save)
        {
            try
            {
                var files = MachineReport.Save(LogDirectory, report, text);
                outObj["files"] = new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
                outObj["file"] = Path.GetFileName(files[0]);
                outObj["dir"] = LogDirectory;
            }
            catch (Exception e)
            {
                outObj["ok"] = false;
                outObj["error"] = "报告写不进 logs 目录：" + e.Message;
            }
        }
        return outObj;
    }

    // ================================================================ 分段

    /// <summary>
    /// `POST /api/app/machine-report` 的 `adopt:true`：**一键机型档案采集**
    /// （见 <see cref="MachineAdopt"/> 与 <see cref="MachineReport"/>）。
    ///
    /// 一次点击做完四件事：多帧采样（约 20 秒）、自动标定 layout 偏移、
    /// **验证性能档与键盘背光的写入**（约 5 秒，写前读原值、写完恢复）、
    /// 把 `devices/&lt;id&gt;.json` 写进本机用户档案目录（与 model.json 同级）。
    ///
    /// <paramref name="probe"/> = false 就是"只读采集"：一个字节都不往 EC 写，
    /// 包里的写入证据那段如实写"没验"（用户只想要读数时用这个）。
    ///
    /// ⚠️ **更慢**（30 秒上下），必须放后台线程。
    /// ⚠️ 写完**不会立刻生效**：Device 已经跟着 EcHal / 风扇引擎一路造下去了，
    ///    换档案要重建整条链。所以结果里 `needs_restart=true`，界面必须如实说"重启后生效"。
    /// </summary>
    public JsonObject ExportMachineProfile(int seconds, bool probe = false, int observeSeconds = 0)
    {
        // 上一轮取消/提前结束时留下的标志不能带进这一轮 —— 否则新采集会在第一个
        // 阶段边界就被当成"用户又点了取消"（2026-12-06）。
        ResetObserveStop();

        // 原厂在跑 ⇒ 采不了：这条流程的前半段（读机型 / 采样 / 写验证 / 加负载）全要读写 EC，
        // 而闸门此刻把通道整个让给了原厂（见 EcContention）。界面会先弹「退出原厂」那道门，
        // 这里是兜底 —— 直接跑接口（脚本 / 旧界面）也不能采出个空包。
        if (EcContended)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "原厂控制中心正在运行：EC 通道已经让给它了，采集要先独占 EC 做偏移标定。"
                            + "请先在设置 ›「原厂软件」点「立即退出」，再点采集"
                            + "（标定完会提示你重新打开原厂，做引导那一段）。",
            };
        }

        // 引导小窗**从这一刻**就叫起来（2026-11-14）：点下按钮后还有 30 多秒在读机型 /
        // 采样 16 帧 / 读显卡模式，这段旧实现里什么都没有 —— 用户以为程序还没开始，
        // 去原厂里翻别的页面，等小窗冒出来时人已经不在状态了（真机复现：他把"打开原厂
        // 控制中心"当成唯一要做的动作，剩下 150 秒一步没点，到点按没做到收尾）。
        // Warmup 段只显示进度、不接受标记，观察真开始时由 Guide.Start 接过去。
        var withGuide = observeSeconds > 0;
        if (withGuide) Guide.BeginWarmup();

        // 采集是「看这台机器自己怎么转」，前提是**我们不要在写**。
        // 自定义风扇开着时，曲线会在整个采样期按温度写 UFA —— 采集看到的转速全是它写出来的：
        // 哪一路跟 CPU、SYS 有没有第三路、转速偏移的高低位，全部变成"我们的曲线在干什么"。
        // 更糟的是万一它把某一路压在下限甚至停转，靠转速的判据会直接判不出来，
        // 而用户在界面上看不出原因（只会觉得"采了个空包"）。
        // 所以：采集前先交回固件，采完再恢复用户原来的状态。
        var curveWasRunning = _fan.Running;
        if (curveWasRunning)
        {
            var stop = _fan.Stop(release: true);
            var released = stop["released"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) ? rb : (bool?)null;
            if (released == true)
                Console.WriteLine(Loc.T("[adopt] 自定义风扇已暂停并交回 EC 固件（采完自动恢复，转速由固件自己调）"));
            else
                Console.Error.WriteLine(Loc.T("[adopt] 自定义风扇已暂停，但交回固件没成功（")
                    + (Str(stop["last_error"]) ?? Loc.T("原因未知"))
                    + Loc.T("）—— 采集期间风扇可能停在原转速，靠转速的判据会打折"));
        }

        try
        {
            return MachineAdopt.Collect(this, AppVersion, seconds, probe, observeSeconds,
                                        stage =>
                                        {
                                            _adoptStage = stage;
                                            Guide.NoteStage(stage);
                                        },
                                        step => _adoptStep = step);
        }
        finally
        {
            // 先把风扇还给用户原来的状态，再收尾 —— 恢复失败也照样往下走（不能因为风扇
            // 没接回来就把整包采集结果丢掉；30 秒后 HealFanCurve 还会自己接一次）。
            if (curveWasRunning && !_fan.Running)
            {
                try
                {
                    var back = _fan.Start();
                    Console.WriteLine(back["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var okb) && okb
                        ? Loc.T("[adopt] 采集结束，自定义风扇已恢复")
                        : Loc.T("[adopt] 采集结束，自定义风扇恢复失败：") + (Str(back["error"]) ?? Loc.T("未知原因")));
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Loc.T("[adopt] 恢复自定义风扇失败：") + e.Message);
                }
            }

            _adoptStage = null;         // 采完/失败都清空：界面靠"null = 没在采"收尾
            _adoptStep = 0;
            Guide.End();                // 失败在半路时别把小窗钉在屏幕上（End 幂等）
        }
    }

    /// <summary>
    /// 采集进行到**第几段**（1..<see cref="MachineAdopt.StepNames"/>.Length，0 = 没在采）。
    /// 界面据此画分段进度 —— 段是后端真实的段边界，不是把总时长平均切开凑的百分比。
    /// </summary>
    public int AdoptStep => _adoptStep;

    private volatile int _adoptStep;

    /// <summary>
    /// 采集进行到哪一步（界面直接读，不走 HTTP —— 本来就在同一个进程里）。
    /// null = 没在采集。**只写阶段名，不写百分比**：那些数字编不出来，编出来就是骗人。
    /// </summary>
    public string? AdoptStage => _adoptStage;

    private volatile string? _adoptStage;

    /// <summary>
    /// 一键采集是不是正在跑。**整条链是单例状态**（Guide 会话、写窗口、风扇曲线起停、
    /// 负载线程都是进程级的），两轮重叠会互相踩：先结束的那轮 `Guide.End()` 会把还在观察的
    /// 引导窗关掉、`_adoptStage` 被清成"没在采"，两轮写验证还会互相读改写 APMD。
    ///
    /// 入口用 <see cref="BeginAdopt"/> 抢（原子），风扇卡死自救也读它 —— 采集自己会
    /// `Stop(release:false)` 把转速钉住，那段时间判"卡死"必然是误报（2026-11-23 审查）。
    /// </summary>
    public bool Adopting => Volatile.Read(ref _adoptBusy) != 0;

    /// <summary>抢采集权；已经有人在采就返回 false。</summary>
    public bool BeginAdopt() => Interlocked.CompareExchange(ref _adoptBusy, 1, 0) == 0;

    public void EndAdopt() => Interlocked.Exchange(ref _adoptBusy, 0);

    private int _adoptBusy;

    /// <summary>
    /// 「观察原厂」阶段的提前结束信号（界面「完成」按钮置位）。
    /// 只在观察窗口里被轮询，观察结束由 <see cref="MachineObserve"/> 自动复位。
    /// </summary>
    public bool ObserveStopRequested => _observeStopRequested;

    private volatile bool _observeStopRequested;

    /// <summary>请求提前结束当前观察窗口（幂等，下次采集开始时由 <see cref="MachineObserve"/> 复位）。</summary>
    public void RequestObserveStop() => _observeStopRequested = true;

    /// <summary>
    /// 「再等 60 秒」：把观察窗口的截止时刻往后推（引导小窗上那颗按钮）。
    ///
    /// 为什么要有它：观察是**固定窗口**，到点就按"没走到这一步"收尾（150 秒是
    /// `observe` 参数，不是"等你做完"）。用户正在原厂里找那个开关、或者临时接了个电话，
    /// 到点被收掉只能整轮重采两分半 —— 给一次明确的延长比让他重来便宜得多。
    /// 只在观察循环里被取用（取一次清零），采集结束后残留的请求不会漏到下一轮。
    /// </summary>
    public void RequestObserveExtend(int seconds) => _observeExtend = Math.Clamp(seconds, 10, 300);

    /// <summary>观察循环每轮来取一次延长请求；没请求返回 0（取完即清零，不会重复延长）。</summary>
    public int TakeObserveExtend() => Interlocked.Exchange(ref _observeExtend, 0);

    private int _observeExtend;

    /// <summary>采集开始时复位观察结束信号（供 <see cref="MachineObserve"/> 调用）。</summary>
    public void ResetObserveStop()
    {
        _observeStopRequested = false;
        // 延长请求也一起清：上一轮尾声点的「再等 60 秒」不该把下一轮的窗口撑长。
        Interlocked.Exchange(ref _observeExtend, 0);
    }

    /// <summary>「观察原厂」是否正在进行（界面据此显示「完成观察」按钮）。</summary>
    public bool Observing => _observing;

    private volatile bool _observing;

    /// <summary>置位/清位观察进行标志（供 <see cref="MachineObserve"/> 调用）。</summary>
    public void SetObserving(bool value) => _observing = value;

    /// <summary>
    /// 「引导适配」的会话（步骤清单 + 用户标记）。界面渲染、观察线程计数、采集收尾取标记，
    /// 三个方向都读同一个对象 —— 状态只有一份，不存在"界面停在第 2 步、后端按第 3 步切窗"。
    /// </summary>
    internal GuideSession Guide { get; } = new();

    // ================================================================ 重启计划
    //
    // 为什么走系统 `shutdown.exe` 而不是自己调 ExitWindowsEx：
    //   · 计划交给系统后，本进程被关掉/崩了都不影响倒计时（关了界面照样重启）；
    //   · `shutdown /a` 是现成的取消通道，不用自己维护定时器线程；
    //   · 有程序阻止关机（未保存的文档）时系统会自己中止，比我们强杀安全得多。
    // ⚠️ **不写 /f**（强制）：强制关掉 Word/编辑器会丢未保存内容，得不偿失。

    private readonly object _rebootLock = new();
    private (double At, int Seconds, string Reason, string? Mode)? _reboot;

    private static string ShutdownExe()
    {
        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C://Windows";
        return Path.Combine(root, "System32", "shutdown.exe");
    }

    /// <summary>当前是否有计划中的重启 + 剩余秒数（到点后自动清掉本地记录）。</summary>
    public JsonObject RebootState()
    {
        lock (_rebootLock)
        {
            if (_reboot is not { } r)
                return new JsonObject { ["ok"] = true, ["planned"] = false, ["remain"] = 0 };

            var remain = (int)Math.Round(r.At + r.Seconds - UnixNow());
            if (remain <= 0)
            {
                _reboot = null;
                return new JsonObject { ["ok"] = true, ["planned"] = false, ["remain"] = 0 };
            }

            return new JsonObject
            {
                ["ok"] = true,
                ["planned"] = true,
                ["remain"] = remain,
                ["seconds"] = r.Seconds,
                ["reason"] = r.Reason,
                ["mode"] = r.Mode,
            };
        }
    }

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>
    /// `shutdown.exe` 的输出只取第一行非空文本。
    ///
    /// 它的原始输出末尾跟着换行和控制字节，按系统代码页解码会在尾巴上粘出一个
    /// 乱码汉字（实测 `...（1116）\n浰`）。note / error 是给人看的，
    /// 留一行干净的话就够，剩下的控制字符一律不要。
    /// </summary>
    private static string FirstLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Replace("\r", "").Trim('\0', ' ', '\t');
            if (line.Length > 0) return line;
        }
        return "";
    }

    /// <summary>
    /// `seconds = 0` 表示**立刻**重启：`shutdown /r /t 0` 不弹任何系统对话框。
    /// ⚠️ `seconds &gt; 0` 时系统自己会弹一个倒计时对话框（样式不归我们管、只能点"关闭"），
    ///    所以界面切显卡模式只用 0 或干脆不计划（2026-11-07 用户报障）。上限 24 小时。
    /// </summary>
    public JsonObject PlanReboot(int seconds, string reason, string? mode)
    {
        // 越界一律拒绝，**不再 clamp**：`Clamp` 会把"传错了"悄悄变成另一个合法值
        // （1e10 → int.MinValue → 0 → 当场重启，2026-11-23 审查发现）。
        // 入口（PostHandlers.Reboot）已经拦过一次，这里是给其它调用方的第二道。
        if (seconds is < 0 or > 86400)
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"seconds 越界（{seconds}）：只接受 0~86400 的秒数，0 = 立刻重启",
            };

        var s = seconds;
        var args = $"/r /t {s}";

        // 自己发起的重启是**明确意图**：先把还没到确认时间的 CPU 写入提交掉。
        // 不提交的话，系统关机时进程被直接终止（没有 Application、也没有消息泵接
        // WM_QUERYENDSESSION），这笔 pending 会留到下次启动被当成"上次崩溃"——
        // 用户看到的就是"重启完 CPU 调校自己关了"（2026-12-06 用户反馈）。
        try { QControl.Hal.Msr.CpuPowerBoot.CommitNow(); } catch { /* 提交失败不影响重启 */ }

        if (!string.IsNullOrWhiteSpace(reason))
        {
            // /c 的注释上限 512 字符。去掉内层引号：这段要嵌进命令行，
            // 引号没处理会让后面的参数被当成注释的一部分。
            var safe = reason.Replace("\"", "").Trim();
            if (safe.Length > 200) safe = safe[..200];
            args += $" /c \"{safe}\"";
        }

        var (code, stdout, stderr) = Shell.Run(ShutdownExe(), args, 10_000);
        if (code is null)
            return new JsonObject { ["ok"] = false, ["error"] = "调用 shutdown 失败：" + FirstLine(stderr) };
        if (code != 0)
        {
            var msg = FirstLine(stderr + stdout);
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"shutdown 返回 {code}：{(msg.Length > 0 ? msg : "未知原因")}",
            };
        }

        lock (_rebootLock)
            _reboot = (UnixNow(), s, reason ?? "", mode);

        var r = RebootState();
        // s = 0 是"立刻重启"：系统那边没有倒计时可取消，别谎报 planned
        if (s > 0) r["planned"] = true;
        return r;
    }

    /// <summary>
    /// 取消计划重启。
    ///
    /// ⚠️ **1116 = 「没有正在进行的关机操作」，这不是错误** —— 本地记录照样清掉，
    ///    只把系统原话放进 note 供排查。
    /// ⚠️ 其它非 0（5 拒绝访问 / 1190 已有其它关机进程 / null = shutdown.exe 没跑起来）
    ///    说明**系统那边可能还在倒计时**：必须返回失败并**保留**记录，
    ///    否则界面弹「已取消重启」、倒计时条消失，机器到点照样重启（2026-10-17 修）。
    /// </summary>
    public JsonObject CancelReboot()
    {
        var (code, stdout, stderr) = Shell.Run(ShutdownExe(), "/a", 10_000);
        var msg = FirstLine(stderr + stdout);

        if (code is 0 or 1116)
        {
            lock (_rebootLock) _reboot = null;
            var o = new JsonObject { ["ok"] = true, ["planned"] = false, ["remain"] = 0 };
            if (code == 1116)
                o["note"] = msg.Length > 0 ? msg : "没有正在进行的关机";
            return o;
        }

        return new JsonObject
        {
            ["ok"] = false,
            ["planned"] = true,
            ["remain"] = RebootState()["remain"]?.DeepClone(),
            ["error"] = $"取消失败（shutdown /a 返回 {code?.ToString() ?? "null"}）："
                        + (msg.Length > 0 ? msg : "未知原因"),
        };
    }

    /// <summary>
    /// 原厂软件进程名列表（空 = 没跑）。只检测告知，**不自动杀**。
    ///
    /// ⚠️ **不再用 `SELECT Name FROM Win32_Process`**（2026-11-02 换掉）：那条 WQL
    ///    每跑一次就要把系统里**全部**进程（本机 300+ 个）各封一个 COM 对象出来，
    ///    而它每 10 拍（≈10~19 秒）就跑一次 ⇒ 每秒 20~30 个原生对象挂在终结器队列上，
    ///    托盘常驻时工作集从 30 MB 爬回 60 MB、句柄在 745~1050 之间锯齿，主因就是它。
    ///    现在只按**已知的 5 个名字**查（名单本来就在 <see cref="VendorProcs"/> 里），
    ///    走系统进程快照，一个 COM 对象都不建，语义完全一样。
    /// </summary>
    /// <summary>
    /// 原厂控制中心是否在运行（任一进程）。「观察原厂」开始前用它判断值不值得等 60 秒：
    /// 原厂全没跑就一条写命令都抓不到，让用户干等是最差体验。
    /// </summary>
    public bool VendorAlive => VendorRunning().Count > 0;

    /// <summary>
    /// 原厂里**会碰 EC 的那几只**在不在（ControlCenter / daemon / CDSOSrv）。
    ///
    /// <para>
    /// 与 <see cref="VendorAlive"/> 的区别就是提示条那两只（HkeyOSDSvis / HkeyUserPS）：
    /// 它们几乎永远在跑（`hkosdservice` 是常驻服务），算进来的话"原厂在不在"永远是"在"。
    /// </para>
    /// <para>
    /// ⚠️ 判断"原厂是否在跟我们抢 EC 通道 / 值不值得等它出写帧"时**必须用这个**，
    ///    不能用 <see cref="VendorAlive"/>：采集里那个"等原厂出现"的循环曾经用错，
    ///    结果本机 OSD 服务一直让它瞬间通过 —— 用户根本没看到"请打开原厂"这句提示，
    ///    小窗直接进第 1 步，他对着一个没打开的原厂点了 150 秒（2026-12-06 报障）。
    /// </para>
    /// </summary>
    public bool VendorEcAlive => EcContention.Reason(VendorRunning().Select(NameOf)) is not null;

    /// <summary>
    /// 这台机器上原厂控制中心的**存在形态**（不是"在不在跑"，见 <see cref="VendorEcAlive"/>）。
    ///
    /// <para>
    /// 两个自启入口（计划任务 `\ControlCenter\ControlCenter`、服务 `hkosdservice`）为准；
    /// **抑制自启不删入口**（只改 Enabled / Start），所以被抑制的机器仍然是 Installed。
    /// </para>
    /// <para>
    /// ⚠️ 只看"入口存在"不够（2026-12-08）：卸载原厂常常只删文件、不删任务/服务，
    ///    那种机器入口还在、目标 exe 已经没了 —— 起来不任何东西，等它也白等。所以这里
    ///    连入口的**目标**一起交出去，由 <see cref="VendorGuidePlan.Presence"/> 折成三态。
    ///    目标路径读不到（任务安全描述符被拒）按"活着"算：宁可多等 90 秒，
    ///    不可把装着的机器判成残留（那会白丢一次引导）。
    /// </para>
    /// <para>
    /// 每次现查（一条计划任务查询 + 两条注册表读，毫秒级）：采集期间用户可能刚装/刚卸/刚清残留，
    /// 缓存一次就会把两头的判断都做过时。
    /// </para>
    /// </summary>
    public VendorPresence VendorInstallState
    {
        get
        {
            var task = VendorStartup.TaskTarget();
            var svc = VendorStartup.ServiceState(running: false);
            var svcExists = svc["exists"]?.GetValue<bool>() == true;
            return VendorGuidePlan.Presence(task.Exists, task.Exe, svcExists,
                                            VendorStartup.ServiceImagePath(), File.Exists);
        }
    }

    /// <summary>把 <see cref="VendorRunning"/> 的字符串节点摊平；别的类型一律当"不认识"。</summary>
    private static string? NameOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// 原厂**主界面**在不在（ControlCenter.exe）。只剩后台 daemon 时用户没有可点的界面，
    /// 提示要改成「按 FN+3」而不是「去原厂里点」——那是两个完全不同的动作。
    /// </summary>
    public bool VendorHasUi
        => VendorRunning().Any(n => n is JsonValue v
                                    && v.TryGetValue<string>(out var s)
                                    && s.Equals("ControlCenter.exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 原厂此刻**有没有可点的界面窗口** —— 「一键采集」开始前的门槛用它（见 `Ui.VendorPrompt`）。
    ///
    /// 为什么要比 <see cref="VendorAlive"/> 更细：进程在跑、窗口关到托盘里，是采集最常见的
    /// 翻车场景 —— 用户以为"原厂开着"，引导小窗却让他去原厂里切档，他找不到界面，
    /// 150 秒过去一条写命令都没抓到。三种状态要三套话，绝不能用一句"请打开原厂"糊过去。
    ///
    /// ⚠️ 只看 ControlCenter.exe 的顶层主窗口：daemon / OSD 服务那几只没有界面，
    ///    它们的窗口（消息窗 / 托盘提示）会被误当成"界面开着"，那就等于又骗了用户一次。
    /// </summary>
    public VendorUiState VendorUi()
    {
        var any = false;
        // ⚠️ 这里必须与后端采集闸门的 `VendorEcAlive` / `EcContention` 同一份名单：
        //    只数会碰 EC 的三只。Hotkey OSD 那两只（HkeyOSDSvis / HkeyUserPS）实测不碰
        //    RW_GMWMI，很多机器长期共存；旧写法把它们算进 any，于是"只有原厂 OSD 在跑"
        //    也会返回 NoWindow ⇒ 采集对话框平白要求用户退掉 OSD，而后端闸门其实早就放行了
        //    （两边判定不一致，2026-12-09 复核）。
        foreach (var exe in EcContention.EcClients)
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
            }
            catch
            {
                continue;      // 单个名字查不到（进程刚退 / 权限）：跳过，别阻塞门槛判断
            }

            try
            {
                if (procs.Length == 0) continue;
                any = true;
                if (!exe.Equals("controlcenter.exe", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var p in procs)
                    if (MainWindowUsable(p)) return VendorUiState.WindowReady;
            }
            finally
            {
                foreach (var p in procs) p.Dispose();   // ⚠️ 每只都要放手：它自带进程句柄
            }
        }
        return any ? VendorUiState.NoWindow : VendorUiState.NotRunning;
    }

    /// <summary>
    /// 这个进程有没有**摆在屏幕上的**主窗口：可见 + 没最小化。
    /// 最小化也算"没打开界面"——用户看不见它就没法在里面切档，而 `IsWindowVisible`
    /// 对最小化的窗口照样回 true，所以必须再问一次 `IsIconic`。
    ///
    /// ⚠️ 先问 `MainWindowHandle`，回 0 再按 PID 枚举一遍顶层窗口：那个属性只认
    ///    "没有 owner、带标题的顶层窗口"，原厂某些版本主窗口被挂住 / 标题为空时会回 0。
    ///    只信它的话，用户明明开着界面却被告知"请打开界面"——这种误判最招骂。
    /// </summary>
    private static bool MainWindowUsable(Process p)
    {
        try
        {
            var hwnd = p.MainWindowHandle;
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !IsIconic(hwnd)) return true;

            var pid = (uint)p.Id;
            var found = false;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var owner);
                if (owner != pid) return true;
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                // 工具窗口（托盘提示 / 消息窗）不算界面 —— 它们也"可见"，但不是能点的那块
                if ((GetWindowLong(h, GwlExStyle) & WsExToolWindow) != 0) return true;
                found = true;
                return false;      // 找到一个就够了，别再往下枚举
            }, IntPtr.Zero);
            return found;
        }
        catch
        {
            return false;
        }
    }

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    private static JsonArray VendorRunning()
    {
        var arr = new JsonArray();
        if (ProcessMatch.Scan(VendorProcs) is { } matches)
        {
            foreach (var name in matches)
                if (name != null) arr.Add(name);
            return arr;
        }
        foreach (var exe in VendorProcs)
        {
            try
            {
                var procs = System.Diagnostics.Process.GetProcessesByName(
                    Path.GetFileNameWithoutExtension(exe));
                if (procs.Length == 0) continue;
                // 报**真实大小写**的名字（界面直接显示它），名单里那份是全小写的
                var name = procs[0].ProcessName + ".exe";
                foreach (var p in procs) p.Dispose();      // ⚠️ 每只都要放手：它自带进程句柄
                arr.Add(name);
            }
            catch
            {
                // 单个名字查不到（进程刚退 / 权限）：跳过，不阻塞快照
            }
        }
        return arr;
    }

    /// <summary>
    /// 正常退出一开始就落下「用户不打算让它跑」，别等到资源释放末尾才写：
    /// 若中途某个原生调用快速失败 / 退出被截断，看护任务仍会据此判成主动退出而不拉起。
    /// ⚠️ 自救重启例外：那时需要被重新拉起，PrepareShutdown(why) 已写过 true，不能覆盖。
    /// </summary>
    internal void MarkUserQuit()
    {
        if (!_selfHealRestarting) HealBook.WriteWanted(false);
    }

    public void Dispose()
    {
        // 先立"已退出"：那道兜底核对的计时器是**独立线程**，它只要看到 `_shuttingDown`
        // 为真就会调 ResumeFromSleep 把采样线程重新拉起来 —— 而下面马上要把 EC 句柄关掉。
        // 置了这一位，恢复路径（托盘电源广播 / 兜底核对）就都不会再动了。
        _disposed = true;

        MarkUserQuit();

        // 循环重启断路器：这次是正常退出，异常连击清零（仅服务实例算数 ——
        // 截图 / 自检实例的退出不能把常驻实例的账抹掉）。
        MarkBootGuardCleanExit();

        // 两阶段提交：正常退出（/api/app/quit、关窗口）主动提交，别让"关个程序"
        // 在下次启动时被当成"上次写入没确认"而回退。硬杀/断电才该留下 pending。
        try { QControl.Hal.Msr.CpuPowerBoot.CommitNow(); } catch { /* 退出路径不抛 */ }

        _running = false;
        try { _sampler?.Interrupt(); } catch { /* 已退出 */ }
        try { _sampler?.Join(1500); } catch { /* 不阻塞退出 */ }
        // 先收热键/OSD：监听线程会读 EC，必须在 EC 之前停
        try { _hotkey.Dispose(); } catch { /* 退出路径不抛 */ }
        try { _keyWatch.Stop(); } catch { /* 后台线程，不 Join：别让退出多等 250 ms */ }
        // 媒体键钩子必须**显式摘**：它是全局钩子，留着会让进程退出后的一小段时间里
        // 媒体键仍走我们的回调（那时代码已经没了）。
        try { _mediaKeys.Dispose(); } catch { /* 退出路径不抛 */ }
        // OSD 窗口拿的是自己的消息线程与事件句柄；不收会留到进程退出（还会错过 join 的退出收尾）
        try { _osd.Dispose(); } catch { /* 退出路径不抛 */ }
        // 卸键盘钩子（纯 Win32，不碰 EC）：留着它退出后进程一小段时间里 Win 键还是死的
        try { _winLock.Dispose(); } catch { /* 退出路径不抛 */ }
        // ⚠️ EC 方案的锁**不会**随进程消失（那正是它与钩子的区别）⇒ 退出时主动解锁。
        //    顺序必须在 `_ec.Dispose()` 之前，否则这条 SMI 发不出去。
        //    理由：这是个会吃掉键盘按键的功能，关掉控制中心还留一个没人知道的死 Win 键，
        //    比它带来的便利糟得多。
        if (_winEcLocked)
        {
            try { _ec.SetWinKeyLock(locked: false); }
            catch (Exception e) { Console.Error.WriteLine(Loc.T($"[winkey] 退出时解锁失败：{e.Message}")); }
        }
        // 风扇恢复代理的 Process 对象带一个内核句柄：租约删掉后子进程会自己退出，
        // 这里只是放手（Dispose 不杀进程），不释放会一直占着句柄到进程结束。
        try { _fanRecoveryAgent?.Dispose(); } catch { /* 退出路径不抛 */ }
        // 就绪事件也是命名内核句柄：EnsureRecovery 在建好它之后、等代理就绪之前
        // 抛异常（启动失败 / 超时）时会残留，退出路径一并收掉。
        try { lock (_leaseLock) { _pendingReady?.Dispose(); _pendingReady = null; } } catch { /* 退出路径不抛 */ }
        // 插电探测只是线程池定时器，先收掉；它不持有 EC / 传感器句柄。
        try { _acProbe?.Dispose(); } catch { /* 退出路径不抛 */ }
        // 兜底核对同理：留着它只会在退出过程中再触发一次（`_disposed` 已经挡住实际动作）。
        try { _resumeProbe?.Dispose(); } catch { /* 退出路径不抛 */ }
        try { _suspendGuard?.Dispose(); } catch { /* 退出路径不抛 */ }
        // PawnIO 读数器持有两个已加载模块的设备句柄（IntelMSR / IntelPCHThermal）：
        // 不在这里释放的话，每次自检 / 退出都会把原生句柄留给终结器，长时间运行还会与
        // 重装驱动抢设备。锁内清空字段，防止残留的 HTTP / 采样调用拿到已释放的实例。
        try { lock (_pawnGate) { _pawn?.Dispose(); _pawn = null; _gpuThermal?.Dispose(); _gpuThermal = null; _nvApiHotspot?.Dispose(); _nvApiHotspot = null; } } catch { /* 退出路径不抛 */ }
        _fan.Dispose();
        _sensors.Dispose();
        _ec.Dispose();
        // 历史档收句柄：最后一行已经 flush 过，这里只是把文件关干净（下次启动追加）
        try { HistoryStore.Close(); } catch { /* 退出路径不抛 */ }
        // 唤醒事件带内核句柄：采样线程已退出，此时才释放
        try { _wake.Dispose(); } catch { /* 退出路径不抛 */ }
    }
}

/// <summary>
/// 原厂软件此刻的界面状态（「一键采集」门槛用，见 <see cref="AppState.VendorUi"/>）。
///
/// 三态而不是一个 bool：进程在跑 ≠ 界面开着 —— 采集的引导那一段要求用户**在原厂界面里**
/// 点，只跑后台 daemon 时得让用户去打开界面，一句话说不完。
/// </summary>
public enum VendorUiState
{
    /// <summary>没拿到程序状态（例如 --ui-shot 那条无后端的路径）⇒ 不拦，照原样采集。</summary>
    Unknown = 0,

    /// <summary>一个原厂进程都没有：引导抓不到任何写命令。</summary>
    NotRunning,

    /// <summary>进程在跑（多半是 ControlCenterDaemon），但找不到摆在屏幕上的主窗口。</summary>
    NoWindow,

    /// <summary>主界面窗口开着（可见、没最小化）：可以照引导在原厂里操作。</summary>
    WindowReady,
}
