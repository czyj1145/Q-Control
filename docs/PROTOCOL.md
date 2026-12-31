# EC 控制协议（速查）

> 机型：七彩虹 隐星 G16 Pro（广达 Quanta NL5，i9-13900HX / RTX 5070 Ti）。
> 逆向自本机 DSDT 与原厂二进制。本文只保留写代码时要用的结论与红线。

> **访问范围**：命令表描述已验证固件的行为，不是通用探测清单。常规运行时，未适配设备不收发 EC 命令，原厂控制中心运行时停止 EC 通信。即使是读操作，也要先核对[机型档案](DEVICES.md)和[通道条件](../ControlCenter/src/QControl.Core/Devices/Device.cs)。不要用发命令的方式猜测硬件是否存在。

## 一、接口

| 项 | 值 |
|---|---|
| WMI 命名空间 / 类 | `root\WMI` / `RW_GMWMI`（数据块） |
| 实例 | `ACPI\PNP0C14\0x1_0` |
| 数据块 GUID | `{644C5791-B7B0-4123-A90B-E93876E0DAAD}` |
| `_WDG` Object ID | `AA` |
| 读 / 写方法 | `WQAA`（ArgCount=1） / `WSAA`（ArgCount=2，Arg1 = 32 字节 buffer） |
| 事件类 | `GMC_WMIEvent`，`{74286D6E-429C-427A-B34B-B5D15D032B05}`；FN+1 另走 `WMI2Event`（§九） |

调用：① 构造 32 字节 buffer 写入 `RW_GMWMI.BufferBytes` 并 `Put()` → 触发 `WSAA`；② 读 `BufferBytes` → 触发 `WQAA`；③ buffer 在两次命令之间保持，可重复读。

## 二、BufferBytes（32 字节）布局

| 字节 | 字段 | 位偏移 | 位宽 | 别名 |
|---|---|---|---|---|
| 0-1 | `DAT0` | 0 | 16 | **GWF0 = 命令组** |
| 2-3 | `DAT1` | 16 | 16 | **GWF1 = 子命令** |
| 4-7 | `DAT2` | 32 | 32 | GWD0 = 参数/返回 0 |
| 8 | `DT3A` | 64 | 8 | 参数 A |
| 9 | `DT3B` | 72 | 8 | 参数 B |
| 10 | `DT3C` | 80 | 8 | 参数 C |
| 11 | `DT3D` | 88 | 8 | 参数 D（低 4 位 `D3DL` / 高 4 位 `D3DH` → GWD1） |
| 12-15 | `DAT4` | 96 | 32 | GWD3 = 参数/返回 2 |
| 16-19 | `DAT5` | 128 | 32 | 返回 3 |
| 20-23 | `DAT6` | 160 | 32 | 返回 4 |
| 24-31 | `RESV` | 192 | 64 | 保留 |

数值为**小端**（`DAT0 = buf[0] | buf[1]<<8`）。

## 三、命令表（GWF0 = 0xFA00）

| GWF1 | 方向 | 功能 | EC 寄存器 | 参数 |
|---|---|---|---|---|
| `0x0100` | 写 | **键盘背光 RGB** | `LKBC/LKBA/LKBB/LKBG/LKBR/LKBL/WKCL` | GWD0→LKBA, DT3A→LKBB, DT3B→LKBG, DT3C→LKBR, D3DL→LKBL+WKCL |
| `0x0200` | 读 | **系统状态**：CPU/GPU 温度、风扇 1/2 转速、背光档位 | `RTMP, VGAT, OMCC, FS1H/FS1L, FS2H/FS2L, RGBK, LKCL, WKCL` | 无 |
| `0x0201` | 写 | 背光模式 | `RGBK` | — |
| `0x0202` | 读 | 性能模式状态 | `ENTP, AWMI` | — |
| `0x0203` | 读/写 | **显卡模式（GFXT）** | `GFXT` | 读在 `0xFA00` 组；**写在 `0xFB00` 组**，取值 **1/2/3**（§七） |
| `0x0204` | 写 | **HSRE** | `HSRE` | ⚠️ 屏幕高刷开关，非散热策略。DAT2=1→EC 写 0；DAT2=2→写 1 |
| `0x0205` | 写 | **手动风扇转速** | `UFA1, UFA2, UFA3` | GWD0&0xFF→UFA1，GWD2&0xFF→UFA2，GWD3&0xFF→UFA3（百分比） |
| `0x0206` | 写/读 | 风扇控制权 OMCC | `OMCC` | a2：`1` = 软件接管、`0` = 交回固件 |
| `0x0207` | 读 | SYS 路读数（仅 `SysChannelAllowed` 成立时） | `VGAT, RPM5` | a2 = SYS 温度（1 字节）、a3 = SYS 转速（2 字节），见 §十 |
| `0x0300` | 写 | **性能模式**（DAT2 → APMD） | `PERM, APMD` | DAT2 恒为 {0,1,2} 且与 APMD **透传**；语义以 model.json 为真源：beast=0、game=1、office=2 |
| `0x0400` | 读 | — | 无 EC 访问 | DAT3 |

