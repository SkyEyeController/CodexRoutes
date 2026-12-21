# CodexRoutes 使用手册

[返回首页](../README.md) · [桌面接入](#desktop) · [临时会话](#cli) · [命令行参数](#options) · [字段与性能](#fields) · [本地数据](#data)

<a id="desktop"></a>

## 桌面接入

桌面版启动时会在 `127.0.0.1` 上监听一个随机端口。**桌面接入** 将使用同一份配置的 Codex 会话指向这个端口，监视器再把请求转发到 `https://chatgpt.com/backend-api/codex`。每次启动都会生成新的临时地址，已经运行的 Codex 需要重启才能读到新地址。

### 支持的配置

Codex 主目录取自 `CODEX_HOME`，默认是 `%USERPROFILE%\.codex`。在这个目录的 `config.toml` 里核对以下设置。

| 位置 | 设置 |
| --- | --- |
| 文件顶层 | `model_provider = "custom"` |
| `[model_providers.custom]` | 已有 `name`、`wire_api = "responses"` 和 `requires_openai_auth = true` |
| WebSocket | `supports_websockets` 可省略，设置时为 `true` |
| 地址与认证 | 使用 ChatGPT 账号直连官方服务，提供商下没有自定义地址、密钥或其他认证设置 |

程序只修改能识别的本地普通文件。多提供商、配置档、复杂 TOML 或环境变量覆盖可能使自动接入不可用。保留现有配置时，可以直接看日志，或按下节方法给单个 CLI 会话指定地址。

![接入设置显示 ChatGPT 上游和遮蔽后的本机地址](chatgpt-preset.png)

### 日常操作

- **暂停刷新** 暂停主列表更新。关闭 **接入设置** 窗口后转发仍会继续。
- **停止转发** 关闭监听，清空通信摘要，并恢复自动接入时修改的配置。下次启动仍沿用已记住的选择。
- **断开桌面** 恢复配置并取消自动接入。重启 Codex 后新配置生效。
- **恢复配置** 用于异常退出后清理失效地址。具体步骤见[配置恢复](#recovery)。

<a id="cli"></a>

## 临时 CLI 会话与自定义上游

使用上面的 ChatGPT 配置时，点主窗口的 **启动 CLI** 可为单个新进程指定临时地址。此操作保留原配置文件。快捷按钮从 PATH 查找 Windows 商店版 Codex 附带的 `codex.exe`，需要支持 `--no-daemon`。

### 已有其他提供商

1. 退出使用转发的会话。在 **接入设置** 中点 **停止转发**，再点 **改用自定义地址**。
2. 填入原提供商的 HTTPS 基础地址，省略末尾的 `/responses`。认证信息和对话会发往这个地址，启动前请核对域名。密钥由 Codex 提供。
3. 点 **启动转发**，再点 **复制 base_url**。完整地址包含随机路径，界面只显示其中一部分。
4. 在 PowerShell 中执行下面的命令。把 `custom` 换成已配置的提供商 ID。结束时先退出 CLI，再停止转发。

```powershell
$localBase = (Get-Clipboard -Raw).Trim()
if ($localBase -cnotmatch '^http://127\.0\.0\.1:[0-9]{1,5}/[a-f0-9]{40}$') { throw '请重新复制本机地址' }
codex --no-daemon -c ('model_providers.custom.base_url="' + $localBase + '"')
```

<a id="options"></a>

## RouteCli 参数

在解压目录运行 `.\build\RouteCli.exe`。标准输出为逐行 JSON，状态信息写到标准错误流。按 **Ctrl+C** 结束。

| 参数 | 用途 |
| --- | --- |
| `--once` | 输出一次后退出，默认读取最近 12 条 |
| `--watch` | 持续输出新增或更新的调用 |
| `--seconds 60` | 持续运行 60 秒后退出 |
| `--limit 0` | 跳过第一次轮询的历史记录。可取 0 至 1500 |
| `--filter gpt` | 按模型、会话等字段搜索 |
| `--anomalies` | 只输出表现异常的记录 |
| `--memory` | 仅在内存中计算性能基线 |

持续跟踪时可按 `key` 更新已有记录。只有用量的记录在匹配到请求后会改用请求键。

### 独立转发

`--proxy` 单独监听本机端口，向标准错误流输出临时地址，向标准输出写入通信摘要。它与桌面版各自维护一份记录。以下两条命令任选其一，第二条中的示例域名需换成原提供商的网址。

```powershell
.\build\RouteCli.exe --proxy chatgpt
.\build\RouteCli.exe --proxy https://api.example.com/v1 --seconds 60
```

<a id="fields"></a>

## 调用记录

点一行锁定详情，点 **回到最新** 恢复跟随。**Ctrl+F** 可搜索模型、会话 ID 后八位、轮次或协议。**Esc** 清空搜索并回到最新记录。默认的 **任务** 包含主会话和子代理，**自动审核** 单独显示审核调用。

| 字段 | 来源 |
| --- | --- |
| 请求模型 | 请求日志中的模型名。单独的通信行取请求体的 `model` |
| 响应头 | HTTP 响应头或事件头中的 `openai-model`、`x-openai-model` |
| 响应体 | JSON 响应的 `model` 或流式事件的 `response.model` |
| 用量记录模型 | 会话中的 `token_usage_record.model`，部分审核记录取自 `raw_response_completed` |
| 接口路径 | 请求路径和传输方式。鼠标悬停可查看日志中可用的脱敏地址 |
| 首响应 | 从开始转发到首批 HTTP 响应体或第一条可归属的 WebSocket 数据消息，可能早于第一个 token |
| 收发流量 | 请求和响应的载荷字节数，不含网络协议开销 |

请求日志和用量记录按会话、轮次和时间就近配对，时间窗口为一小时。监视器按响应 ID 去重。转发记录与用量记录合并时，要求响应已完成，完整 ID 唯一且时间相符。**仅日志** 和 **通信** 可能各有一行，切到 **通信** 可单独查看转发结果。

### 性能比较

| 指标 | 计算方式 |
| --- | --- |
| 本轮首 token | Codex 在整轮结束后记录的 `time_to_first_token_ms`，同一轮计一次 |
| 首输出项延迟 | 从请求日志到第一个推理、消息或工具调用事件的时间差 |
| 平均输出速度 | 输出 token 数除以从请求到用量记录的秒数。单独的通信行使用转发耗时 |
| 推理占比 | 推理 token 数占输出 token 总数的百分比 |

历史样本按请求模型、推理强度、会话角色、提供商、接口路径和协议分组。统计时排除模型名缺失或不一致、HTTP 错误和未配对的样本。每项最多取最近 60 条可比记录，达到 12 条后开始判断异常。

- 首输出项延迟、输出速度和推理占比都按输入量匹配，后两项还要匹配输出量。比较用量时，输入量低于 4,096 按 4,096 算，输出量低于 64 按 64 算，两次用量之比最多为 2.5。比较输出量还要求双方至少输出 32 个 token。双方输入均达到 8,192 时，按缓存比例是否达到 75% 分组。
- 时延和速度的差异需要同时达到 2.5 倍和对数尺度下的 3.5 倍稳健离散度。时延绝对差还需达到 1 秒。离散度取中位绝对偏差乘以 1.4826。
- 推理占比连续 3 条相对更早样本的中位数同向偏离至少 30 个百分点，且达到 3.5 倍稳健离散度，才会触发提示。

### 协议和容量

本机使用 HTTP/1.1，支持 `POST /responses`、`POST /responses/compact`、`GET /responses` WebSocket 升级和 `GET /models`。上游通过 HTTPS 或 WSS 直连，使用系统 TLS 验证。转发器支持常用认证头及 Codex、OpenAI 请求头，拒绝重定向，最多并发 16 个本机连接。

HTTP 请求体上限为 16 MiB。单个 JSON 包体、SSE 事件或 WebSocket 文本消息的解析上限为 4 MiB。遇到压缩或超出解析上限的数据时，部分字段可能为空。

<a id="data"></a>

## 本地数据

日志来自 Codex 主目录下的 `logs_*.sqlite` 和 `sessions\…\rollout-*.jsonl`。主列表最多显示 1,500 条记录。转发器只在内存中保留最近 500 条通信摘要，停止转发后清空。临时地址可能出现在配置、Codex 日志、CLI 参数和剪贴板历史中，分享截图前请遮住完整地址。

监视器默认把以下文件保存在 `%LOCALAPPDATA%\CodexRoutes`。

| 文件 | 内容 |
| --- | --- |
| `baseline-v1.tsv` | 最近 30 天、最多 10,000 条性能样本 |
| `scores-v1.tsv` | 点击“记录成绩”时保存的时间、模型、推理强度、套题和得分 |
| `auto-chatgpt-*.txt` | 按 Codex 主目录区分的自动接入偏好。换电脑后重新确认 |

设置 `CODEX_ROUTES_DATA` 可以更改基线和成绩目录，自动接入偏好仍使用默认目录。下列命令让当前 PowerShell 会话启动的监视器只使用内存，并跳过已保存的自动接入偏好。

```powershell
$env:CODEX_ROUTES_DATA = 'off'
.\CodexRoutes.exe
```

<a id="recovery"></a>

## 配置恢复

监视器异常退出后，先关闭使用转发的 Codex 会话。重新打开监视器，若显示 **恢复配置**，点此按钮移除上次遗留的临时地址，再重新接入或启动 Codex。

自动清理要求原端口空闲、配置文件可写且临时行的标记完整。若文件已被其他程序修改，先核对 `config.toml` 中的 `[model_providers.custom]`。手动清理时只删除带有 `# CodexRoutes temporary desktop link v1` 标记的那一行临时 `base_url`，保留原有设置。
