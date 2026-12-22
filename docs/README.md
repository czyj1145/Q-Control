# Q-Control 技术文档

[安装与下载](../README.md#下载) · [English](../README.en.md#download) · [构建和测试](../CONTRIBUTING.md) · [安全报告](../SECURITY.md)

| 要解决的问题 | 从哪里开始 |
| --- | --- |
| 改界面、查数据流或定位模块 | [架构与代码入口](ARCHITECTURE.md) |
| 为什么识别到型号却没有风扇读数 | [机型识别、采集与权限](DEVICES.md) |
| 某条 EC 命令是否允许使用 | [协议与安全边界](PROTOCOL.md)和对应机型档案 |
| 界面首帧慢、读数停更或历史写盘耗时 | [采样诊断](SAMPLING.md) |
| 追溯特定机型和固件的适配依据 | [历史验证记录](DEVICE-HISTORY.md) |
| 核对驱动、模块来源和依赖许可 | [第三方说明](../third_party/README.md) |

未适配机型在常规运行中不进行 EC 通信。用户主动发起的采集有单独的权限和确认流程。历史记录只描述当时的设备和固件，不能据此放宽当前保护条件。
