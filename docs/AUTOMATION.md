# 自定义自动化与命令行

[文档索引](README.md) · [架构与代码入口](ARCHITECTURE.md) · [协议与安全边界](PROTOCOL.md)

## 自动化规则

规则保存在 `model.json` 的 `presets.perf.automation`，**默认关闭**。规则按列表从上到下匹配，
第一条满足条件的生效（越靠上优先级越高）；弹窗里可用每条右侧的 ↑ / ↓ 调整顺序，
或直接用 `--cli automation set` 调整 JSON 里的数组顺序。采样线程每两拍评估一次，
条件连续两拍命中才生效、连续两拍失配才退出，避免进程启动器或电源读数抖动导致来回切换。
温度条件另需连续超阈值达到设定秒数，并带 3 ℃ 退出滞回。

```json
{
  "enabled": true,
  "rules": [
    {
      "id": "game-on-ac",
      "name": "插电游戏",
      "enabled": true,
      "when": {
        "ac": "plugged",
        "battery_min": 20,
        "battery_max": 90,
        "cpu_temp_over": 82.5,
        "gpu_temp_over": 78,
        "temp_hold_s": 10,
        "processes": ["Game.exe"]
      },
      "then": {
        "mode": "game",
        "brightness": 80,
        "cpu_config": "c2",
        "power_plan": "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
        "fan": "game"
      },
      "restore": true
    }
  ]
}
```

### 字段

| 字段 | 说明 |
|---|---|
| `enabled` | 总开关。关闭时如果当前有生效规则且 `restore=true`，下一拍会先按规则恢复再停用 |
| `rules` | 规则列表，最多 32 条，**按数组顺序取第一条匹配的**（数组下标越小优先级越高） |
| `id` / `name` | 标识与显示名；`id` 重复会被拒绝，缺省自动编号 |
| `enabled` | 单条规则开关（默认 `true`） |
| `when.ac` | `any`（默认）/ `plugged` / `unplugged`；与拔电自动切换模式共用「已确认」的供电形态（2.5 秒确认门，避免偶发假拔电误触发）；读不到供电状态时插电/电池规则都不命中 |
| `when.processes` | 进程名列表（忽略大小写与 `.exe` 后缀，最多 32 个）；为空表示不限制。多个条件之间是 **AND** |
| `when.foreground` | 前台窗口条件：焦点窗口所属进程名列表（与 `when.processes` 同一归一口径，最多 32 个）；为空表示不限制。锁屏、无焦点窗口或拿不到前台进程时不命中 |
| `when.battery_min` / `when.battery_max` | 电池电量区间（`0~100` 整数，含端点）；任一留空表示不限。无电池或读数缺失时，含电量条件的规则不命中 |
| `when.cpu_temp_over` / `when.gpu_temp_over` | CPU / GPU 温度阈值（`30~110` ℃，可含一位小数）；任一超过即进入持续计时，两路都设时任一命中即可 |
| `when.temp_hold_s` | 温度需连续超过阈值的秒数（`1~60`，缺省 `10`）；命中后需降到「阈值 − 3 ℃」以下才解除。读数越界（超出 `1~115` ℃）按未命中处理 |
| `then.mode` | `office` / `game` / `beast`，走与界面相同的四道门 + arm + 写后读回 |
| `then.brightness` | `0~100` 整数，内建屏亮度（WMI 写入并回读） |
| `then.cpu_config` | `c1` / `c2` / `c3`，切到对应那套 CPU 配置（总开关关着时只改选择、不写 MSR） |
| `then.power_plan` | Windows 电源计划 GUID（`powercfg /setactive`，看退出码；大小写不敏感，存盘归一成小写） |
| `then.fan` | `ec` = 交回 EC 固件自动曲线；`office` / `game` / `beast` = 套用散热页对应性能模式保存的曲线预设；手动转速下跳过 |
| `restore` | 规则退出时是否还回进入前的设置（默认 `true`；只还回**仍是我们改成的那个值**，用户中途手动改过的不抢回） |

每条规则至少要有一个动作（`mode` / `brightness` / `cpu_config` / `power_plan` / `fan`）。
规则不会直接读写 EC：模式切换复用 `SwitchModeForAuto`（管理员、总闸、机型校验、arm、回读、
温控保护全部保留），亮度复用 `ScreenBrightness.Set`，CPU 配置复用 `SetActiveCpuConfig`，
电源计划复用 `PowerPlans.SetActive`，风扇动作复用 `FanCurveEngine` 的 `SetEnabled` / `SetBind` /
`Update` / `Start`；不写 `perf.last_mode`，也不动拔电自动切换模式的
`auto-switch.json`。写入失败只记录 `last_error` 与日志，不反复重试。未知字段会被忽略（兼容旧配置与手写 JSON）。

