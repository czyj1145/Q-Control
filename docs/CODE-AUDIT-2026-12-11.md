# Q-Control 代码库系统性审查报告

日期：2026-12-11　范围：`ControlCenter/` 全部 7 个项目（App / Boot / Core / Hal / EcProbe / Setup / Tests，约 316 个 `.cs` 文件）

## 一、审查方法

1. 基线构建：`dotnet build QControl.slnx`（SDK 10.0.402），再以 `EnableNETAnalyzers=true; AnalysisLevel=latest-recommended` 重跑一次，逐类筛选告警（命名/样式类与真实缺陷分开）。
2. 模式化排查：异步阻塞与吞异常、数值解析与越界、索引与范围、路径与文件权限、令牌与来源校验、并发与锁、资源释放、文化区域相关格式化。
3. 逐文件精读高风险模块：HTTP 服务与鉴权、EC 传输/闩锁/断路器、风扇曲线、CPU MSR 提交日志、配置存储与热加载、采样与历史导出、更新下载与安装、运行时下载、采集引导、托盘/关机路径。
4. 基线测试：1585 条单测全通过；修复后 1586 条全通过。契约自检通过（71 条冻结路由、2086 个字段零丢失）。

**范围说明**：静态分析覆盖全部源码；逐行精读覆盖上述高风险模块。立即执行且不扩大接口契约的修复列在第三节；判定为既有设计选择或低价值改动的观察项列在第四节，未改动。

## 二、问题清单

| 编号 | 严重程度 | 类别 | 文件 / 行号 | 问题 | 状态 |
| --- | --- | --- | --- | --- | --- |
| A1 | 中 | 可用性 / 性能 | `src/Shared/RuntimeDownload.cs:271-310`（修复后 271-320） | 传输阶段没有任何读超时，服务器发完响应头后停发数据会永久阻塞，界面「取消」也无效 | 已修复 |
| A2 | 中低 | 安全 / 可用性 | `src/QControl.App/Http/MiniHttpServer.cs:64`（修复后 72-81） | 每条 TCP 连接无条件起一个后台任务，半截请求头每条占 15 秒；本机任意进程可开数千连接拖垮进程 | 已修复 |
| A3 | 低 | 正确性 | `src/QControl.App/HistoryStore.cs:105-109`（修复后 105-112） | 写历史采样失败时 `Append()` 仍返回 `true`，把失败当成功计时 | 已修复 |
| A4 | 低 | 兼容性 | `src/QControl.App/AppState.Settings.cs:701,712` ↔ `src/QControl.App/Ui/Views/AboutView.xaml.cs:1896` | 时间戳用当前区域写出、用 `InvariantCulture` 解析；非公历区域解析失败 | 已修复 |
| A5 | 低 | 健壮性 | `src/QControl.Core/Lights/ColorMath.cs:54`（修复后 54-62） | 非有限强度经 `Math.Clamp(NaN)` 与 `(int)` 转换变成 `int.MinValue`，可形成越界 RGB | 已修复 |

未发现会绕过 EC 写权限门、令牌校验或 SHA256 安装校验的缺陷。

## 三、问题详情

### A1　运行时下载在响应头之后没有读看门狗（中）

**位置**：`ControlCenter/src/Shared/RuntimeDownload.cs`，`DownloadOne()`。该文件同时编译进 `QControl.Boot`（绿色版引导器）与 `QControl.Setup`（安装器）。

**根因**：`HttpCompletionOption.ResponseHeadersRead` 只让 `HttpClient.Timeout` 管到响应头；注释写「后面的慢速传输交给 ReadWriteTimeout 兜」，但 `.NET` 的 `Stream` 没有 `ReadWriteTimeout`，同步 `src.Read(...)` 既不认 `HttpClient.Timeout`，也不接受 `CancellationToken`。连接阶段有 10 秒 CTS，头部到达后它被设为无限；此后服务器每发一个字节都合法地让连接永远活着。用户在界面点「取消」只取消外层 `ct`，阻塞在同步 `Read` 的线程不会立刻退出。

**影响**：CDN 半开连接、代理挂起、恶意/故障源可让安装器或引导器永久停在下载进度界面；多源回退 strategy 完全失效。

**修复前**：
```csharp
// 响应头到了 ⇒ 服务器确实在答；后面的慢速传输交给 ReadWriteTimeout 兜
handshake.CancelAfter(Timeout.Infinite);
...
var read = src.Read(buffer, 0, buffer.Length);
if (read <= 0) break;
```

