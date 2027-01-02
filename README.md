<div align="center">

![Q-Control](docs/assets/qcontrol-mark.png)

# Q-Control — 广达（Quanta）笔记本控制中心

[![Build](https://img.shields.io/github/actions/workflow/status/czyj1145/Q-Control/ci.yml?label=build)](https://github.com/czyj1145/Q-Control/actions/workflows/ci.yml)
[![Release](https://img.shields.io/badge/release-v0.5.3-2ea043)](https://github.com/czyj1145/Q-Control/releases)
[![License](https://img.shields.io/badge/license-MIT-blue)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20x64-0078d4)](#下载)
[![.NET](https://img.shields.io/badge/.NET-10-512bd4)](#下载)
[![Gitee](https://img.shields.io/badge/Gitee-镜像-c71d23?logo=gitee&logoColor=white)](https://gitee.com/czyj1145/Q-Control)

面向广达 `RW_GMWMI` 机型的自研控制中心，替代原厂 `NL5\ControlCenter`。已验证的机型见下方「机型支持」表，未适配机型在常规运行中不与 EC 通信。

简体中文 | [English](README.en.md)

[下载与安装](#下载) · [机型支持](#机型支持) · [文档导航](#文档导航) · [参与开发](CONTRIBUTING.md)

</div>

> ⚠️ 非官方第三方工具，与七彩虹、广达无关；协议逆向自出厂固件。写入 EC 会真实改变硬件行为，**风险自负**。

## 机型支持

| 机型 | 状态 | 说明 |
|---|---|---|
| 七彩虹 隐星 G16 Pro（G16 Pro） | ✅&nbsp;已&#8288;验&#8288;证 | 全功能，真机标定 |
| 七彩虹 隐星 G16（G16） | ✅&nbsp;已&#8288;验&#8288;证 | 50 系三风扇（多一路 SYS），40 系两风扇 |
| 七彩虹 橘宝 R16 Pro（R16 Pro） | ✅&nbsp;同&#8288;模&#8288;具 | 广达版（5070 Ti / 5080）；5060 / 5070 是蓝天模具，不支持 |
| 七彩虹 隐星 G15（G15） | ✅&nbsp;已&#8288;验&#8288;证 | 无背光页 |
| 雷神 猎刃 16（NLY） | ✅&nbsp;同&#8288;模&#8288;具 | 多一路 SYS 风扇与独立 Logo 灯 |
| 雷神 ZERO（NLZD / NLZF） | ✅&nbsp;已&#8288;验&#8288;证 | 三区背光 + Logo / 尾灯 |
| 雷神 ZERO 2023（NLZE · RTX 4060） | ✅&nbsp;已&#8288;验&#8288;证 | 无键盘分区彩色，只留三档亮度与Logo / 尾灯 |
| 神舟 战神 T8 Pro / T10 Pro / T11 Pro / T12 Pro（QNLYS） | ✅&nbsp;同&#8288;模&#8288;具 | 配置通用 |
| 神舟 战神 S8D6（QNLXS） | ✅&nbsp;同&#8288;模&#8288;具 | 无背光页 |
| 机械师 曙光16（NLYA） | ✅&nbsp;已&#8288;验&#8288;证 | 三区背光 + Logo / 尾灯 |
| 其它广达 `RW_GMWMI` | 🔌&nbsp;需&#8288;采&#8288;集 | 识别机型但不读写 EC，一键采集得到本机档案后启用 |

未适配机型在常规运行中不收发 EC 命令。借来的命令表与偏移发给没标定过的固件，可能让 EC 卡在半条命令上，之后连关机都要长按电源。温度与占用照常显示，走 CPU / 显卡原生读数；风扇转速与 EC 相关功能要等「一键采集」出本机档案。

## 功能

- **风扇曲线**：自动接管或手动固定；三档各自曲线，CPU / GPU 两路按自身温度调速。默认交回 EC，需开启「自定义风扇」才接管，失败每 30 秒自愈；三风扇机型增加 SYS 一路。
- **性能模式**：办公 / 游戏 / 狂暴，联动 APMD；切模式时同步切换对应的电源计划，性能页的「切模式时同步切换电源计划」开关可关掉这条联动。拔电自动切办公，插回恢复。
- **CPU 功耗配置**：三套配置（配置 1 / 2 / 3）独立保存、与系统模式无关，总开关默认关闭。Intel 机型调整 PL1 / PL2 与六路偏移电压；AMD 机型为实验性功能，当前仅橘宝 R16 Pro（Ryzen 7 8745HX / DP118）完成实机验证，调整 SPL / sPPT / fPPT，其它 AMD 机型只读不写入。
- **屏幕亮度**：仅控内建屏，经系统 WMI，无需管理员；亮度随电源计划各自保存。
- **显卡模式**：混合 / 独显直连 / 集显（GFXT，重启生效）。**显卡超频**：核心与显存偏移（NVML，仅 P0 档）。
- **监控与历史**：CPU/GPU 温度、风扇转速、功耗、电压、PCH、电池、内存、硬盘 SMART；150 秒滚动曲线。
- **键盘背光**：整条亮度加三分区染色，可自动熄灯；FN 热键带 OSD 提示。
- **摄像头开关**：Fn 键一键禁用 / 启用摄像头设备；禁用后设备从系统里消失，任何程序都打不开，再点一次恢复。
- **托盘、开机自启、版本更新**：双源检查更新，可在程序内下载安装（校验 SHA256 通过才启动安装向导）。
- **自定义自动化**：按电源状态、电池电量区间、CPU / GPU 温度持续阈值或进程名单触发，自动切换性能模式、亮度、CPU 配置、电源计划或风扇曲线，默认关闭；用 `--cli automation` 或 `POST /api/automation` 管理，规则格式见 [AUTOMATION.md](docs/AUTOMATION.md)。
- **命令行**：`QControl.exe --cli status|mode|brightness|automation|get|post` 操作正在运行的实例，写命令需管理员终端。

> 设计原则：数据取不到即整行隐藏，不显示占位值；EC 写入需管理员，未提权时明确拦截。

## 下载

[GitHub Releases](https://github.com/czyj1145/Q-Control/releases) ／ [Gitee 镜像](https://gitee.com/czyj1145/Q-Control/releases)，附件含 `SHA256.txt`。

| 文件 | 说明 |
|---|---|
| `QControl-<版本>-setup-win-x64.exe` | 装到 `%ProgramFiles%\Q-Control`，创建开始菜单与桌面快捷方式；配置与日志在 `%ProgramData%\Q-Control` |
| `QControl-<版本>-portable-win-x64.zip` | 解压即用，配置与日志同目录，可整体搬迁 |

两包均为**框架依赖**（本体约 2 MB），需 **.NET 10 桌面运行时**，安装版与绿色版都会代为安装。

- 改风扇 / 性能模式 / 灯效需管理员：**首次启动弹一次 UAC**，顺带装好 HighestAvailable 自启任务，此后不再弹。请从托盘退出，用任务管理器强杀会跳过交还转速。
- 绿色版**无卸载程序**：先在应用内关闭「开机自启」，再从托盘退出，最后删除目录。
- 自签名证书可能触发「未知发布者」或 SmartScreen，属预期；版本号未变也可能重打包，**以发布页 SHA256 为准**。

校验下载文件时，在 PowerShell 中将 `<文件路径>` 替换为实际路径，运行 `Get-FileHash -Algorithm SHA256 -LiteralPath <文件路径>`。对照同一发布页 `SHA256.txt` 中对应文件名的哈希值。若不一致，请勿运行。

## 传感器与 PawnIO

温度、功耗、PCH、硬盘 SMART 全部由程序自己读，不需要第三方监控软件。

其中 **PCH 温度、CPU 电压、CPU PL1·PL2** 需要系统中的 ring0 驱动 PawnIO：

- 安装版：安装时自动装好，无需操作；
- 绿色版：首次双击时弹一次 UAC，用包内自带的驱动文件自动装好（几秒钟），装完继续启动，无需单独安装。

没装也不影响其它功能，只是这三项整行隐藏（不显示占位值）。PawnIO 为 GPL-2.0，许可全文随包附在 `third_party/pawnio/COPYING`。

## 机型适配

从「仅连接」升为「可写」无需命令行：**关于 › 机型适配 › 一键采集**——约 20 秒采样识别温度与背光偏移（风扇归属按隐星 G16 Pro 标定，不再单独跑负载），十余秒验证写入，随后按置顶窗口五步操作原厂控制中心，采集后点「启用本机」生效。仅对引导确证的项开启，报告逐项列缺；`verified` 仍为 `false`，需作者复核后转为正式档案。仅需读数可点「只读采集」。流程与证据要求见 [`docs/DEVICES.md`](docs/DEVICES.md)。

## 文档导航

| 文档 | 内容 |
|---|---|
| [机型支持](#机型支持) | 已验证机型列表 |
| [功能](#功能) | 功能清单 |
| [下载](#下载) | 安装包说明 |
| [机型适配](#机型适配) | 一键采集流程 |
| [技术文档索引](docs/README.md) | [项目架构与代码入口](docs/ARCHITECTURE.md)、机型适配与故障诊断 |
| [PROTOCOL.md](docs/PROTOCOL.md) | EC 协议速查：接口、命令号、帧布局、安全红线 |
| [DEVICES.md](docs/DEVICES.md) | 机型档案格式、匹配规则、采集流程 |
| [SAMPLING.md](docs/SAMPLING.md) | 采样延迟诊断 |
| [AUTOMATION.md](docs/AUTOMATION.md) | 自定义自动化规则与命令行用法 |
| [SECURITY.md](SECURITY.md) | 安全漏洞报告渠道 |

## 参与

构建、测试及提交要求见[贡献指南](CONTRIBUTING.md)。不涉及硬件写入（界面 / 文档 / 构建 / 测试）复核后即合并；涉及硬件写入（EC 命令 / 风扇曲线 / 背光 / 性能·显卡 / 机型档案）须在真机复核原厂行为。较大改动先开 Issue，一个 PR 只做一件事，`dotnet test` 必须通过。

缺陷、建议与机型采集包走 [Issues](https://github.com/czyj1145/Q-Control/issues)；也欢迎加 **QQ 群 1127567085** 交流。**安全漏洞请勿公开报告**，渠道见 [`SECURITY.md`](SECURITY.md)。提交日志前将序列号、UUID、主机名与 MAC 替换为 `EXAMPLE-*`。

## 许可

以 [MIT License](LICENSE) 发布。本项目为非官方第三方工具，与七彩虹、广达及其关联公司无隶属或合作关系；协议可能不完整或随固件而异，错误写入可能影响散热、显示输出或系统稳定性，作者不承担由此产生的损失。
