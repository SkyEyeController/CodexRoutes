# CodexRoutes

CodexRoutes 是一个 Windows 桌面工具，用来查看 Codex 每次调用的模型、接口、耗时和 token 用量。接入通信分析后，选中一条记录就能对照请求体、响应头和响应体里的模型名。

**[下载 Windows 便携版 v2.0.0](https://github.com/SkyEyeController/CodexRoutes/releases/download/v2.0.0/CodexRoutes-v2.0.0-windows.zip)** · [更新说明](https://github.com/SkyEyeController/CodexRoutes/releases/tag/v2.0.0) · [SHA-256 校验值](https://github.com/SkyEyeController/CodexRoutes/releases/download/v2.0.0/SHA256SUMS.txt) · [使用手册](docs/reference.md) · [MIT 许可](LICENSE)

![CodexRoutes 主窗口，选中一条已与日志合并的通信记录，下方展示首 token 耗时、输出速度和推理占比](docs/dashboard.png)

## 开始使用

需要 Windows 10 或 11 和 .NET Framework 4.8。解压后双击 `CodexRoutes.exe`，主窗口会显示最近 24 小时的本地调用记录，每秒刷新一次。

### 用 ChatGPT 账号接入桌面版

如果 Codex 已经通过 `custom` 提供商直连 ChatGPT，监视器可以沿用当前登录，无需填写网址或 API 密钥。[查看支持的配置](docs/reference.md#desktop)

1. 点 **桌面接入**，按需勾选 **以后启动时自动接入此提供商**，再点 **确认接入**。
2. 完全退出 Codex，重新打开后发起一个任务。
3. 等左下角显示 **已收到通信**，点列表上方的 **通信**，选择这次调用。

启用自动接入后，先开监视器，再开 Codex。结束时先退出 Codex，再关监视器。

同时运行多个任务时，打开 **接入设置** 可以查看 HTTP 和 WebSocket 各自的连接数、连接峰值和最近异常。两种协议各有 64 个名额，最多同时接入 128 个连接。

接入期间，监视器会在 `config.toml` 的 `[model_providers.custom]` 下临时写入本机地址。使用这份配置的会话都会经本机把认证信息和对话转发到 `chatgpt.com`。正常退出时监视器会移除这行配置。点 **断开桌面** 可同时取消自动接入。

只想看日志时，在解压目录运行 `.\CodexRoutes.exe --logs-only`。这次启动会跳过本机监听和自动接入。

## 看懂一条调用

详情右上角标明了这条记录的数据来源。

| 来源 | 这条记录包含什么 |
| --- | --- |
| 仅日志 | Codex 本地记录的请求、用量或两者。表格里的“已匹配”表示请求和用量已配对。 |
| 通信 | 监视器实际转发的请求。进行中、失败或缺少响应 ID 的调用也会显示。 |
| 通信 + 日志 | 监视器按完整响应 ID 把已完成的通信和用量记录合并到同一行。 |

**服务端报告** 优先显示响应体里的模型名，其次是响应头和 Codex 日志。三个来源都没有提供名称时显示“未报告”。点 **模型不同**，可以集中查看名称有差异的调用，逐条核对别名和版本号。

**点开后仍然只有日志？** 先看左下角。“通信就绪”表示监视器正在等请求。确认桌面接入后重启 Codex，再发起新任务。如果已经显示“已收到通信”，切到 **通信**，按时间查找尚未与日志合并的记录。

![通信明细中，示例请求和响应头为 sample-model，响应体为 sample-other](docs/communication.png)

## 比较性能

选中一条调用，点 **对比历史表现**，查看本轮首 token 耗时、首输出项延迟、平均输出速度和推理占比。监视器按模型、推理强度和接口等条件匹配历史样本。至少有 12 条可比记录后，点 **表现异常** 可查看哪些调用偏离了平时的水平。

做重复测试时，打开 **能力测验**，选择编程逻辑或长上下文题。把题目发到新的 Codex 会话，将六行答案粘回测验窗口，点 **本地评分**。点 **记录成绩** 可保存本次分数。

## 命令行

`RouteCli.exe` 每行输出一条 JSON。下面两条命令分别读取最近 12 条记录和持续跟踪新调用。

```powershell
.\build\RouteCli.exe --once --limit 12
.\build\RouteCli.exe --watch --limit 0
```

[临时 CLI 会话与自定义上游](docs/reference.md#cli) · [输出参数](docs/reference.md#options) · [数据保存与配置恢复](docs/reference.md#data)

## 从源码构建

在 Windows PowerShell 中运行，编译器和 WPF 组件随 .NET Framework 4.8 提供。

```powershell
git clone https://github.com/SkyEyeController/CodexRoutes.git
Set-Location CodexRoutes
.\build.ps1 -Test
```

构建生成 `CodexRoutes.exe` 和 `build\RouteCli.exe`。单独使用桌面版时，复制主程序即可。

[报告问题](https://github.com/SkyEyeController/CodexRoutes/issues)时，请附上 Windows 和 Codex 版本、复现步骤及脱敏截图。