寄存器语义：`RTMP` CPU 温度、`VGAT` GPU 温度；`FS1H/L`、`FS2H/L` 风扇 1/2 转速（高字节<<8|低字节，RPM）；`UFA1/2/3` 用户风扇百分比（对应原厂 `CPUFanPercent` / `GPUFanPercent` / `SYSFanPercent`）；`PERM` / `APMD` 性能模式；`LKB*` / `WKCL` 键盘背光；`ENTP` / `AWMI` 状态回读。

两条命令的**读侧**（2026-12-03 真机实测，值都进了 `/api/device` 的 `ec` 段）：

- `0x0201` 读：`a0` = **固件能力等级**，`a2` = 型号 SKU（本机 `a0 = 0x0200 = 512`、`a2 = 0x38 = 56`）。
  `a0` **不是命令回显** —— 回显应该是 `0xFA00`（64000），足以说明它被固件改写过。原厂按它三段门控
  （`>=260` 显示 / 高刷页、`>=262` 新性能模式、`>=512` 用户自定义风扇）。我们**只采集、不用它开关界面**
  （判据见 `FwIfaceCaps`）：阈值语义只在本机验过，别的固件把 `a0` 当什么没人保证。
- `0x0205` 读：`a2` = **固件默认曲线表编号**（原厂 `GetDefaultFanData()`：`0` → NLXB、`1` → NLZD 两套硬编码，
  其它值**没有分支**；本机读回 `5`，落到它的默认分支）。所以这是个"第几张表"的数字，别当型号、
  也别当当前转速 —— `0x0205` 的写侧才是三路 UFA。它能与 SKU、风扇路数互相印证。

实测返回样本：

```
写: 00 FA 00 02 00 00 00 00 ...   (GWF0=0xFA00, GWF1=0x0200)
读: 00 FA 00 02 45 … 3B … F5 0C … 24 0C … 02 …
    DAT2=0x45(69) CPU 69°C   DAT3=0x3B(59) GPU 59°C
    DAT4=0x0CF5(3317) 风扇1   DAT5=0x0C24(3108) 风扇2   DAT6=2 背光档位
```

## 四、⚠️ 看着是「读」其实会写 EC

| 命令 | 表象 | 实际副作用 |
|---|---|---|
| `0x0300` | 常被当作「读性能模式」 | **无条件执行 `ECWT(0x00 → APMD)`**，一读就把档位改成安静档 |
| `0x0206` | — | 写 `OMCC` |
| `0x0200` | 读状态 | 内含 `ECWT(0x01 → OMCC)`，属原厂读取流程的伴随操作，必需且无害 |

轮询与嗅探的候选范围仅限 `0x0200`、`0x0202`、`0x0203`、`0x0207`、`0x0400`，实际可用范围还要取机型和任务限制的交集。禁止写 `0x0400` 和 `0x0204`。双风扇或未确认第三路的机器不访问 `0x0207`，不要用它试探风扇数量。

## 五、安全红线

