# AMD 功耗调节实验功能交接

更新：2026-12-17。此文档概述 AMD 功耗调节的设计、验证边界和后续机型适配入口。

## 状态与验证范围

这是实验性功能。目前仅在一台 COLORFIRE R16 Pro、Ryzen 7 8745HX、DP118 BIOS 的机器上完成实机验证。该验证不能代表其他同型号机器或其他 AMD 机型已获得支持。尚未在其他电脑上验证，也没有完成高负载、长时间温度/稳定性测试。

代码默认只允许已经标定并通过 CPU、主板和 BIOS 身份门控的 DP118 机器执行写入。其他设备保持禁用。不要为了启用未经验证的机器而放宽身份检查或复用 EC 地址。

## 两种写入路径

- **EC 路径（DP118 已验证）**：向机型档案明确对应的 EC RAM 字段写入 SPL/sPPT/fPPT。性能档切换时应用该档已保存配置；未保存时将 EC 覆盖标记释放给固件。字段地址、单位、范围和恢复行为都必须逐机型标定。现有 `Dp118EcPptPlan`、`EcRamReader/Writer` 与 `EcRamPort` 只描述 DP118，不是通用 AMD EC 协议。
- **SMU 路径（既有 Dragon Range 接口）**：通过 PawnIO `RyzenSMU` 邮箱读 PM 限值，并支持旧式 Fast/Slow 命令路径。SMU 参数、PM 表格式及命令 ID 依赖具体处理器/固件。直接 SMU 设置在已测 DP118 上会被平台重新覆盖，因此本机配置优先采用 EC 源字段；不能据此断言所有 AMD 机型都应使用 EC 或 SMU。

新增机型应由经过验证的机型档案选择写入路径：EC、SMU，或不支持。当前 `AmdPowerDeviceProfile` 是精确身份匹配与路径枚举的扩展结构，尚未接入运行时自动路由；实际写入门控仍仅针对 DP118。没有已验证映射时只显示硬件读数，不发写命令。路径选择不应仅依据“AMD”或 CPU 家族名称。

## 维护入口

- `ControlCenter/src/QControl.App/AppState.AmdProfiles.cs`：档位配置、写入串行化、回读确认及恢复。
- `ControlCenter/src/QControl.Core/Ec/`、`Power/Dp118EcPptPlan.cs`：EC 读写与 DP118 写入顺序。
- `ControlCenter/src/QControl.Hal/PawnIo/AmdDragonRangePower.cs`：SMU 读取及 Dragon Range 命令路径。
- `ControlCenter/src/QControl.App/AppState.PawnIo.cs`：硬件身份门控；未验证的设备不得进入写入路径。
- `ControlCenter/tests/QControl.Tests/`：纯逻辑计划、范围与协议测试。

每个新增档案应记录精确 CPU/主板/BIOS 匹配条件、通道、字段映射、单位、允许范围、读回方式、恢复策略及实机验证数量。EC/SMU 写入均应先验证目标身份、序列化硬件访问、写后读回，并在条件不符或读回失败时停止。

## 上游差异

上游 `main` 当前基于 v0.2.22。此改动将 DP118 实验性 EC 配置接入本地 API，并补充 SMU/EC 的机型适配说明；设置页新增默认关闭的 AMD 实验开关；仅精确适配机型可启用，当前写入路径为 EC，SMU 暂未开放。共享 AppState、API 和 EC HAL 文件同时包含上游更新，合并时应保留上游现有功能，避免用旧源码文件整体覆盖。README 与版本号遵循上游版本体系。

## 验收

提交前运行：

```powershell
dotnet build ControlCenter/QControl.slnx -c Release
dotnet test ControlCenter/tests/QControl.Tests/QControl.Tests.csproj -c Release
```

构建和自动化测试不等于硬件验证。对外说明必须保留“实验性，仅在一台机器上验证”的限制。
