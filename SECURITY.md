# 安全策略

Q-Control 以管理员权限运行、直接写入 EC，并在本机监听 HTTP 端口，安全边界如下。

## 支持范围

仅适用于最新发布版本，版本号以 [`ControlCenter/VERSION`](ControlCenter/VERSION) 与 Releases 为准；旧版本请先升级再反馈。

## 报告渠道

请勿通过公开 Issue 报告。GitHub 私密通道：<https://github.com/czyj1145/Q-Control/security/advisories/new>（Security → Report a vulnerability）。可附日志，须先脱敏。Gitee 镜像无此功能。

## 安全问题范围

按影响由高到低：

| 类别 | 具体表现 |
|---|---|
| **EC 写入越界** | 在未标定机型上绕过 `assert_bounds()`、总闸或 `arm()` 写入；或写入 `0x0400` 等禁用命令 |
| **提权面** | 普通权限进程借自启任务取得管理员权限；或只读实例执行写操作 |
| **本地 HTTP 面** | `127.0.0.1:8765` 端点可导致写入、任意文件读取或命令执行；存在 CSRF 风险；或监听非回环地址 |
| **隐私泄漏** | 向外发送序列号、UUID、主机名、MAC 或用户名；日志未脱敏；更新检查除版本号外携带其他信息 |
| **供应链** | 构建脚本、发布载荷或更新检查结果可被替换；签名校验可绕过 |

### 本地 HTTP 面的边界（2026-12-06）

本程序以管理员身份常驻，`127.0.0.1:8765` 对本机任何进程都可达，所以：

- **写接口**（除 `POST /api/app/quit`）与 `GET /api/debug/ecram` 要求请求头带
  `X-QC-Token`（或 `Authorization: Bearer`）。令牌在每次启动时随机生成，写在程序目录的
  `.api-token-<端口>`，ACL 只给 SYSTEM 与 Administrators —— 普通权限进程读不到，也就调不动；
- 所有请求还要求 `Host` 是回环名、`Origin` 是本服务自身（防 DNS rebinding 与浏览器跨站表单），
  带请求体的 POST 只收 `application/json`；
- 因此**普通权限进程无法借本程序写 EC / 写 MSR / 重启**；它最多能做的写操作是让本程序优雅退出
  （`/api/app/quit`，风扇交回固件，没有提权收益）；
- 只读接口保持开放：`/api/status` 等要能直接 `curl` / 浏览器打开排障。取令牌的方式见
  [`docs/PROTOCOL.md`](docs/PROTOCOL.md) 第五节。
- 绿色版（解压在用户可写目录）里，令牌文件与 exe 同属"用户可改"：能改令牌的进程本来就能换掉
  exe，因此不构成新增的提权面。

以下属既定设计，**不属于**安全问题：

- 首次启动请求 UAC：EC 写入必须提权，零 UAC 由 HighestAvailable 计划任务实现。
- 未标定机型读不到温转速：`ec.layout` 未标定，属能力边界。
- 任务管理器强杀后风扇停在最后写入值：跳过退出流程，应走 `stop.cmd` 或托盘退出。
- 自签名证书触发 SmartScreen：见 README「下载」。

## 发布物校验与供应链

- 发布包由 [`.github/workflows/release.yml`](.github/workflows/release.yml) 从 tag 构建
  （构建 → 测试 → 打包 → 安装器自检 → 生成证明），并同时提供 `SHA256.txt` 与
  GitHub Artifact Attestation（SLSA 构建来源证明）。
- 可核对来源：`gh attestation verify <文件> --repo czyj1145/Q-Control`；或对照发布页
  `SHA256.txt`（PowerShell `Get-FileHash -Algorithm SHA256 -LiteralPath <文件路径>`）。
- 自签名 Authenticode 证书只消除「未知发布者」提示，**不构成第三方信任**；不要把签名者
  名称当作真实性依据，以 `SHA256.txt` 与 attestation 为准。Gitee Releases 附件由维护者
  另行上传，同样附 `SHA256.txt`，但 attestation 仅在 GitHub 发布页提供。
- 发布包不携带 PDB；符号文件由发布工作流单独归档（工作流 artifact，保留 400 天），
  配合 SourceLink 可把崩溃栈定位到具体提交与行号。
- 依赖更新由 Dependabot 提 PR，代码扫描由 CodeQL 定期运行；GitHub Actions 一律固定到
  完整 commit SHA（`check_repo.py` 会检查）。

## 处理流程

先实机复现并确认影响范围，再决定私密修复发布或转公开讨论。修复发布时致谢报告者，可要求匿名。

## 日志脱敏

提交前须脱敏：`%ProgramData%\Q-Control\logs\cc-<日期>.log`、`/api/hardware` 返回、「关于 › 机型适配」采集结果。涉及整机 / 主板 / 硬盘序列号、SMBIOS UUID、计算机名、MAC、IP、Windows 用户名与安装路径——统一替换为 `EXAMPLE-*`，定位问题不需要真实值。