动作按固定顺序执行：**模式 → 电源计划 → 亮度 → CPU 配置 → 风扇曲线**。电源计划必须排在亮度之前：
切换 Windows 电源计划会重放该计划的亮度索引，若先设亮度再切计划，刚设好的亮度会被覆盖
（规则同时设 `brightness` 与 `power_plan` 时尤其明显）；风扇曲线排在最后，避免模式切换按「跟随模式」
换过的曲线盖掉规则预设。退出恢复同样按这一顺序执行，风扇恢复排在模式恢复之后。

> 历史配置里若还留着 `presets.perf.link`（旧版进程联动，无界面、默认关闭），会被直接忽略；
> 其残留的 `auto-switch.json` 中 `reason="link"` 账目开机时作废。进程类自动切换统一改用本页规则。

### 与「跟随性能模式」、TS / XTU 的关系

- **电源计划跟随性能模式**：切模式本身会按 `presets.perf.follow_power_plan` 联动一次 Windows
  电源计划。规则里的 `power_plan` 排在模式之后执行，所以规则生效时**以规则指定的计划为准**；
  退出时先取退出瞬间的计划、再还模式，最后按「退出瞬间仍是规则设的计划」把计划还回**进入
  规则前**的那条（不是模式联动后的那条），所以同时改模式和计划也能精确还原。规则生效期间
  若用户又手动切模式（FN / 界面 / 拔电联动），跟随模式会照常改计划，规则不会反复抢回。
- **CPU 配置**：总开关关着时只改选择、不写 MSR，TS / XTU 在不在跑都不影响。总开关开着时
  走与界面相同的 `SetCpuLimit`：ThrottleStop / Intel XTU 正在运行会被直接拒绝（不写 MSR），
  `SetActiveCpuConfig` 把选择退回原套并返回失败原因，自动化只记 `last_error`、不重试；
  退出 TS / XTU 后规则再次触发或重启程序即可正常套用。

### 与其它自动行为的边界

- **拔电自动切办公**：`presets.perf.auto_office_on_battery` 仍按自己的确认门工作，不受规则关闭；
  规则退出恢复时只还原「当前值仍是我们改成的那个值」的项，不会把拔电切办公或用户手动选的模式抢回去。
- **开机恢复上次模式**：65 秒恢复窗口内若自定义自动化已经生效，开机重放 `last_mode` 自动让位，
  避免把规则选的模式盖回旧模式。
- **两条规则直接切换**：不插入「先完全退出旧规则」的空档，而是按旧规则的 `restore` 逐项结算——
  新规则也设成同一值的动作继续保留进入前的值（不重复写硬件），其余按旧规则决定是否还回；
  因此 `restore=false` 的旧规则改过的设置不会被下一条规则的退出恢复误还原。
- **亮度与电源计划**：按既有口径，写内建屏亮度会同时改写「当前电源计划的亮度索引」（每条计划各自记亮度）。
  规则调亮度或退出还亮度时，当前那条电源计划的亮度索引会跟着变，这是原有亮度机制的语义，不是规则单独覆盖。
- **风扇曲线动作**：套用预设时先临时切到固定模式并写入对应模式的曲线，再开启「自定义风扇」
  （走 `SetEnabled(true)` 的管理员、EC 总闸、机型许可、曲线非空等全部闸门；先写配置再开启，
  全局曲线为空也能靠模式曲线通过开启校验），退出时按进入前的快照还原 `curve_enabled`、
  `bind_mode`、`fixed_mode`、`mode` 与全局曲线；进入前交给固件控制的，退出时再次执行
  `ReleaseToEc` 交回。手动转速是用户明确钉住的设置，规则不改也不抢，风扇动作（预设与 `ec`）
  直接跳过并记入 `last_error`；观察原厂 / 一键采集期间同样跳过风扇动作与恢复。
  曲线因故障自停时由既有的 `HealFanCurve` 负责恢复，规则不逐拍抢写 EC。

### 配置被删改、或引用的设置不可用时