1. **buffer 共享**：连发不同命令可能读到上一条残留。每次读状态前重发 `0x0200`，两条之间留 ≥0.5 s（实测稳定值）。
2. **交回手动风扇不能写 0**：`0x0205` 写 `UFA=0` → 风扇**停转**且 EC 不接管；EC 一旦拿到非零 UFA 就按该值一直转（实测 84 °C 下 30% 锁定数小时不提速）。交回原生自动须**两条命令**：

   ```
   0x0206 ← 0        清除「软件接管」标志（OMCC）
   0x0205 ← FF FF FF 三路 UFA 一并清除
   ```

   `0x0205` 取值语义（逐值实测）：

   | 写入值 | EC 行为 | 备注 |
   |---|---|---|
   | `0x00` | **停转** | 危险，EC 不接管 |
   | `0x01`~`0x64` | 固定占空比 % | 约 50 RPM/%，36%≈1792 / 60%≈3000 / 80%≈4000 |
   | `0x65`~`0xFE` | 钳为 **100%** | 约 12 秒升至 5000 RPM 并稳定 ⇒ 即「最大」，无需重启 |
   | `0xFF` | 手动下 = 钳为 100%；先清 `0x0206` 后 = **交回固件** | 两条命令缺一不可 |

   三种写法实测（固定 30% ≈ 1500 RPM，CPU 72~78 ℃）：仅 `0x0206=0` → 无变化；仅 `0x0205=FF` → **5000 RPM 满转**；先清 OMCC 再下发 255 → 8 秒内 1497→3802 RPM 并随温度自调 ✅。实现见 `EcHal.ReleaseToEc()`。

   ⚠️ **「原厂最大」不能只写 UFA**（2026-11-25 复测，起点是固件模式 OMCC=0、原厂 daemon 未运行）：

   | 写法 | 实测结果 |
   |---|---|
   | 只写 `0x0205 = 0xFF` | 转速 **不变**（3348 → 随温度），EC 当成"保持 / 忽略" |
   | 只写 `0x0205 = 100` | 冲到 5002，**约 8 秒后自行回落到 3648**（固件拿回去了） |
   | `0x0206 = 1` 后写 `0x0205 = 100` | 持久 5002 / 4845 ✅ |

   ⇒ **不接管就拉不到满转**：UFA 只有在 `0x0206=1` 时被 EC 长期采纳。上表第二行的"只写 0xFF 满转"是在**已经接管**（手动态）的现场测的，别把它套到固件模式。
   控制中心「最大转速」按钮因此分两种：未开自定义风扇 → 临时接管满转、再点一次交回（`0x0206=0` + UFA=0xFF）；已开 → 普通手动 100%（`/api/ec/fan-max`）。
   PC 侧**写不到固件 FMAX**（FN+1 那个飓风态）：DSDT 写组没有这条命令，只能读 `WMI2Event` 镜像。