**修复后**：
```csharp
handshake.CancelAfter(Timeout.Infinite);
using var readWatchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
...
var reading = src.ReadAsync(buffer, 0, buffer.Length, readWatchdog.Token);
if (!reading.Wait(readTimeout))          // 20 秒没有新数据
{
    readWatchdog.Cancel();
    try { reading.Wait(500); } catch { }
    throw new TimeoutException($"下载 {ReadTimeoutSeconds} 秒没有收到数据，改用下一个地址");
}
read = reading.GetAwaiter().GetResult();
```
20 秒是**单块 inactivity** 上限，不是整包时限：慢网下 57 MB 可以下任意久，只掐住卡死的那一次读；超时按普通源失败处理，自动试下一个地址。

**复现 / 验证**：
1. 用本地 TCP 服务对下载 URL 只回 HTTP 200 + `Content-Length`，随后停止发送 body。
2. 修复前：调用 `RuntimeDownload.Fetch` 的进度停住，取消按钮不能让其退出。
3. 修复后：20 秒返回 `TimeoutException`，`Fetch` 记录该主机失败并继续下一个地址；正常地址的下载不受影响。
4. 构建验证：`dotnet build QControl.slnx`（Boot / Setup 两个 net48 项目均编译通过）。

### A2　本地 HTTP 服务没有并发上限（中低）

**位置**：`ControlCenter/src/QControl.App/Http/MiniHttpServer.cs`，`AcceptLoopAsync()`。

**根因**：原来每次 `AcceptTcpClientAsync()` 成功后无条件 `_ = Task.Run(() => HandleAsync(client))`。读请求带 15 秒 `WaitAsync` 超时；一个本机进程（无需管理员）只要建立几千条只发半截头的连接，就能让同数量的 Task、`TcpClient` 与缓冲区驻留 15 秒，线程池与内存被占满，界面轮询和 `stop.cmd` 一起失效。

**修复前**：
```csharp
client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
_ = Task.Run(() => HandleAsync(client));
```

**修复后**：
```csharp
if (!await _slots.WaitAsync(0).ConfigureAwait(false))
{
    client.Dispose();
    continue;
}
_ = Task.Run(async () =>
{
    try { await HandleAsync(client).ConfigureAwait(false); }
    finally { _slots.Release(); }
});
```
上限 `MaxConcurrentRequests = 32`。满额时连接留在 OS listen backlog 中或直接被拒，不会让既有请求变慢；常规脚本、自检、界面轮询的并发量远低于此，接口契约不变。

**复现 / 验证**：
1. 启动控制中心后用脚本并发建立 40 条到 `127.0.0.1:8765` 的连接，每条只发 `GET /api/status HTTP/1.1\r\nHost: 127.0.0.1\r\n` 后停住。
2. 修复前：40 条全部进入 15 秒等待；继续加压可观察到句柄与托管堆持续增长。
3. 修复后：最多 32 条在处理，其余立即关闭；已有的 `GET /api/status` 仍正常应答。
4. 回归：`QControl.exe --selftest` 通过（71 条路由、2086 个字段），说明分发与 DTO 契约未变。

### A3　历史落盘失败仍回报成功（低）

**位置**：`ControlCenter/src/QControl.App/HistoryStore.cs`，`Append()`。

**根因**：`catch` 里调用 `FailLocked()` 置 `_dead` 并关写句柄，但控制流落到方法末尾的 `return true`。调用方 `AppState.Status.cs:379` 用这个返回值决定是否把耗时记为一次成功写入。

**修复前**：
```csharp
catch (Exception e) { FailLocked("写历史采样失败：" + e.Message); }
return true;
```

**修复后**：
```csharp
catch (Exception e)
{
    FailLocked("写历史采样失败：" + e.Message);
    return false;   // 这一拍并没有落盘
}
return true;
```

**复现 / 验证**：把历史目录设为只读（或模拟磁盘写失败）后等待一次 5 秒采样；修复前返回 `true` 且耗时被记入采样统计，修复后返回 `false`，`Active` 变 false、`Error` 给出原因，后续拍直接跳过。

### A4　时间戳写/读使用不同区域设置（低）

**位置**：写出 `AppState.Settings.cs:701,712`；读取 `Ui/Views/AboutView.xaml.cs:1896`。

**根因**：`capture.since` 用 `DateTime.ToString("yyyy-MM-dd HH:mm:ss")`（当前区域）写出，界面用 `DateTime.TryParse(..., CultureInfo.InvariantCulture, ...)` 读回。当前区域使用非公历日历（如 `th-TH`）时，`yyyy` 是佛历年（例如 2569），固定区域解析失败，界面只能按 `seconds` 倒推计时起点，显示时间与日志对不上。

**修复前**：
```csharp
["since"] = s.Active ? s.Since.ToString("yyyy-MM-dd HH:mm:ss") : null,
["at"] = at.ToString("yyyy-MM-dd HH:mm:ss"),
```

