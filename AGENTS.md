# Q-Control 项目约定

[技术文档索引](docs/README.md) · [架构与代码入口](docs/ARCHITECTURE.md)

- 先区分已有改动与本次任务，只提交本次文件。避免无关格式化和重构。普通提交用一行 `type(scope): 中文标题`，必要时补充原因或验证结果。
- 主程序在 `ControlCenter/src`，测试在 `ControlCenter/tests`，正式机型档案只维护 `ControlCenter/devices/*.json`。构建、验证和反馈要求见 [贡献指南](CONTRIBUTING.md)。
- 修改 EC、风扇、温控、功耗或机型适配前，核对 [协议](docs/PROTOCOL.md)、[档案规则](docs/DEVICES.md) 与对应机型。保留禁写地址、机型校验、管理员权限、写入总闸、arm、限速、温控及故障恢复机制。未适配设备常规运行时禁止 EC 读写，主动采集须遵循独立的确认流程。禁止为了测试绕过保护或强杀控制进程。
- 新行为补测试，修复缺陷尽量提供回归用例。硬件写入变更需真机复核原厂行为。日志与采集资料先脱敏，安全问题按 [安全政策](SECURITY.md) 私下报告。
- 版本以 `ControlCenter/VERSION` 为准。版本提交仅更新该文件和中文版 README 的发布徽章，标题为 `chore(release): x.y.z`。不擅自升版、发布、推送、改写历史或操作真实设备。