3. **`0x0206` 读回的 a2 不可作开关判据**：原厂 daemon 运行时恒为 1（每秒写回）。
4. **「高温抢占 UFA」尚未定论**（2026-11-18）：现场现象与「daemon 与本程序同时在写」无法区分；停掉两方后 92~96 ℃ 下手动值仍立即生效。复现须在仅一方写入且 daemon 未运行的环境重做。排障：曲线显示「自动 · CPU 97%」而转速仅 3000 时，先查 ① daemon 是否在跑 ② 本进程曲线是否仍在写。
5. 所有写操作默认关闭，需用户显式开启「实验性 EC 控制」。
6. **HTTP 写接口要管理员凭据**（2026-12-06 起）：本机任意进程都能连 `127.0.0.1:8765`，所以写接口不只收 JSON，还要请求头带令牌。令牌是每次启动新生成的随机串，写在程序目录的 `.api-token-<端口>`，权限只给 SYSTEM 与 Administrators —— 普通权限进程连读都读不到。`POST /api/app/quit`（只让进程优雅退出）与全部 `GET` 不受影响；`/api/debug/ecram` 这个绕开 GMWMI 闸门的直读口同样要令牌。

   ```powershell
   # 管理员 PowerShell
   $t = Get-Content 'D:\Program Files\Q-Control\.api-token-8765' -Raw
   curl.exe --noproxy '*' -X POST -H "X-QC-Token: $t" -H "Content-Type: application/json" `
            -d '{"sub":512,"read":true}' http://127.0.0.1:8765/api/ec/raw
   ```

   `Authorization: Bearer <令牌>` 等价。令牌每次启动都换，脚本每次现读文件即可；读不到 = 没提权，本来也不该动写接口。

## 六、不依赖 EC 的数据源

优先级：**能以 EC / 系统接口 / ring0（PawnIO）读的一律走原生；确无原生路径的项不显示**。

| 功能 | 接口 |
|---|---|
| 电量 / BIOS 版本 | `root\WMI` → `WMIACPI_Bat1Capacity` / `WMIACPI_BIOSVersion.vBytes` |
| 亮度 | `root\WMI` → `WmiMonitorBrightness` 读、`WmiMonitorBrightnessMethods` 写（仅内建屏；写入同时改当前电源计划的亮度索引） |
| 无线 / 蓝牙 | `root\WMI` → `WMIACPI_WLAN` / `WMIACPI_Bluetooth` |
| GPU 指标 / 功耗墙 | `nvidia-smi`（本机 default / max = 70 / 140 W，`power.limit` 恒 N/A；功耗墙仅留诊断口） |
| CPU 占用 / 频率 / 内存 | `psutil` |
| CPU 封装功耗 | 性能计数器 `\Energy Meter(RAPL_Package0_PKG)\Power`（mW，需连续采样 3 次） |
| 提交量 / 电池功率 | `psapi.GetPerformanceInfo`；`BatteryStatus.ChargeRate / DischargeRate`（mW） |
| 电源计划 | `powercfg /list` `/setactive` |
| CPU 温度 / 电压 / PL1-PL2、PCH 温度 | PawnIO（官方 IntelMSR / IntelPCHThermal 模块）：MSR `0x1B1` 封装 DTS、`0x198` VID、`0x610` PL 墙、PCH 的 PWRM 窗口 |
| GPU 热点 / 显存温度 | PawnIO（官方 Nvidia 模块，仅 GB20x / RTX 50 系）：`ioctl_read_thermal_registers` channel 0 与 `ioctl_read_memory_temperatures` 最高有效值；NVML / `nvidia-smi` 只有核心温度 |
| 硬盘 SMART | `DiskInfoToolkit`（NVMe / ATA / SCSI 协议层）；非管理员时为空 |
| ❌ 无原生接口 | GPU 核心电压（`nvidia-smi` 的 `temperature.memory` 在本机返回 N/A，NVML 无电压接口）⇒ 不显示；GPU 功耗上限本机硬件不支持写入 |

## 七、显卡模式 `0x0203`

| 项 | 值 |
|---|---|
| 写入组 | **`0xFB00`**（发到 `0xFA00` 只读状态，等于未切换） |
| 参数字段 | `GWD0`（= `DAT2` = `buf[4..7]`） |
| 合法取值 | **1 / 2 / 3**（`0` 不匹配任何分支 ⇒ 空操作） |
| 读↔写 | 读回码与写值一一对应（`SAPD 0x04→1`、`0x01→2`、`0x00→3`）⇒ **可直接写回** |
| 语义 | **1 = 混合输出 / 2 = 独显直连 / 3 = 集显输出**（真机标定，映射存 `presets.gfx.modes`） |

- **写入即完成，生效须重启**：写组把值存入 `R0D5/R0D6`，由固件在下次 POST 读取；界面已注明「点击后无变化属正常」。
- 只读旁证：`sensors.Sensors.display_output()`（WMI `Win32_VideoController`，仅认 `PNPDeviceID` 以 `PCI` 开头的物理显卡，排除 `ROOT\DISPLAY\…` 虚拟适配器）。该值反映上次开机生效的模式。
- 模式 3（集显输出）尚未实机验证。

## 八、背光灯效与调色

`0x0100` 的 `DT3D` 高半字节（`D3DH` → `LKBM`）为**灯效代码**，由 EC 硬件执行动画：

| 码 | 灯效 |
|---|---|
| `1` | 常亮 |
| `3` | 呼吸 |
| `6` | 多彩循环 |
| `7` | 流光溢彩 |

**仅此 4 种**，其余取值（0/2/4/5/8~15）无对应效果，不得再写入新码。注册表值首字节 = `灯效<<4 | 亮度档`（`0x11` = 常亮 + 1 档）。

- **逐帧动画不可行**：三区一帧 308 ms（3.2 fps）且三区停在不同帧（撕裂），gap 压到极限也只有 ~8 fps，属 EC 写入路径的架构上限。软件侧只保留原厂 4 种灯效。
- **一次调色走写批**：`ec.burst_gap`（本机 `0.02`），三区同色约 **140 ms**；写批只放开「写接写」，批后首条读仍等完整写间隔。未写该键的机型一律逐条写。
- **整条灯带 `addr = 6`**：三区同色时发**一条**命令即可（实测 37~112 ms），异色仍逐区写。档案键 `ec.kb_trunk_addr`，未声明不启用；写后须同步三个分区的颜色镜像。
- **整条灯带 `addr = 0`**（2026-12-02 真机实测，NL5）：先逐条把 5/4/3 涂红、再用**一条**命令写 `addr=0` 纯绿 —— 三个区同时变绿。这是另一种「整条地址」，比 `addr=6` 覆盖面更大。⚠️ 旧注释「写 0 会让灯灭」**不成立**：灭灯是**参数全 0**（地址 0 + 亮度 0 + 全黑）的结果，`/api/ec/raw` 拦"全 0"仍然是对的。⚠️ 它是否连带 Logo / 尾灯未验证（本机没有独立灯珠），业务路径（`Bounds` 的 `backlight_alpha`）仍只放 1~255。
- 只发一个区的 `zones` **不会**裁剪配置：`BacklightZones.Apply(existing, incoming)` 以旧表为基础，只改点名地址。

### 独立灯珠（Logo / 尾灯）

`0x0100` 的地址除键盘三区外还有两路独立灯珠，**不是分区**（不计入 `caps.kb_zones`）：

| 地址 | 用途 | 声明方式 |
|---|---|---|
| `3` / `4` / `5` | 键盘三区 C / B / A | `caps.kb_zones` |
| `6` | 整条键盘（同色时一条命令写完） | `ec.kb_trunk_addr` |
| `7` | **尾灯**（机身后侧灯带） | `ec.kb_extra_lights.tail` |
| `8` | **Logo 灯**（A 面） | `ec.kb_extra_lights.logo` |

地址归属由原厂 `LEDCtrl.REG_LED` 枚举直证（ControlCenter 3.0.0.12：`LED1/2/3 = 5/4/3`、`TRUNK = 7`、`LOGO = 8`），不是按同模具推的。⚠️ 原厂在**它自己的界面**上按 EC SKU 决定给不给调（49 两面隐藏 / 50 只给尾灯 / 51 连三区都藏），但那是它"按机型发包"的产物，**不是硬件判据**——地址 8 它照写不误，所以"原厂界面没这一项"不代表那颗灯不可寻址。**Q-Control 不看 SKU 判灯**：独立灯珠只认「档案声明 + 名字直接命中档案」（`ExtraLightsByProfile`），按 SKU 升级过来的档案一律不给；有没有那颗灯，要真机肉眼确认。

原厂对独立灯珠的三条边界（照抄，别自己发明）：

1. **流光溢彩只走键盘**：切到这个灯效时对 7/8 一个字节都不发（`if (LEDMode != 7)`），独立灯珠停在上一帧的颜色。其余四码（0/1/3/6）照发 —— 挡 6 会让尾灯不跟键盘一起转色。
2. **键盘亮度键不动独立灯珠**：FN 调亮度只重发 3/4/5；只有"全选"才把 7/8 一起写。Q-Control 同样保持 FN 只改键盘亮度（任何联动开关都不改变这一点）：每颗灯自己的亮度档记在 `logo_level` / `tail_level`（缺省 = 跟键盘那一档），界面亮度滑块按当前编辑目标分路下发，神光同步（`sync_all`）只管颜色。
3. **总开关与 0 档**：原厂灯光总开关通过**灯效码 0**（`0x0100` 的 `D3DH=0`）关断并锁定，亮度键只改低半字节，所以关了总开关后 FN 亮度键也点不亮；亮度 0 档则把 RGB 改写成 `16,16,16` 伪造"最暗档"（EC 的 0 档是"关"）。**我们照抄总开关语义**：`presets.backlight.enabled` 为 false 时，`EcHal.SetBacklight` 把所有写入强制成档位 0 + 灯效码 0 + 黑色，界面右栏置灰，直到总开关重新打开才按档案恢复颜色 / 灯效 / 档位；亮度滑块 0 档仍是当前零亮度，不承担总开关锁定。

- **自动熄灯要连独立灯珠一起熄**：`presets.backlight.logo/tail` 里有颜色就跟着同一次写（否则锁屏后尾灯还亮着一条），恢复时用同一份颜色写回。
- **写独立灯珠同样需要 `arm()`**：`0x0100` 在写入白名单里，和键盘三区走完全相同的守卫与节流。
- **亮度可按路分开**：`0x0100` 每条命令自带 `dt3d`，EC 按地址记档位；原厂注册表 5 段值也每段各存一份亮度。独立灯珠单独设过亮度后，键盘亮度变化不再带着它们一起变；熄灯 / 恢复仍按各自档位统一写 0 / 写回。

## 九、FN 热键

**动作在 EC 固件内，PC 侧只事后报告**：`_QB5/6`（背光）、`_QB7`（性能）等 DSDT 方法仅读 EC 并抛 `GMC_WMIEvent`，关闭原厂后 FN 键照常可用，只失去原厂 OSD 与「性能档联动切电源计划」。

| 按键 | 事件源 | 可读信息 |
|---|---|---|
| FN+2 背光 / FN+3 性能 | `GMC_WMIEvent` | `EventDetail[1]`：`0x00` = 背光、`0x07` = 性能（仅识别按键，不含新档位） |
| 摄像头键 | `GMC_WMIEvent` | `EventDetail[1]` = `0x06`，`[6]` = `1`（开）/ `2`（关）；**动作在 PC 侧**，见下 |
| FN+1 飓风 | **`WMI2Event`**（CBWMI/WMIA 设备） | `[0]` EVID `0x30` = 风扇模式变化；`[0x1E]` = FMAX（1 = 最大，0 = 自动） |

- **摄像头 = 禁用设备，不是关 EC**：`Hal.Sys.CameraSwitch` 用 SetupAPI（`DIF_PROPERTYCHANGE` + `DICS_DISABLE/ENABLE`）直接禁用 / 启用摄像头 PnP 设备，与显卡模式那套换设备的做法同源；设备消失后任何程序都打不开，恢复只能再由我们启用或设备管理器手动开。识别规则**类优先**（`Class == Camera`），一台都找不到才退回 `Camera.ini` 的 HWID（`VID_0408` + `PID_2094/209D/50D1`）—— 先按 ID 匹配会把 `USB Composite Device` 父节点一起禁用。
- **状态读的是设备节点**（`CM_PROB_DISABLED = 22`），不是配置值；`/api/camera` 的 `found`（含被禁用节点的总数）用来区分「关掉了」与「这台没有摄像头」。三个入口（Fn 键 / 托盘菜单 / HTTP `GET|POST /api/camera`）走同一个 `CameraSwitch`。

- **FN+3 由本程序切档**（10-19）：识别 `0x07` 后按 `office→game→beast` 取下一档，走与界面按钮相同路径；一次按键抛 3~4 个事件 ⇒ 800 ms 去重；原厂 `ControlCenter.exe` 运行时让位（**不检测 daemon**）。
- **系统模式要镜像注册表**：原厂 `ModeBeforeDC`（0=狂暴 / 1=游戏 / 2=办公）才是持久化真源，只写 EC 时一开原厂就被覆盖。`SetPerfMode(..., mirrorOem:true)` 在写后读回校验通过后同步；拔电自动切办公必须 `mirrorOem:false`；键不存在时不创建。
- **FN+1 不要赌固件 max**：UFA 有一半情况压过它，按键时直接把目标钉到 `max_duty` 并写 EC（`ApplyHwMax`）。

## 十、三风扇（SYS 路）

- **路数与通道权限分开判断**：优先核对机型档案中的固定路数和 `fans_by_gpu` 规则。以下 SKU 信息仅说明部分家族如何估算路数，不能授权访问第三路。`ec.fans_by_sku` 取并集 `{0x33, 0x34, 0x35}`（`0x0201` 读 SKU），**只有已认到该家族的档案才按 SKU 判路数**；通用档案（`quanta-gmwmi-generic`，未识别机型）不按 SKU 猜。`0x0200` 只含 CPU/GPU，SYS 须另发 `0x0207`。
- **第三路准入**：`Device.SysChannelAllowed` 要求本机可信、解析出的风扇数至少为 3，且来源为 `profile` 或 `gpu`。仅凭 SKU 不放行。采集也受此条件限制，见 [Device.cs](../ControlCenter/src/QControl.Core/Devices/Device.cs) 和 [MachineAdopt.cs](../ControlCenter/src/QControl.App/MachineAdopt.cs)。
- **读数**：`0x0207` 的 a2 = SYS 温度（1 字节）、a3 = SYS 转速（2 字节）；量程校验 0~125 ℃ / 0~12000 RPM，越界整条丢弃。
- **下发**：`0x0205` 的 a2 = CPU、a3 = GPU、a4 = SYS；不是上面那种机型时 SYS 槽写 `255`（固件语义 = 这一路别动；绝不能留 0，0 = 停转）。
- **曲线**：`fan.curve_sys` 为第三条独立曲线（原厂亦如此），三路同帧写。**空 `curve_sys` = 明确清除该路**，HTTP 层必须区分「没带该键」与「显式 `[]`」；界面仅在 `caps.fan_count >= 3` 时显示 SYS。
- **交回原厂**：写 `HKLM\SOFTWARE\WOW6432Node\NL5\ControlCenter` 的 `UserFan1/2/3`、`UserFanN_SYS`、`FanControlStatus=1`、`FanControlSelect`，末尾写 `ControlCenterClose=1` 触发重读；取回时恢复备份 → `FanControlStatus=0` → **再写一次 `ControlCenterClose=1`**。8 个 duty 的温度固定为 `[30,40,50,60,70,80,90,100]`，控制点须重采样。

## 十一、广达 PMC2 电池充电上限接口（固件原生，未集成）

本节记录本机实机逆向确认的 EC 固件原生充电策略接口。该能力由 EC 固件自带，**与上文 `0xFA00/0xFB00` 命令通道相互独立**；Q-Control 当前未实现、未放行、也不调用本节命令，现有禁写名单、机型校验与写入总闸均不因本节记录而放宽。其他开发者可在完成目标机型指纹核验与安全评估后自行使用。

### 指纹与端口

| 项 | 实机值 |
|---|---|
| 主板 / BIOS | `G16 Pro` / `DP241`（七彩虹隐星 G16 Pro，广达 NL5 家族） |
| EC | ITE IT5570 rev 7（`0x2000/0x2001 = 0x55/0x70`，`0x2002 = 0x07`） |
| 固件构建串（`0x03FA..0x03FF`） | `P004A0` |
| PMC2 端口 | `0x6C` 命令/状态，`0x68` 数据 |

`0x6C` 在空闲时读数为 `0x00`，即 8042 标准状态 `OBF=0`、`IBF=0`，表示**通道就绪可收命令**，不能据此判定 PMC2 未启用。DSDT `_REG` 亦通过 `ECMD` 向 `0x6C` 写入 `0xE8`、`0x21`。

### 只读查询与关键 XRAM 字段

`0x92` 为 XRAM 读查询：向 `0x6C` 写 `0x92`，再向 `0x68` 依次写地址高、低字节；等待 `OBF=1` 后读 `0x68`。事务超时不重试，遇 `0xFF` 立即中止。已在实机完成 14 个地址的只读核验，主要字段如下：

| 地址 | 实机值 | 含义 |
|---|---|---|
| `0x0396` | 96 | EC 侧 SOC，与 Windows 报告值一致（交叉校验误差 0） |
| `0x0475` | `0x3C` | 充电策略参数；**bit7 = 启用位，低 7 位 = 目标百分比**。默认 `0x3C` 表示关闭（非 60% 限充） |
| `0x0476` | `0x00` | 策略运行分支，高 4 位：`0x10` 低于目标允许充电、`0x20` 高于目标主动放电（Learn）、`0x40` 零电流保持、`0x80` 门控候选 |
| `0x03A6` | `0x00` | bit1 = Learn 请求，bit7 = Learn 相关标志 |
| `0x0340` | `0x8B` | bit3 = 物理适配器检测 `ADPP`，bit0 = 上报给 Windows 的供电来源 `SW2S` |

### 策略命令与副作用

- **开启 80%**：`0x6C ← 0x73`，`0x68 ← 0x50`，完成后 `0x0475 = 0xD0`（`0x80 | 0x50`）。
- **取消恢复**：`0x6C ← 0x74`（无参数），恢复 `0x0475 = 0x3C`，并清理 `0x0476`、`0x03A6.bit1` 及相关运行期字段；恢复判据需连续多次读回成立。
- **高电量开启的原生副作用**：当前电量高于目标时，固件没有「只停充不放电」分支，会强制进入 `0x20`/Learn 主动放电以把电量降至目标（实机测得约 69–115 W 放电）；期间 EC 保持 `ADPP=1` 但清除 `SW2S`，使 Windows 报告 `PowerOnline=false` 并按离电功耗策略运行，Q-Control 的「拔电自动切办公」会随之触发。达到目标后的保持阶段行为本机尚未实机复核。
- `0x0340`/`0x0476` 由 EC 主循环按电源通路实时计算，**不得直接写 XRAM 强行改写供电标志**，以免下一拍被覆盖或干扰充放电 FET 切换。
- 拔插适配器后的策略保持行为本机未做测试。实践上建议电量不高于目标时开启，以避开主动放电阶段。

### 访问通道限制（Q-Control 不集成）

2026-12-31 复核现有读取通道：随包的官方 PawnIO 模块 `LpcACPIEC` 的 `is_port_allowed` 只放行 ACPI EC 端口 `0x62` / `0x66`，用其 `ioctl_pio_read` 访问 `0x68` / `0x6C` 均返回 `0x80070005`（`STATUS_ACCESS_DENIED`）；其余随包模块（`IntelMSR` / `IntelPCHThermal` / `IntelMCHBAR` / `RyzenSMU` / `Nvidia`）不提供端口通道，官方 `LpcIO` 只放行 SuperIO 与 SuperIO BAR 端口且拒绝低于 `0x100` 的端口。DSDT 中的 `ECMD` / `ECAD` 也只经 `0x6C` / `0x68` 的 `ECEX` 区域直连，未通过 WMI 暴露。

因此用户态要访问本节 PMC2 接口，只能再引入 InpOut 类 ring0 端口驱动；这与 Q-Control 仅使用官方 PawnIO 模块、不随包分发裸端口驱动的约束冲突。Q-Control 不实现、不接入本节接口，也不为它放宽现有写入保护。

---

实现位置：EC 读写与帧解析在 `ControlCenter/src/QControl.Core/Ec/`，命令表与能力位在 `ControlCenter/src/QControl.Core/Model/`，真实 WMI 调用在 `ControlCenter/src/QControl.Hal/Ec/EcHal.cs`；机型差异走 `devices/*.json`（见 [`DEVICES.md`](DEVICES.md)）。