**修复后**：
```csharp
["since"] = s.Active ? s.Since.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null,
["at"] = at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
```
本地时间语义不变，只固定数字/日历格式；与 `HistoryCsv.LocalTime()`、`MachineReport` 等既有固定区域写法一致。

**复现 / 验证**：把当前区域改为 `th-TH`，开始区间记录，读 `GET /api/app/about` 的 `capture.since`；修复前界面解析失败，修复后解析出的时间与后端 `seconds` 一致。常规中文/英文区域下输出字节不变。

### A5　非有限颜色强度产生越界字节（低）

**位置**：`ControlCenter/src/QControl.Core/Lights/ColorMath.cs:54`，`ToByte()`。

**根因**：`Math.Clamp(NaN, 0, 255)` 返回 NaN，`(int)NaN` 在未检查上下文得到 `int.MinValue`。调色盘把它收成 `byte` 会变成 0，色块路径却可能把越界整数继续传下去。

**修复前**：
```csharp
public static int ToByte(double v) => (int)Math.Clamp(Math.Round(v * 255), 0, 255);
```

**修复后**：
```csharp
public static int ToByte(double v)
{
    if (!double.IsFinite(v)) return 0;
    return (int)Math.Clamp(Math.Round(v * 255), 0, 255);
}
```

**复现 / 验证**：新增单测 `ColorMathTests.非有限强度不会产生越界字节`，覆盖 `NaN` / `±Infinity` 与 `HsvToRgb(30, NaN, 1)`；修复前断言失败，修复后通过。正常输入（含 0.5 银行家舍入）行为逐位不变。

## 四、未改动的观察项

- `ModelStore.Set()` 在 `Save()` 被坏文件保护拦下时仍改内存值：现有单测 `坏文件时拒绝写盘` 明确断言这一行为（内存兜底 + 如实回报失败），属于既定语义，未改。
- 分析器 `latest-recommended` 共报出数百条告警，绝大多数是 `CA1707`（测试方法命名）、`CA1822`/`CA1859`（可静态化/具体返回类型）、`CA1861`（常量数组）、`CA1305`（非关键展示文本的区域设置）等建议；逐条改会扩大 diff 且不影响行为，未纳入本轮。A4 是其中唯一「写/读区域不一致」造成实际错误的一对。
- `MiniHttpServer` 每连接短连接、无 keep-alive：既有契约，未改。
- `EcOwner` / `EcChannelLatch` / `EcBreaker` 的通行判定与油门规则经过多轮现场验证，本轮只核对未发现新的竞态，未改。

## 五、验证记录

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| 基线构建 | `dotnet build QControl.slnx -p:BaseOutputPath=_tmp/auditbuild` | 0 错误（分析器模式有样式告警，见第四节） |
| 修复后构建 | `dotnet build QControl.slnx -p:BaseOutputPath=_tmp/auditbuild2` | 0 错误、0 警告 |
| 基线单测 | `dotnet test tests/QControl.Tests/QControl.Tests.csproj` | 1585 / 1585 通过 |
| 修复后单测 | 同上 | 1586 / 1586 通过（新增 1 条） |
| 契约自检 | `QControl.exe --selftest` | 通过：71 条路由冻结、2086 个字段零丢失 |

**残余风险**：A1、A2、A3、A4 位于 App / Boot / Setup 层，单元测试工程只引用 Core，无法直接覆盖；已用构建与契约自检验证无回归，真机验证按第三节各自的复现步骤执行。A5 有自动化回归测试。

---

# 第二轮：EC / HAL / 硬件档案逐行

范围：`QControl.Hal` 的 MSR / PawnIO / Sys / Sensors 四个目录，以及硬件档案采集。方法与第一轮相同（逐文件精读 + 每个疑点回到生产侧与调用侧双向核对），本轮共 6 条提交。

## 六、问题清单