- **关闭总开关 / 禁用、删除、改动生效中的规则**：如果旧规则 `restore=true`，下一拍先按旧规则
  恢复，再按新配置重新评估（采样线程执行，和正常退出走同一条通道）。只改名称、条件或其它
  规则时，生效中的规则保持不变，「进入前的值」也不会丢；退出时照常恢复。
- **整份配置被外部清掉**（手改 `model.json`、恢复出厂设置）：仍按记住的旧规则恢复；
  若旧规则 `restore=false` 则只清除状态。
- **规则引用的电源计划被删掉**：`powercfg /setactive` 返回非 0 → 只把原因记进 `last_error`
  （弹窗「上次失败」可见），同一条规则的其它动作照常执行；规则不会反复重试，也不会崩溃。
  弹窗列表与编辑表单会把该计划显示为「当前不可用 · GUID」，改成别的计划或「不改变」即可。
- **规则引用的 CPU 配置**：只有 `c1 / c2 / c3` 三个固定槽位，没有删除操作，改名不影响规则
  （规则存的是键）。槽位被复位 / 清空后，切到该套会按默认或固件默认值套用，不会失败。
- **进程名单里的程序不存在**：只是永远匹配不到，不影响其它规则。
- **前台窗口条件拿不到焦点进程**（锁屏、无焦点窗口、进程刚退出）：该拍按不命中处理，
  规则连续两拍不命中即退出恢复；不会因为一次读不到而反复切换。

### 管理方式

- **设置页**：设置 › 自动化 › 管理规则…。弹窗里可以开关总开关、启用/停用单条规则、
  新增 / 编辑 / 删除规则、用 ↑ / ↓ 调整优先级（列表上方有匹配顺序说明，每行带序号），
  条件可选电源形态、电池电量区间、CPU / GPU 温度持续阈值、进程名单与前台窗口，动作可选性能模式、
  屏幕亮度、CPU 配置、电源计划与风扇曲线（含交回 EC 自动曲线），并看到当前生效规则、
  最近事件与上次失败原因。编辑表单按「触发条件 / 执行动作 / 退出行为」分区展示。
  改动都走 `POST /api/automation` 并以后端回包重画，非法输入在表单里直接提示。

- **命令行**（操作正在运行的实例，默认 `127.0.0.1:8765`）：

```powershell
QControl.exe --cli automation show
QControl.exe --cli automation enable
QControl.exe --cli automation disable
QControl.exe --cli automation set .\rules.json
```

- **HTTP**（`POST` 需要 `X-QC-Token`，即管理员终端）：

```powershell
GET  /api/automation    # 返回 {ok, enabled, active_rule_id, last_event, last_error, rules}
POST /api/automation    # 整份替换 {enabled, rules}；字段非法一律 400，不静默改值
```

## 命令行（`--cli`）

`QControl.exe --cli` 只作为客户端，通过本地 HTTP API 操作**正在运行**的实例；不另起后端、
不弹 UAC、不打开窗口。写命令需要读取程序目录里的 `.api-token-<端口>`（仅管理员可读），
请在管理员终端中执行。

| 命令 | 说明 |
|---|---|
| `status [--json]` | 当前模式 / 供电 / 电池 / CPU·GPU 读数 |
| `mode [office\|game\|beast]` | 查看或切换性能模式 |
| `brightness <0-100>` | 内建屏亮度 |
| `automation show\|enable\|disable\|set <file>` | 查看或修改自动化规则 |
| `get <path>` | 调只读接口（如 `/api/status`、`/api/guard`） |
| `post <path> [json]` | 调写接口（如 `post /api/ec/perf '{"mode":2}'`） |

通用选项：`--port <n>` 指定实例端口，`--json` 让 `status` 输出原始 JSON。

## 测试

- 规则解析 / 严格校验 / 状态机（防抖、优先级、恢复、配置重提时的保持判定）见 `ControlCenter/tests/QControl.Tests/AutomationTests.cs`。
- 弹窗草稿模型（表单 ↔ JSON、进程名单拆分、保存前校验、摘要、新增动作校验）见 `ControlCenter/tests/QControl.App.Tests/AutomationDraftTests.cs`。
- 命令行参数解析、状态摘要与令牌/路由契约见 `ControlCenter/tests/QControl.App.Tests/AppLayerTests.cs`。
- 契约自检（`QControl.exe --selftest`）会核对 `/api/automation` 的 DTO 往返与缺测表达。
