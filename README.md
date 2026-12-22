# CodexRoutes

Windows 下的 Codex 调用查看工具，用来看每次请求的模型、接口、耗时和 token 用量。开启通信分析后，选中记录可以对照请求体、响应头和响应体里各自返回的模型名。

[下载 Windows 便携版 v2.0.0](https://github.com/SkyEyeController/CodexRoutes/releases/download/v2.0.0/CodexRoutes-v2.0.0-windows.zip) · [更新说明](https://github.com/SkyEyeController/CodexRoutes/releases/tag/v2.0.0) · [SHA-256 校验值](https://github.com/SkyEyeController/CodexRoutes/releases/download/v2.0.0/SHA256SUMS.txt) · [使用手册](docs/reference.md) · [MIT 许可](LICENSE)

![CodexRoutes v2.0.0 主窗口示例，查看调用记录、模型名称和性能指标](docs/dashboard.png)

## 开始使用

需要 Windows 10/11 和 .NET Framework 4.8。解压后运行 `CodexRoutes.exe`，主窗口显示最近 24 小时的本地记录，每秒刷新。

只想看本地日志、不启用本机监听和自动接入时，带参数启动：

```powershell
.\CodexRoutes.exe --logs-only
```

### 用 ChatGPT 账号接入桌面版

Codex 已通过 `custom` 提供商直连 ChatGPT 时，工具会沿用现有登录，不用填接口地址或 API Key（[查看支持的配置](docs/reference.md#desktop)）。

1. 点「桌面接入」，需要以后自动接管就勾选「以后启动时自动接入此提供商」，点「确认接入」。
2. 完全退出并重开 Codex，发一个任务。
3. 左下角出现「已收到通信」后，点列表上方的「通信」查看。

使用说明：

- 启用自动接入后，先开本工具再开 Codex；结束时先关 Codex 再关本工具。
- 接入期间会在 `config.toml` 的 `[model_providers.custom]` 下临时写入本机地址，使用该配置的会话会把认证信息和对话经本机转发到 `chatgpt.com`。正常退出时会自动移除这行配置；点「断开桌面」会同时取消自动接入。
- 多任务并行时，打开「接入设置」可查看 HTTP 和 WebSocket 的当前连接数、峰值和最近异常。两种协议各限 64 个连接，总计 128。

## 记录来源与字段

详情页右上角标明了数据来源：

| 来源 | 说明 |
| --- | --- |
| 仅日志 | Codex 本地记录的请求或用量。表格里的「已匹配」表示请求和用量已配对。 |
| 通信 | 经本机转发抓到的请求。进行中、失败或缺少响应 ID 的调用也会显示。 |
| 通信 + 日志 | 按完整响应 ID 将已完成的通信记录和本地用量合并到同一行。 |

「服务端报告」优先取响应体里的模型名，其次是响应头和 Codex 日志，三处都没有时显示「未报告」。点「模型不同」可以筛出名称不一致的调用，逐条核对别名和版本号。

如果列表里只有日志记录，看左下角状态：显示「通信就绪」说明还没收到转发请求，确认已开启桌面接入并彻底重启 Codex 后再试；已经显示「已收到通信」的，直接切到「通信」按时间查找尚未合并的记录。

![CodexRoutes v2.0.0 通信明细示例，第三条调用的请求体和响应头为 sample-model，响应体为 sample-other](docs/communication.png)

## 性能对比与测验

选中一条记录点「对比历史表现」，可查看首 token 耗时、首输出项延迟、平均输出速度和推理占比。历史样本按模型、推理强度和接口等条件自动匹配；同类可比记录达到 12 条后，点「表现异常」可查看明显偏离基准的调用。

做重复测试时，打开「能力测验」选择编程逻辑或长上下文题，发到新的 Codex 会话，把返回的六行答案贴回测验窗口点「本地评分」，点「记录成绩」可保存分数。

## 命令行

`RouteCli.exe` 按行输出 JSON（每行一条记录）：

```powershell
.\build\RouteCli.exe --once --limit 12   # 读取最近 12 条
.\build\RouteCli.exe --watch --limit 0   # 持续跟踪新调用
```

[临时 CLI 会话与自定义上游](docs/reference.md#cli) · [输出参数](docs/reference.md#options) · [数据保存与配置恢复](docs/reference.md#data)

## 从源码构建

编译器和 WPF 组件随 .NET Framework 4.8 自带，在 PowerShell 中运行：

```powershell
git clone https://github.com/SkyEyeController/CodexRoutes.git
Set-Location CodexRoutes
.\build.ps1 -Test
```

构建产物为 `CodexRoutes.exe` 和 `build\RouteCli.exe`。只用桌面版时复制 `CodexRoutes.exe` 即可。

---