| 编号 | 严重程度 | 类别 | 文件 / 行号 | 问题 | 提交 |
| --- | --- | --- | --- | --- | --- |
| B1 | **高** | 隐私 / 误报 | `src/QControl.Hal/Sys/CameraSwitch.cs:119-147` | 摄像头**禁用没生效**时接口仍回 `ok:true`，FN 键与状态条报"已关闭"而镜头还活着 | `6d6647e` |
| B2 | 中高 | 并发 / 数据错误 | `src/QControl.Hal/PawnIo/PawnIoSensors.cs:97-204` | 单例被采样线程与诊断口并发共用，能量基线被对方换掉 → 封装功耗算出跨错窗口的瓦数 | `6d6647e` |
| B3 | 中 | 误判 / 拦截失效 | `src/QControl.Hal/Msr/ThrottleStopGuard.cs:109-141` | 进程枚举只把 `ERROR_NO_MORE_FILES` 之外的错误也当"扫完了"，半截结果漏掉 ThrottleStop，写完 MSR 又被它改回 | `6d6647e` |
| B4 | 中 | 硬件副作用 | `src/QControl.Hal/PawnIo/EcRamPort.cs:136-142` | 没拿到 `Global\Access_EC` 仍然写命令端口 0x66，打断 ACPI.sys 跑到一半的 EC 事务 | `beaf9e1` |
| B5 | 中 | 开机可靠性 | `src/QControl.Hal/Msr/CpuPowerBoot.cs:54-82` | 重放 ProgramData 里的 JSON 前不判边界：PL 超 15 位被位域掩码成另一堵墙，电压越界直接写进 0x150 | `beaf9e1` |
| B6 | 中 | 误报 / 越权改写 | `src/QControl.Hal/Sys/Autostart.cs:64-72, 349-376, 406-432, 484-495` | 任务被禁用仍报"自启已开"；裸文件名被判成"入口已消失"；补设置整份重注册时不确认任务还指向本程序 | `ebbcc1c` |
| B7 | 中低 | 谎报成功 | `src/QControl.Hal/Sys/Autostart.cs:283-310, 370-376` | `DeleteRun()` 的返回值被丢掉，老启动项没删掉仍说"已清除 / 避免双启" | `c8e84fa` |
| B8 | 中低 | 性能 | `src/QControl.Hal/Sensors/SystemSensors.cs:243-326` | 静态容量只在**查到**时记缓存，驱动不报表的机器每秒重发两条 `root\wmi`，且持着与网速共用的那把锁 | `c881685` |
| B9 | 低 | 界面缺行 | `src/QControl.Hal/Sys/HardwareProfile.cs:140-146` | 「电源计划」只读 `status["power_plan"]`，而 `/api/status` 契约没有这一路 ⇒ 这一行从来没出现过 | `dab0bf3` |
| B10 | 低 | 取值兜底失效 | `src/QControl.Hal/Sys/HardwareProfile.cs:142, 658`（`Str()` 见 771） | `Str()` 失败给空串不是 null，`Str(a) ?? Str(b)` 的备选永远轮不上 | `dab0bf3` |
| B11 | 低 | 健壮性 | `src/QControl.Hal/Sys/HardwareProfile.cs:594-597` | WMI 的 `IPAddress` 数组允许夹空元素，直接调 `Contains` 会让整个网络回落组抛掉 | `dab0bf3` |

## 七、问题详情（修复前后）

### B1　摄像头关闭失败被报成成功（高）

**位置**：`CameraSwitch.Set()` 收尾的判定（`State()` 的 `found` / `on` 回读之后）。

**根因**：`ok` 只看 `failed.Count` 与"想开却没开成"（`noDevice`），关闭方向没有任何判据。8 轮耗尽、或 `CallClassInstaller` 静默无效时 `failed` 为空、回读 `isOn` 仍为 `true` ⇒ 回 `ok:true`。两个调用方（`HotkeyService.cs:724-731`、`PostHandlers.cs:333`）直接按 `ok` 出提示。

修复前：
```csharp
["ok"] = failed.Count == 0 && !noDevice,
["error"] = failed.Count > 0 ? string.Join("；", failed.Take(3))
                             : (noDevice ? "没有找到摄像头设备" : null),
```

修复后：
```csharp
var notAsWanted = isOn != on;                     // 回读必须和**目标状态**比
["ok"] = failed.Count == 0 && !noDevice && !notAsWanted,
["error"] = failed.Count > 0 ? string.Join("；", failed.Take(3))
    : (noDevice ? "没有找到摄像头设备"
                : (notAsWanted
                    ? (on ? "设备认到了，但没能启用（可能需要管理员权限）"
                          : "设备还在位，禁用没生效（可能需要管理员权限）")
                    : null)),
```

**复现 / 验证**：非提权进程调 `POST /api/camera {"on":false}`（或以太方式让禁用被拒）；修复前回 `{"ok":true,"on":true}`、OSD 显示"摄像头已关闭"，修复前回 `ok:false` 并给出可分辨的说明。真机幂等路径（已是目标状态）仍回 `ok:true, changed:0`。

### B2　PawnIO 单例并发共用一条命令通道（中高）

**位置**：`PawnIoSensors` 的 `CpuTempC / PchTempC / PkgPowerW / ReadPowerLimits / CpuVoltageV / Dispose`。

**根因**：进程内只有一份实例，采样线程与 `GET /api/debug/pawnio`（采集包里也会走）同时读；一个 PawnIO handle 只有一条命令通道，而 `PkgPowerW` 的基线 `_lastEnergy / _lastEnergyAt` 是"读—算差值—更新"三步，被对方插一次就跨错窗口。

