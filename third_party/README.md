# 第三方组件

本目录只放**分发包里带有的**第三方内容及其许可证。两者都作为独立、
未修改的组件被引用，不影响本项目的 MIT 许可。

## PawnIO 模块（`ControlCenter/src/QControl.Hal/PawnIo/Modules/*.bin`）

- 来源：<https://github.com/namazso/PawnIO.Modules>，版本 **0.2.12**
  （`release_0_2_12.zip` 里的 `IntelMSR.bin` / `IntelPCHThermal.bin` / `IntelMCHBAR.bin` /
  `LpcACPIEC.bin` / `RyzenSMU.bin` / `Nvidia.bin`，逐字节未改）
- 许可证：**LGPL-2.1-or-later**，见 `pawnio/COPYING`
- 用途：`IntelMSR` 读 CPU 的 DTS 温度（MSR `0x1B1`/`0x1A2`）、封装功耗
  （`0x611`）、VID（`0x198`）、PL 墙（`0x610`）；`IntelPCHThermal` 读 PCH 温度；
  `IntelMCHBAR` **只读**内存控制器窗口里的 `PKG_POWER_LIMIT`（MCHBAR + `0x59A0`）——
  那是 BIOS/DPTF 按系统模式维护的另一份 PL，
  原厂切档只改它、不写 MSR。该模块只有 `ioctl_read_dword` / `ioctl_read_qword` /
  `ioctl_get_mchbar_addr`，**没有写入口**，所以本软件不会改这份值。
  `LpcACPIEC` 走 ACPI EC 的标准端口时序（`0x62` / `0x66`），本软件只用它**读** EC RAM
  （`GET /api/debug/ecram` 把 256 字节原样读回来等诊断口），封装里没有写 EC RAM 的入口；
  读流程本身要按 ACPI 规范往这两个端口写地址与读命令，而模块的端口白名单也只放行这两个。
  `RyzenSMU` 只用于 AMD 平台 CPU 功耗配置：读 code name、SMU 版本与 PM 表里的功耗限值
  （`ioctl_get_code_name` / `ioctl_get_smu_version` / `ioctl_resolve_pm_table` /
  `ioctl_update_pm_table` / `ioctl_read_pm_table`），采集包里按表头特征只读解析 PM 表字段，
  模块本身还带写 SMU 命令的入口，本软件不调用。
  `Nvidia` 只读 NVIDIA GB20x（RTX 50 系）的 GPU 热点（BAR0 + `0xAD0A90` channel 0，
  bit30 有效，`(raw & 0xFFFF) / 256.0`）与 48 路显存温度（BAR0 + `0x900000`）；
  模块按芯片 ID 白名单放行 GB202/203/205/206/207，本软件只调这两个只读 ioctl。
- 说明：模块是 Pawn 字节码，由 PawnIO 驱动加载执行。**不要改这些文件** ——
  官方版驱动会校验签名，改一个字节就加载不了。升级时整体替换并同步本文件版本号。
- **驱动本体随安装包分发**（2026-11-28 起）：官方 2.2.0 的 `pawnio.inf` /
  `PawnIO.sys` / `PawnIO.cat` 与用户态 `PawnIOLib.dll` 放在
  `ControlCenter/src/QControl.Setup/Deps/pawnio/`，安装器用 Windows 自己的驱动安装接口
  注册（`SetupCopyOEMInf` + `UpdateDriverForPlugAndPlayDevices`，目标是 `Root\PawnIO`）。
  三个驱动文件是官方原件、**未改一个字节**，数字签名由 `PawnIO.cat` 保证。
  - 许可：PawnIO 本体 **GPL-2.0**（带"独立模块经 IOCTL 通信可组合"的特殊例外），
    模块 **LGPL-2.1-or-later**；全文见 `pawnio/COPYING`。我们只分发未修改的原件，
    源码可从 <https://github.com/namazso/PawnIO> 与
    <https://github.com/namazso/PawnIO.Modules> 取得。
  - 绿色版包里带**同一套文件**（`PawnIO\`），首次运行 `Q-Control.exe` 时由引导器
    （`QControl.Boot` 的 `PawnIoSetup`）自动注册驱动，只需点一次 UAC。
    包里的驱动文件缺失时才退到下载官方安装程序（<https://pawnio.eu>）。
  - 没装驱动时读数自动退回 EC / NVML，不会报错也不会显示假值。

## DiskInfoToolkit（NuGet 依赖）

- 来源：<https://github.com/Blacktempel/DiskInfoToolkit>，NuGet 包 **2.2.2**
- 许可证：**MPL-2.0**（文件级 copyleft，以 NuGet 依赖形式引用，未修改其源码）
- 用途：读取硬盘 S.M.A.R.T（温度 / 寿命 / 剩余备用 / 累计读写）。
  自己写 `IOCTL_STORAGE_QUERY_PROPERTY` 在本机拿不到（设备级与适配器级协议查询
  分别返回 `err=1` 与 `err=87`），该库内部有 NVMe / ATA / SCSI / USB 桥接的完整分支。
- 库的源码可从上面仓库或 NuGet 包内的符号/源链接获取；本项目不对其做任何改动。
