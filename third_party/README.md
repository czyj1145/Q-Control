# 第三方组件

本目录只放**分发包里带有的**第三方内容及其许可证。两者都作为独立、
未修改的组件被引用，不影响本项目的 MIT 许可。

## PawnIO 模块（`ControlCenter/src/QControl.Hal/PawnIo/Modules/*.bin`）

- 来源：<https://github.com/namazso/PawnIO.Modules>，版本 **0.2.12**
  （`release_0_2_12.zip` 里的 `IntelMSR.bin` / `IntelPCHThermal.bin`，逐字节未改）
- 许可证：**LGPL-2.1-or-later**，见 `pawnio/COPYING`
- 用途：`IntelMSR` 读 CPU 的 DTS 温度（MSR `0x1B1`/`0x1A2`）、封装功耗
  （`0x611`）、VID（`0x198`）、PL 墙（`0x610`）；`IntelPCHThermal` 读 PCH 温度。
- 说明：模块是 Pawn 字节码，由 PawnIO 驱动加载执行。**不要改这两个文件** ——
  官方版驱动会校验签名，改一个字节就加载不了。升级时整体替换并同步本文件版本号。
- 驱动本体不随本项目分发：用户需自行安装 PawnIO（<https://pawnio.eu>），
  装好后 `C:\Program Files\PawnIO\PawnIOLib.dll` 存在，本程序才能读到这些数据；
  没装时自动退回 HWiNFO / EC，不会报错也不会显示假值。

## DiskInfoToolkit（NuGet 依赖）

- 来源：<https://github.com/Blacktempel/DiskInfoToolkit>，NuGet 包 **2.2.2**
- 许可证：**MPL-2.0**（文件级 copyleft，以 NuGet 依赖形式引用，未修改其源码）
- 用途：读取硬盘 S.M.A.R.T（温度 / 寿命 / 剩余备用 / 累计读写）。
  自己写 `IOCTL_STORAGE_QUERY_PROPERTY` 在本机拿不到（设备级与适配器级协议查询
  分别返回 `err=1` 与 `err=87`），该库内部有 NVMe / ATA / SCSI / USB 桥接的完整分支。
- 库的源码可从上面仓库或 NuGet 包内的符号/源链接获取；本项目不对其做任何改动。