**修复**：新增实例级 `private readonly object _io`，上述六个方法整体进 `lock (_io)`；`Dispose` 也进锁（`_closed` 与句柄释放不能和读交错）。

**复现 / 验证**：一边跑状态页采样、一边反复请求 `GET /api/debug/pawnio`，修复前 `pkg_power_w` 会跳出与负载无关的尖峰（差分窗口被换），修复后逐拍连续。单次 ioctl 微秒级，锁段耗时对 250 ms 一拍没有可测影响。

### B3　ThrottleStop 检测半截枚举当成扫完（中）

**位置**：`ThrottleStopGuard.SnapshotNames()` 的 `Process32NextW` 收尾。

**根因**：只判"函数返回 false 就结束"。`ERROR_NO_MORE_FILES(18)` 之外还有一类是枚举被中断，此时拿到的是**半截名单**，排在后面的 ThrottleStop 看不见 ⇒ 不拦 ⇒ 写完 0x610 被它按 profile 改回（界面表现为"改了没生效"）。

修复前：
```csharp
while (Process32NextW(snap, ref entry)) { /* 收集 */ }
return names;
```

修复后：
```csharp
if (Process32NextW(snap, ref entry)) continue;
return Marshal.GetLastWin32Error() == ErrorNoMoreFiles ? names : FallbackNames();
```
（`entry.dwSize` 每轮重填；`Process32FirstW` 失败同样走退路；循环后那条 `return names;` 已成死代码，一并删掉。）

**复现 / 验证**：开着 ThrottleStop 调 CPU 功耗墙，修复前偶发"写成功但六秒后被改回"，修复后走写入侧拒绝并提示先退出该程序。

### B4　EC 诊断口在没拿到锁时写命令端口（中）

**位置**：`EcRamPort` 的探测分支（发 `0x83 / 0x84` 之前）。

**根因**：本类的前提是"抢不到 `Global\Access_EC` 也别死等，读可以脏一次"，但探测分支照发两条会改 EC 会话状态的命令 —— ACPI.sys 的事务跑到一半被插进去，打断的是它那一发。

**修复**：`if (!ecLock.Held) return …"0x83/0x84 未尝试（没拿到 Access_EC，写端口会打断 ACPI 的事务）"`，只回已读到的信息。

**验证**：`GET /api/debug/ecram` 在 EC 忙时从"发了两条命令"变成带说明的短报告；空闲时输出不变。

### B5　开机重放不判边界（中）

**位置**：`CpuPowerBoot.Load() / LoadVoltages()`。

**根因**：`cpu-power.json` 落在 ProgramData，值可以是手改或半截写入的结果。`PkgPowerLimitBits.WithWatts` 对超范围只**掩码**不报错 ⇒ 15 位装不下的瓦数被截成另一个完全不同的墙；11 位有符号偏移越界则直接改电压，最坏开机就进保护。

修复前：
```csharp
return v.Pl1W is { } x && v.Pl2W is { } y ? (x, y) : null;
return (v.CoreMv, v.CacheMv, v.GtMv, v.GtUnsliceMv, v.SaMv, v.ECacheMv);
```

修复后：
```csharp
return v.Pl1W is { } x && v.Pl2W is { } y
    ? (CpuPowerLimit.ParsePl1(x), CpuPowerLimit.ParsePl2(y)) : null;
return (Mv(v.CoreMv), Mv(v.CacheMv), Mv(v.GtMv),
        Mv(v.GtUnsliceMv), Mv(v.SaMv), Mv(v.ECacheMv));

private static int? Mv(int? mv) => mv is { } m ? CpuVoltageLimit.Clamp(m) : null;
```
与配置解析走同一套边界（`[15, 400]` W、`[-125, 0]` mV）。journal 的"手改不毁掉整份回滚"仍成立：值是钳住而不是整份作废。

**验证**：把 `cpu-power.json` 的 `pl1_w` 改成 `99999`、`core_mv` 改成 `+500` 后开机重放，修复前写进的是被掩码的墙与一个越界偏移，修复后落回 `[15,400]` 与 `[-125,0]`；正常档案逐字节不变。

### B6　自启状态与目标解析（中）

**位置**：`Autostart.IsOn()`、`EnsureDefaultCore()`、`RepairDeadEntry()`、`RepairTaskSettings()`。

三条独立的错：
1. `IsOn()` 只看 `Query(...).Exists`，被禁用的任务照样在列表里却一次都不触发 ⇒ 界面"自启已开"、开机什么都没有；`EnsureDefaultCore` 紧跟着说"已是计划任务，无需改动"。
2. `RepairDeadEntry` 用 `ActionCommand()`（返回 Exe + **Args**）拿目标，目录其实在 `WorkingDirectory`；裸文件名按本进程当前目录解析，活着的入口被判成"已消失"然后被改掉。
3. `RepairTaskSettings` 是**整份 XML 重注册**（动作也跟着换成 `cmd`），却没确认任务还指向本程序，绕过了 `RepairDeadEntry` 那条"指向别的程序一律不动"的边界。

