# 参与 Q-Control 开发

[技术文档索引](docs/README.md) · [架构与代码入口](docs/ARCHITECTURE.md)

[GitHub](https://github.com/czyj1145/Q-Control) 是主仓库，[Gitee](https://gitee.com/czyj1145/Q-Control) 是镜像。较大改动先开 [Issue](https://github.com/czyj1145/Q-Control/issues)，每个 PR 只解决一个问题。安全漏洞请按 [SECURITY.md](SECURITY.md) 私下报告。

## 构建与测试 / Build and test

在 Windows x64 安装 .NET 10 SDK，从仓库根目录运行以下命令。首次构建需要还原 NuGet 依赖。无需个人签名证书。

On Windows x64 with the .NET 10 SDK, run these commands from the repository root. No signing certificate is required.

```powershell
dotnet build ControlCenter/QControl.slnx -c Release -p:SignBinaries=false
dotnet test ControlCenter/tests/QControl.Tests/QControl.Tests.csproj -c Release -p:SignBinaries=false
```

解决方案包含桌面程序、核心库、硬件访问层、探测工具、测试、安装器和绿色版启动器。提交前确认测试通过。新增行为附单元测试，修复缺陷时说明复现条件和验证结果。

## 硬件改动

- 协议、命令和写入保护见 [PROTOCOL.md](docs/PROTOCOL.md)。机型匹配与采集见 [DEVICES.md](docs/DEVICES.md)。采样延迟见 [SAMPLING.md](docs/SAMPLING.md)。
- 改动涉及 EC、风扇、背光、性能、显卡模式或机型写入权限时，在 PR 中写明机型、系统、验证方式和未验证项。合并前须在真机复核原厂行为，单测无法替代这一步。
- 不提交本机运行配置、原始日志、凭证和打包产物。共享采集记录前，将序列号、UUID、主机名、MAC 和个人路径替换为占位符。

## 提交与检查

普通提交用一行 `type(scope): 中文标题`，例如 `fix(ui): 修复温度缺失时的显示`。按 [PR 模板](.github/PULL_REQUEST_TEMPLATE.md) 说明影响范围。

运行 `python .github/scripts/check_repo.py` 可在本地检查版本徽章、文档链接与已跟踪文件。使用 Python 3.10 或更高版本，无额外依赖。

发布正式版后，GitHub Actions 核对两端标签与附件。若 Gitee 尚未同步，可在同步后手动运行 **Verify release mirror**，填写如 `v0.3.6` 的标签。此检查只读取公开数据，不上传或覆盖文件。
