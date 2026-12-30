# Q-Control 架构与代码入口

[文档索引](README.md) · [解决方案](../ControlCenter/QControl.slnx) · [构建与测试](../CONTRIBUTING.md)

后台独占硬件和 8765 端口。[UiProcess](../ControlCenter/src/QControl.App/Ui/UiProcess.cs) 按需启动 WPF 子进程，关窗后子进程退出。[UiBridge](../ControlCenter/src/QControl.App/Ui/UiBridge.cs) 使用当前用户专属管道并核验双方进程 ID，调用范围由[分发表](../ControlCenter/src/QControl.App/Ui/LocalApi.Dispatch.cs)限定。可运行 `--ui-bridge-selftest` 在不启动硬件服务的情况下验证通信。排查读数问题时先区分三个环节：设备是否允许访问、最近一次采样是否成功、界面是否拿到了新快照。

窗口默认沿用 WPF 硬件加速策略。需要降低窗口进程的私有提交内存时，可在启动后台前设置环境变量 `CC_UI_RENDER=software`，让子进程使用软件渲染。总览曲线刷新时 CPU 用量可能增加。删除变量并重新启动后台即可恢复默认策略。此选项不改变采样频率和硬件控制。

## 从硬件到界面

1. **识别设备。** [DeviceProfile](../ControlCenter/src/QControl.Core/Devices/DeviceProfile.cs) 合并内置与本机档案，[DeviceResolver](../ControlCenter/src/QControl.Core/Devices/DeviceResolver.cs) 匹配身份。[Device](../ControlCenter/src/QControl.Core/Devices/Device.cs) 给出本机信任状态和 SYS 通道条件。命中型号不代表允许写入。
2. **采集数据。** [EcHal](../ControlCenter/src/QControl.Hal/Ec/EcHal.cs) 处理 EC 访问，[GmWmi](../ControlCenter/src/QControl.Hal/Wmi/GmWmi.cs) 负责底层传输。CPU、GPU 原生读数在 EC 通信关闭时仍可能可用。
3. **生成快照。** [AppState](../ControlCenter/src/QControl.App/AppState.cs) 组织后台采样，[状态汇总](../ControlCenter/src/QControl.App/AppState.Status.cs) 拼装结果。托盘使用精简采样，界面请求全量数据后补齐展示字段。
4. **展示结果。** [LocalApi](../ControlCenter/src/QControl.App/Ui/LocalApi.cs) 读取缓存快照，避免 UI 线程直接轮询硬件。[MainWindow](../ControlCenter/src/QControl.App/Ui/MainWindow.xaml.cs) 处理首帧与过期提示。先查[采样统计](SAMPLING.md)，再定位到采集、写盘或界面刷新。

## 修改入口

| 任务 | 首先检查 | 必须保持的约束 |
| --- | --- | --- |
| 机型适配 | [采集流程](../ControlCenter/src/QControl.App/MachineAdopt.cs)、[档案导入](../ControlCenter/src/QControl.App/PackImportCli.cs) | 正式档案在 `ControlCenter/devices/`，草案须复核。见[适配规范](DEVICES.md) |
| 风扇和 EC 控制 | [命令表](../ControlCenter/src/QControl.Core/Model/CmdTable.cs)、[硬件访问层](../ControlCenter/src/QControl.Hal/Ec/EcHal.cs) | 保留写入门禁、温控和交还固件流程。见[协议](PROTOCOL.md) |
| 配置持久化 | [ModelStore](../ControlCenter/src/QControl.Core/Model/ModelStore.cs)、[默认种子](../ControlCenter/model.seed.json) | 区分发布默认值和用户运行时配置，勿提交本机 model.json |
| 更新与打包 | [更新检查](../ControlCenter/src/QControl.App/Updates/UpdateChecker.cs)、[打包脚本](../ControlCenter/scripts/pack-release.ps1) | [VERSION](../ControlCenter/VERSION) 是版本来源，两种包的默认配置须一致 |
| 验证与发布 | [持续集成](../.github/workflows/ci.yml) | 编译和测试不代替真机复核 |

## 配置与日志位置

安装版使用 `%ProgramData%\Q-Control`，绿色版从实际运行的 `model.json` 所在目录查找本机资料。先确认当前实例的目录，再查其下的 `devices/` 和 `logs/`，避免混用源码目录、已安装版本和其他调试实例。分享资料前按[安全政策](../SECURITY.md)脱敏。