**修复**：`IsOn` 改为 `exists && enabled != false`（`null` = 读不到，按在位处理）；新增 `TaskTarget()` 走 `QueryTarget()` + `VendorGuidePlan.CombinePath(exe, workDir)`，首判与改后回读都用它；`RepairTaskSettings` 动手前用 `CopyIdentity.SamePath` 确认目标，读不到或不是本程序这一份就跳过并留一行日志；任务被禁用时如实说明"开机不会启动，可在设置里重开"，不擅自重新注册。

**验证**：`--autostart-selftest`（临时任务名 / 临时值名，不动日常入口）全绿；把任务在任务计划程序里停用后读 `GET /api/autostart`，修复前 `on:true`，修复后 `on:false`。

### B7　旧启动项没删掉仍回报"已清除"（中低）

**位置**：`Autostart.Set(on: true)` 与 `EnsureDefaultCore()` 的清理分支。

**根因**：`DeleteRun()` 有返回值（注册表值删没删成），两处都直接丢掉 ⇒ 老启动项因权限或第三方占着删不掉时，界面照样说"旧的启动项已清除 / 避免双启"，而开机实际拉起两份。

**修复**：按返回值分叉文案——删成说"已开启（计划任务 · 无控制台窗口）"，没删成补一句"旧的启动项未能清除，开机可能同时拉起两份，可在系统的「登录时启动」项里删掉"；`EnsureDefaultCore` 同理分"清掉遗留的 Run 项"与"没能清掉，开机可能双启"。返回码与主流程判定不变。

### B8　静态容量读不到仍每秒撞 WMI（中低）

**位置**：`SystemSensors.FullChargedWh() / DesignedWh()`。

**根因**：只有命中才写缓存，未命中每秒重发两条 `root\wmi` 查询，且这两条与网速、电池状态共用 `_lock` ⇒ 状态页刷新变慢、网速栏跳拍。

**修复**：缓存值改为可空，未命中分支也按 TTL 记账并沿用旧值（`_fullWhCache = (now, _fullWhCache?.Wh)`）。

### B9 / B10 / B11　硬件档案三处（低）

- **B9**：`/api/status` 的契约里没有 `power_plan`（快照只有 `perf` / `gfx_mode`），所以那一行永远不出现。改为在快照没带名字时现读一次当前方案名：`PowerPlans.ActiveSchemeName()`（当前 GUID + `PowerReadFriendlyName`，两轮取尺寸再取值）。不走注册表 `FriendlyName` 是因为系统自带方案在那儿是 `@…powrprof.dll,-15,Balanced` 这种 MUI 资源引用；不走 `powercfg` 是因为那要起进程。**真机验证**：采集结果出现 `sys/电源计划 = 高性能`，与 `powercfg /list` 带 `*` 的那条一致。
- **B10**：`Str()` 的失败值是空串，两处 `Str(a) ?? Str(b)` 的备选永远轮不上（电源计划名、显卡模式名）⇒ 只写了备用键的档案整行消失。新增 `FallbackNonEmpty()` 按空串判。
- **B11**：网络回落路径里 `IPAddress` 数组直接 `x.Contains(':')`，WMI 允许夹空元素 ⇒ 抛异常丢掉整组。加 `x is not null &&`。

## 八、本轮未改动的观察项

