# CodexRoutes · Codex 路由监视器

CodexRoutes 是一个独立开发的 Windows 本地监视器。它读取 Codex 的请求日志和会话用量，逐次显示请求模型、服务端公开的模型名、接口路径、延迟和 token 用量。提供中文桌面界面和 JSON 命令行输出，与 OpenAI 无隶属关系。

**[下载 Windows 版本](https://github.com/SkyEyeController/CodexRoutes/releases/latest)** · [从源码构建](#build) · [反馈问题](https://github.com/SkyEyeController/CodexRoutes/issues) · [MIT 许可证](LICENSE)

![CodexRoutes 主窗口，使用合成数据演示请求、服务端报告及用量记录的区别](docs/dashboard.png)

## 快速开始

1. 使用 Windows 10 或 11，确保已安装 .NET Framework 4.8，且当前用户运行的 Codex 会生成本地日志。
2. 从 Releases 下载 Windows 压缩包并解压。GitHub 自动生成的 Source code 压缩包只含源码，需自行编译。
3. 双击 **CodexRoutes.exe**，照常运行 Codex 任务。监视器每秒刷新一次，显示近 24 小时内可读取的记录。关闭窗口即停止。

无需配置 API 密钥、网络代理或证书。程序使用系统的 `winsqlite3.dll`，依赖 Codex 日志的字段结构。部分版本可能只显示用量信息。

想排查模型变化时，先看 **模型不同**，再看 **表现异常**。点击某一行后选 **对比历史表现**，可查看本次调用与历史样本的差异。模型名未公开时，速度和测验得分都无法证明底层模型的身份。

## 先看哪一栏

| 字段 | 依据 | 能说明什么 |
| --- | --- | --- |
| 请求模型 | 客户端调用 `stream_responses_websocket` 或 `stream_responses_api` 时的模型字段 | 本次向接口请求的名称，可能是别名 |
| 服务端报告 | Codex 的 `server reported model` 日志，或相邻 HTTP 响应中的 `openai-model`、`x-openai-model` | 接口明确报告的模型名。没有证据时显示“未报告” |
| 用量记录模型 | 会话的 `token_usage_record.model`，部分审核记录来自 `raw_response_completed` | 客户端为该次采样记录的模型，可与请求记录对照 |
| 接口路径 | 请求记录里的 `endpoint` 与传输方式 | 如 `/responses` 和 WebSocket。若有可匹配的 HTTP 地址，鼠标悬停在接口路径上可看脱敏地址 |

**“已匹配”仅表示请求和用量记录已配对。** 两者可能都使用客户端模型名。即使有服务端报告，也只能看到服务商选择披露的名称，无法验证内部权重、物理部署或多级转发。显示“未报告”时，无法判断是否发生了改路由。

Codex 的[用量记录定义](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/protocol.rs#L2501-L2515)描述了模型字段的含义。[会话保存策略](https://github.com/openai/codex/blob/main/codex-rs/rollout/src/policy.rs#L177-L244)将 ModelReroute 归入临时事件。服务端模型识别参考[模型日志](https://github.com/openai/codex/blob/main/codex-rs/core/src/session/mod.rs#L5301-L5314)和[响应头处理](https://github.com/openai/codex/blob/main/codex-rs/codex-api/src/sse/responses.rs#L310-L330)。

## 操作

- 默认“任务”包含主会话和子代理。切到“自动审核”可单独查看审核模型。连接预热、握手和模型列表查询已过滤。
- “模型不同”只比较明确报告的服务端模型与请求模型。名称不同也可能源于别名或版本号。用量模型单独变化时显示“用量有异”。
- 点击一行锁定详情，点“回到最新”恢复跟随。用 **Ctrl+F** 搜索模型、会话 ID 后八位、轮次或协议。**Esc** 清空搜索并跟随最新调用。
- “窗口置顶”方便和 Codex 并排查看。暂停时停止轮询，继续后读取这段时间仍保留的记录。

## 如何看表现异常

橙点表示某项指标触发了统计规则。切换到“表现异常”可以查看所有角色的相关记录，包括子代理和自动审核。选中记录后，鼠标悬停可查看指标说明。历史曲线按样本顺序排列，最右端是本次值，虚线是参考中位数。对比窗口显示打开时的快照。

| 指标 | 含义 | 使用时要注意 |
|---|---|---|
| 本轮首 token | Codex 在任务完成时记录的 `time_to_first_token_ms` | 同一轮可有多次请求，整轮只计一次。轮次还没结束或缺少记录时显示空值 |
| 首输出项延迟 | 从请求日志到首个输出项日志的时间差 | 首项可能是推理、工具调用或消息。用户可见文字可能更晚出现 |
| 平均输出速度 | 本次输出 token 总量除以请求日志到用量记录的秒数 | 包含等待与推理。HTTP 请求日志可能在收到响应头后才写入，因此按协议分别比较 |
| 推理占比 | `reasoning_output_tokens / output_tokens` | 缺字段时显示空值。一次为零很常见，只有持续偏离才会提示 |

### 默认比较规则

- 只与更早完成的样本比较，按请求模型、推理强度、会话角色、提供商、接口路径和协议分组。请求与用量模型缺失或不一致、已知服务端模型名不同、HTTP 错误和无法配对的记录不加入性能基线。
- 首输出项按相近输入量比较。输入量小于 4,096 时按 4,096 计算，相差超过 2.5 倍则跳过。双方输入均达到 8,192 时，按缓存比例是否达到 75% 分开。速度和推理占比还要求双方至少输出 32 个 token，输出量以 64 为比较下限，差距也限于 2.5 倍。整轮首 token 按轮次单独统计。
- 每项用最近最多 60 条可比历史记录，少于 12 条时仅展示原始值。时延和速度需同时达到 2.5 倍变化和对数尺度上 3.5 倍稳健离散度，时延还须相差至少 1 秒。离散度取中位绝对偏差乘以 1.4826。
- 推理占比比较最近 3 条和它们之前的至少 12 条历史记录。连续 3 条同方向变化至少 30 个百分点且达到 3.5 倍稳健离散度才会提示。

这些是排查用的经验阈值。任务难度、工具行为、网络拥堵和缓存变化都可能造成提示。没有提示也不能排除未公开的路由变化。

## 能力测验

1. 点击右上角 **能力测验**。选择编程逻辑 A1 或长上下文 B1。每套 6 题，B1 使用 960 条固定合成记录。
2. 复制整套题目，粘贴到新的 Codex 会话中发送。不同轮次保持推理强度、工具权限和其他条件一致。测验窗口不会代发请求，手动发题会消耗正常的 Codex 用量。
3. 将六行答案粘贴回测验窗口，点击 **本地评分**。核对模型和强度，再按需点 **记录成绩**。模型名默认取自选中的调用，可按实际测验设置修改。
4. 比较同一套题多次结果。不要将不同套题的得分直接比较，也不要用一次答错判定降级。确认模型遵守题目中不调用工具的要求，工具辅助会影响可比性。

## 本地保存

默认在 `%LOCALAPPDATA%\CodexRoutes` 保存以下文件。不会写入 Codex 的配置或会话目录。

- `baseline-v1.tsv` 用于重启后继续比较，保留最近 30 天内最多 10,000 个请求和轮次样本。包含请求日志序号、时间、分组字段及数值指标，不写入会话 ID、响应 ID、请求主机、提示词或回答。程序打开时会从现存日志回填可用样本。
- `scores-v1.tsv` 只在点击“记录成绩”时追加时间、模型、强度、套题和得分。成绩保留到手动清除，不保存粘贴的回答。

关闭程序后可删除这两个文件重置记录。若不想读写历史文件，在 PowerShell 用以下方式启动，当前进程只使用内存中的样本。也可以把 `CODEX_ROUTES_DATA` 设为自选本地目录。

```powershell
$env:CODEX_ROUTES_DATA = 'off'
.\CodexRoutes.exe
```

## 数据与限制

- 仅读取 `%CODEX_HOME%` 或默认的 `%USERPROFILE%\.codex` 下的 `logs_*.sqlite` 和 `sessions\…\rollout-*.jsonl`。不读取 `auth.json`，不改变 Codex 设置，不抓包、不联网、不保存对话副本。源日志本身可能含敏感信息，请勿分享原始日志。
- 日志入库可能延迟。时间是本地记录时间，不是精确发包时间。请求库和用量记录缺少共同的请求 ID，因此按会话、轮次、时间顺序在一小时内就近配对，按响应 ID 去重。HTTP 地址和响应头采用同一会话、同一轮次中相距不到 100 毫秒的相邻记录。并发、重试、压缩和日志缺失可能影响匹配。
- 启动时最多回看请求库最近 250,000 个日志 ID、近一天活跃会话文件末尾各 4 MiB，跳过超过 128 KiB 的单行。随后增量读取。界面最多保留 1,500 行，未配对记录会单独显示。此工具不宜作为精确计费依据。
- “仅请求”可能表示响应还未结束、调用中断或用量记录缺失。“仅用量”可能是请求日志未写入或已轮换。若提示“请求库离线”，请在普通 Windows 桌面双击运行，检查 Codex 是否在同一用户目录写入日志。程序会重试，并在能读取时继续显示用量记录。新版 Codex 若修改日志格式，可能需要更新解析代码。

## 命令行

在解压目录或编译后的仓库根目录用 PowerShell 运行。命令行默认输出最近 12 条 JSON，监测状态写入标准错误流。持续监测时，同一请求的后续更新可按 `key` 合并。仅用量行在匹配到请求后可能换用请求键，不能按输出行数统计调用。按 **Ctrl+C** 结束。

```powershell
.\build\RouteCli.exe --once --limit 12
.\build\RouteCli.exe --once --anomalies --memory
.\build\RouteCli.exe --seconds 60 --limit 0
.\build\RouteCli.exe --watch --limit 0
.\build\RouteCli.exe --watch --filter gpt
```

用管道采集时建议指定 `--seconds` 自动结束。只在管道末端限制输出行数，可能让持续监听进程留在后台。

<a id="build"></a>

## 从源码构建

源码位于 `src`。在 Windows 10 或 11 上使用 .NET Framework 4.8 自带的 C# 编译器和 WPF 程序集，无需第三方包。先关闭正在运行的监视器，再在 PowerShell 执行以下命令。

```powershell
git clone https://github.com/SkyEyeController/CodexRoutes.git
Set-Location CodexRoutes
.\build.ps1 -Test
```

生成的桌面程序位于仓库根目录，命令行程序为 `build\RouteCli.exe`。测试使用合成数据，覆盖日志解析、跨批次配对、历史基线、测验评分和多档缩放布局。测试界面截图写入 `build`。

主程序图标已嵌入 EXE。迁移时只需复制 `CodexRoutes.exe`。若修改了矢量图标 `assets\RouteIcon.xaml`，运行 `.\build.ps1 -RebuildIcon` 生成多尺寸 ICO 并重新编译。运行 `.\tests\CheckIcon.ps1 -Preview` 可从 EXE 提取各尺寸图标到 `build` 目录检查。

## 反馈与贡献

欢迎提交 Issue 和 Pull Request。请说明 Windows 版本、Codex 版本、复现步骤和预期结果。**请勿上传原始日志、认证文件或会话目录。** CLI 输出和界面提示可能包含主机名、提供商、时间及部分会话标识，分享前请脱敏。新增解析规则时，请附上合成数据测试。

项目采用 [MIT License](LICENSE)。