| 位置 | 现象 | 不改的理由 |
| --- | --- | --- |
| `SystemSensors.cs:213-226` | `rate_w` / `remain_wh` 一律按 mW / mWh 换算；ACPI 的电流型电池（`BatteryInformation.Power`）口径不同 | 换算极性无法在现网核实，判据取反会把**现在正确**的机型读错；先记为已知边界，等一台电流型机型的实测数据 |
| `SystemSensors.cs:361` | 网络字节差 `delta > last.Total` 被当计数器回绕归零 | 只会少一拍速率，不会给出错数 |
| `SystemSensors.cs:194, 253, 292, 387` | WMI 查询没设 `ManagementScope.Options.Timeout` | 已有 TTL 与线程池兜底；设超时要在多条路径统一，另开一轮 |
| `SystemSensors.BatteryStatus()` | 返回缓存里的**同一个** `JsonObject` | 注释已约定调用方只读并自行 DeepClone；改成每拍克隆会给每 250 ms 的采样加一次树拷贝 |
| `CameraSwitch.Enumerate()` | 只要有一个 `Class==Camera` 节点就完全不看厂商 HWID，且会连带处理用户自己禁用的设备 | 动的是"哪些设备会被禁用"这件事，超出修缺陷范围；需要真机验证外接与虚拟摄像头 |
| `Autostart.CleanupLegacy()` | 旧任务按**名字**删，不确认它指向谁 | 名字是改名前的专有入口，误删面很小；加目标确认会让非管理员路径多一次 COM 查询 |
| `VendorStartup` 服务启停 | 发完指令没有回读服务状态 | 该接口本来就是"尽力而为"，界面另有一路状态复核 |
| `MsrAccess.DropLocked` | 白名单拒绝也被标成"句柄失效"，并有 60 秒盲区 | 只影响诊断措辞与一次重试窗口，不影响写入结果 |
| `PowerPlans.cs:412` | `if (voltFailed) break;` 在同一次失败里已被上一行 `break` 抢先，属死代码 | 无害；删掉会让"这条是防线"的意图消失，留着更可读 |
| `PowerPlans.List()` | `active` 只认行尾 `*`，不用进程内的 `ActiveScheme()` 兜底 | 两者不一致时界面宁可显示"没当前"，不想猜 |
| `HardwareProfile.cs:332-383` | 一张 NVML 表的显存 / VBIOS / PCIe 上限套到**每一张**独显 | 双独显（含 eGPU）才可能出错，目标机型没有这种形态 |
| `HardwareProfile.cs:211, 470, 523, 606, 875` 等 | 数字用当前区域格式化（`F1` / `F0`），而 `Gb()` 用 Invariant | 只影响非公历区域下的小数点样式，属展示一致性；改动点 15 处，收益不抵 diff |
| `HardwareProfile.cs:436-440` | `WmiMonitorID.Take(1)`：外接屏在场时可能取到外接屏的面板信息 | 分组标题是"屏幕"，多屏语义需要界面一起改（行结构是 `k/v`，加第二行会撞键） |

## 九、本轮验证记录

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| 构建 | `"$USERPROFILE/.dotnet/dotnet" build QControl.slnx -c Debug` | 0 警告 0 错误 |
| 单测 | `dotnet test tests/QControl.Tests --no-build -c Debug` | 1595 / 1595 通过 |
| 契约自检 | `dotnet ./src/QControl.App/bin/Debug/net10.0-windows/QControl.dll --selftest` | 通过：71 条路由冻结，2086 个字段零丢失 |
| 自启链路 | 同上 `--autostart-selftest` | 计划任务注册 / 回读 / 删除、Run 项往返全绿（真实入口未改动） |
| 硬件档案 | 临时 console 引用 `QControl.Hal`，用不带 `power_plan` 的快照调 `HardwareProfile.Collect()` | `sys/电源计划 = 高性能`，与 `PowerPlans.List()` 的当前项一致 |
| 键名一致性扫描 | 脚本比对「代码里按字符串读的 JSON 键」与「C# 写出 / fixture / 设备档案里存在的键」 | UI 层 0 处悬空；全仓 15 处命中逐条核对：1 处是本轮修掉的 `power_plan`，其余为设备档案键（`kb_extra_lights`）、常量间接写出的 `gpu_oc`、向后兼容的迁移读（`mode_profiles`）与外部 API 响应字段（ReleaseFeed 的 GitHub 返回） |

提交清单：`6d6647e`、`beaf9e1`、`ebbcc1c`、`c881685`、`dab0bf3`、`c8e84fa`（已并入 0.2.16）。

## 十、问题清单（界面切片）

| 编号 | 严重程度 | 类别 | 文件 / 行号 | 问题 | 提交 |
| --- | --- | --- | --- | --- | --- |
| C1 | **高** | 界面卡顿 | `src/QControl.App/Ui/CpuTuningPanel.xaml.cs`（整块：原 351 / 594 / 617 / 637 / 653 / 710 / 728 / 755） | 面板零异步：进视图、改名、切套、应用、复位、重读通道全在 UI 线程上同步读 MSR + 拍进程快照 + 落盘 model.json | `e94c0f0` |
| C2 | 中 | 界面卡顿 | `src/QControl.App/Ui/Views/PerfView.xaml.cs:1836` | 「详细 ›」入口在鼠标事件里同步 `_api.CpuPower()`；面板可见时每拍到 ThrottleStop 的翻转又让面板自读一遍同一份数据 | `e94c0f0` |
| C3 | 低 | 死代码 | `src/QControl.App/Ui/Views/LightView.xaml.cs:1652` | 背光成功回执按整数读 `dt3d`，生产侧（`EcHal.cs:1609`）给的是 `"0xBF"` 字符串 ⇒ 那个分支一次都没执行过 | `19344d3` |

## 十一、问题详情（修复前后）

### C1 / C2　CPU 调校整块没挪出 UI 线程（高 / 中）

**位置**：`CpuTuningPanel.Reload()` 与五个事件入口（`CommitRename` / `Retry_Click` / `SwitchTo` / `Apply_Click` / `Reset_Click`）、`PerfView.CpuEntry_Click` / `RefreshTsState`。

**根因**：这块是唯一整块没跟上"写一律挪出 UI 线程"口径的地方。两条链路都不轻：

- `LocalApi.CpuPower()` → `PowerPlans.CpuLimitState()` → PawnIO 打开句柄读 MSR 0x610 / 0x150，外加 `ThrottleStopGuard.IsRunning()` 拍一次进程快照；通道退避（60 秒盲区）期间这段更慢。
- `POST /api/power/cpu-config` → 落盘 `model.json` + 写 MSR + 读回校验。

改名那条最难受：触发点是输入框 `LostFocus`、点窗口空白（窗口级 `PreviewMouseDown`）、窗口 `Deactivated`——三条都是"用户没打算等"的路径。

**修复**：面板内加 `Run<T>(work, done, fail)`（后台跑、回主线程收尾；`Dispatcher` 停了就丢，后台抛异常走 `fail`，不留永久禁用态）和 `Write<T>(work, done)`（先占 `_busy`，回执后解锁并 `Reload()`）。`Reload()` 拆成后台读 + `Render(p)`，用 `_reloadSeq` 只渲染最后发起那次。三处刻意保留差异：

1. 改名走 `Run` 不走 `Write`——它不动数值，重拉真值会把用户拖了没点应用的滑块冲回已存值；
2. `Apply_Click` 里"ThrottleStop 在跑就不写"这句前置检查挪进后台那一趟（返回 `null` 表示被拦），取的是发起写入那一刻的状态，不是界面上一拍前的旧值——后端写入侧本来就按同一份守卫拦，这里只负责人话；
3. `RefreshTsState()` 改为接收托管方那一拍已经读到的 `CpuPowerInfo`，不再自己读第二遍（少一次 UI 线程阻塞，也少一份可能不一致的读数）。

**验证**：构建 / 单测 / 契约三项见第十三节。**面板交互未真机点**：需要进视图、切套、应用、改名、重读通道各走一遍，看回执是否照常弹出、按钮解锁是否正常。

### C3　背光回执读了一个生产侧不存在的类型（低）

**位置**：`LightView.ApplyLevel()` 成功分支。

**根因**：`result.Raw?["dt3d"] is JsonValue dv && dv.TryGetValue<long>(...)` 读整数，而唯一的写出处 `EcHal.cs:1609` 是 `["dt3d"] = $"0x{dt3d:X2}"`（字符串）⇒ 恒为 `null`，`（DT3D=…）` 从未出现。

**处置**：按"删死代码"而不是"接通它"修。接通等于每拖一次亮度就往提示条塞一串 EC 原始字节，与对外文本口径相反；要看这一字节走采集探针（`EcProbe` 会打 `dt3d`）。修完的行为与用户此刻看到的行为逐字一致。

## 十二、界面切片里核实后**不成立**的报告项

| 报告说法 | 结论 | 依据 |
| --- | --- | --- |
| `DashView.VramText` 把显存小了 1024 倍（应再乘一次） | 不成立，未改 | `NvmlSensors.cs:68` 与 `:178` 已经把 NVML 的字节 `/ 1048576.0` 转成 **MiB** 再进契约，`GpuSensors` 同口径；界面 `total / 1024` + " GB" 正是 MiB→GB。再乘一次会把 8 GiB 显示成 8192 GB |
| `HardwareProfile` 读 `modes[].power.cpu_pl1` 是悬空键 | 不成立，未改 | 真实档案路径是 `presets.perf.modes.{office,game,beast}.power.cpu_pl1`（`model.json.example` 与现网档案一致），读法正确 |

## 十三、本轮验证记录

| 项目 | 命令 | 结果 |
| --- | --- | --- |
| 构建 | `"$USERPROFILE/.dotnet/dotnet" build QControl.slnx -c Debug` | 0 警告 0 错误 |
| 单测 | `dotnet test tests/QControl.Tests --no-build` | 1595 / 1595 通过 |
| 契约自检 | `dotnet ./src/QControl.App/bin/Debug/net10.0-windows/QControl.dll --selftest` | 通过：71 条路由冻结，2086 个字段零丢失 |
| 面板交互 | — | **未做**：界面需要真机点（进入 CPU 调校 / 切套 / 应用 / 改名 / 重读通道 / 进详情的入口点击） |

界面切片的提交清单：`e94c0f0`、`19344d3`（已并入 0.2.16）。

