# 20 · 主界面 Agent（本机工作台）

> 状态：**1.55.0 已持续加固**（1.52.0 首版，1.53.0 增设流程执行器与模型中心，1.54.0 增设本机名单库入口与安全/确认/无障碍/事务一致性加固，1.55.0 增设跨应用只读摘要）。应用 key 不新增——它是工具箱外壳自己的工作台，不是第 9 件常备应用。

1.54.0 起应用目录多一项「本机班级名单库」（key `rosters`）：`/打开 名单库` 只经宿主 `OpenAppByKey` 打开名单库窗口，
**不读任何学生内容**——名单不进会话、不进记忆、不发给模型。名单库本身见 `22-本机名单库.md`。
> 版本号只改 `Directory.Build.props` 一处。

## 一、定位

主界面底部系统坞在 WorkBuddy 之上新增「Agent」入口，打开一个 **1320×880** 的大窗口。它解决的是「老师的零散安排记在便签、聊天记录和脑子里」这件事：会话记录、长期记忆、任务清单三样东西放在同一处，并能在本机打开其余应用。

它**不是**辑册里的「总控 Agent」：

| | 主界面 Agent | 辑册 Agent |
| :--- | :--- | :--- |
| 位置 | 工具箱外壳，全局入口 | 辑册窗口内 |
| 对象 | 跨应用的安排、偏好与待办 | 当前批次的作业页 |
| 能力 | 会话 / 记忆 / 任务 / 打开应用 | 批改、匹配与页级工具调用 |
| 联网 | 默认无；显式开启「Agent 模型连接」后才有第五处联网 | 用户显式发起 AI 批改时才联网 |

## 二、形态与入口

- 主界面底部系统坞「WorkBuddy」按钮**上方**是 `Agent` 磁贴（`Button.wb-tile` + 本机徽标）。
- 点击经 `MainWindow.EnsureAgentWindowOpen()` 打开；单实例复用，最小化时先还原再激活。
- 窗口 `AgentWindow`（`src/TeachCraft.App/Agent/`）：可折叠三栏 + 52px 统一顶栏 + 底部状态栏。形态融合 Codex 桌面端、Claude Desktop 与 Antigravity 工作区语言，保留纸墨色板：
  - **左栏（252，可折叠 `Ctrl+\`）**：品牌与收起按钮、突出「新建会话」（`Ctrl+N`）、历史搜索框、活跃会话列表（`Border.session-card` 独立选区 `Button.session-select` + 右侧不重叠动作区「归档 / 删除」与右键菜单：切换 / 重命名 / 复制全部对话 / 归档 / 删除；选中用白卡 + 标题前陶土墨点），下方设可折叠「已归档」抽屉（一键恢复或彻底删除），底部固定模型引擎状态卡（显示当前主模型、供应商与并发上限，点击直达设置）与「流程编辑器」入口。
  - **中栏（对话与输入主舞台，限宽 700）**：
    - 52px 统一顶栏（1px 底线隔离滚动区，避免文字撞标题）：左栏展开按钮（收起时出现）、新会话上下文摘要或线程标题（支持就地改名）、右侧线程动作（首页隐藏「改名 / 复制对话 / 清空会话」）与右侧工作区开关（`Ctrl+I`）。
    - **首页**（`IsHomeEmpty`）：上下等权居中排布（`RowDefinitions="*,Auto,*"`；进入对话态后 `Row2` 收为 0）——品牌矢量标（42px）+ 衬线 30px「有什么要安排的？」+ 随连接状态变化的说明 + 可点击工作区摘要胶囊（常驻记忆 / 待办 / 流程，点击直跳对应标签）+ 统一输入卡 + 2×3 对称「试试这些」卡片网格 + 居中 `/帮助` 入口。
    - **对话态**：全宽 `ConversationScroll`（滚动条贴中栏右缘）+ 限宽 700 对话流 + 固定底部的同一张输入卡。发送模型请求时**立即追加用户气泡与流式占位气泡**，不再卡等到响应完成；支持底部「停止生成」。
    - **流式渐变与工具详情抽屉**：复用纸墨流式视觉组件（`LivePulseDot` 呼吸状态点、`ShimmerLabel` 微流光阶段条、`GradientStreamText` 60fps 五级透明度尾迹渐现、完成后无缝切为 `MarkdownView`），工具卡片可点击展开查看格式化 JSON「调用参数」与「返回回执」（支持一键复制），下方附可点击操作徽章。
    - 输入卡：圆角 16 的白卡，聚焦态用石色细边；上输入、下工具条，左边是七枚微胶囊（关闭模型时填本机 `/` 指令；启用模型时切换为协同示例提示），右侧是模型快速切换胶囊与圆形发送 / 停止钮；所有输入依然遵循「本地命令优先，其余输入（在模型开启时）才送往模型」。
  - **右栏（332，可折叠 `Ctrl+I`）**：统一工作区检查器，顶部三段式切换（`记忆` / `任务` / `流程`，各自带计数与可撤销圆点）：
    - **记忆**：统计与「新增记忆」、默认收起的新增表单、带清空钮搜索框、白卡记忆列表（常驻暖色描边 + 「常驻」标、就地编辑、#标签胶囊、悬停删除）。
    - **任务**：顶部未完成/总数统计、紧贴列表正上方的「添加新任务」输入框与「添加」按钮、任务卡片列表（勾选完成划线 / 悬停删除）。
    - **流程**：数量与「管理流程」、最近运行与「撤销上次运行」提示卡、可展开预览的流程卡片（不可逆「打开应用」陶土色标出、「运行」与「在设置中编辑」）。
  - **状态栏**：`SidebarBrush` 浅底 + 1px 上边线；状态圆点与文案（带悬停全文提示）、保存失败原因、工作区路径，以及随当前状态真实切换的 `ConnectionBadgeText`（「本机模式 · LOCAL ONLY」或「模型已连 · 模型名」）。
- **对话样式**：用户消息是右侧 `WashDeep` 气泡 + `LineBrush` 细边，时间在块右下；Agent 消息不套卡片边框，留 `18×18` 陶土字母徽标 + 「Agent」+ 时间 + 悬停「复制」按钮，正文缩进 25px 与角色名对齐。
- 滚动归属：中央对话是唯一主滚动区；会话列表、任务列表、记忆列表各自在所属栏内滚动。
- **首页判定**：`IsHomeEmpty => Turns.Count <= 1`。每个新会话都自带一条开场问候，所以「只有问候」才是真正的空会话——写成 `== 0` 会让首页永不出现。
- **输入卡必须 `HorizontalAlignment="Stretch"`**：`MaxWidth=660` 只是上限，配 `Center` 会按内容收缩成约 350px，与对话流、建议行的左缘对不上。
- **对话正文换行必须在元素上直写**：`SelectableTextBlock` 不认类样式 `turn-body` 里的 `TextWrapping=Wrap`（`TextBlock` 认），1100 最小宽下长句被横向裁切不折行；两处 `SelectableTextBlock` 都要在元素上补 `TextWrapping="Wrap"`。
- **中栏底距 14**（`Margin="28,16,28,14"`）：底距为 0 时对话态输入卡底边紧贴状态栏分隔线；「试试这些」底距相应从 88 收到 74，首页总底距不变。
- **发送钮的 `IsEnabled` 绑在 `HasInput` 上**：code-behind 的忙碌态改用 `Opacity`，**不得**再写 `SendButton.IsEnabled`——对已绑定的属性写本地值会顶掉绑定，发过一次之后按钮就永远可点。
- **首页建议行的图标与例句**来自 `AgentQuickCommand.ExampleSentence` / `IconPathData`（视图模型只存路径字符串，经 `GeometryPathConverter` 解析并缓存）。例句写成一整句人话（「记住 周三下午不排公开课」），不写命令名。
- **没有 `+` 附件钮**：Agent 不接受任何附件，六个本地命令直接铺在输入卡下沿，比藏进弹出菜单更容易发现。

## 三、功能清单

1. **会话**：多会话、搜索筛选、切换、就地或右键改名、归档 / 恢复（归档最后一个活跃会话时自动新建空白会话）、删除（归档会话可直接删；活跃会话至少保留一个）、复制会话、清空当前会话；首条用户输入自动生成会话名。
2. **记忆库**：新增（可带 `#标签`，表单默认收起，点「新增记忆」展开）、就地编辑、设为常驻 / 取消常驻、删除、按正文或标签搜索。搜索一条都没命中时显示「没有匹配的记忆 + 清空搜索」，**不得**画成「还没有记忆」——那是两种不同的状态。
3. **常驻记忆带入**：新建会话或清空当前会话时把当前常驻记忆的 ID 写进 `AgentSession.MemorySnapshotIds`，问候语写明「已带入 N 条常驻记忆」。快照不随后续删除而消失，顶栏可查看当前会话的快照摘要。
4. **任务清单**：新增、勾选完成 / 恢复、删除；顶部显示未完成数。
5. **本地命令**（`AgentCommandEngine`，纯函数）：
   `/记住 内容 #标签`、`/记忆 [关键词]`、`/忘掉 关键词`、`/任务 [标题]`、`/完成 关键词`、
   `/总结`、`/概况 [应用名]`、`/打开 应用名`、`/清空`、`/帮助`；流程六条 `/流程 列表 | 新建 | 预览 | 运行 | 撤销 | 删除`；同时接受「记住 ……」「新建任务 ……」「打开归位」「织序现在怎么样」等自然说法。
6. **打开应用**：经宿主回调接到既有单实例入口（分晓 / 归位 / 时序 / 织序 / 竞名 / 辑册 / 成卷 / 制式 / 名单库），不启动外部 exe。
7. **只读应用摘要（1.55.0）**：`/概况 [应用名]` 或自然语言「概况」「各应用状态」「织序现在怎么样」在本机给出 9 个应用的计数与布尔状态；模型侧只读工具 `read_app_summary` 受「允许模型读取各应用只读摘要」开关（默认关闭）门禁。见第十节。
8. **总结**：只统计已有数据（轮数、最近话题、常驻记忆、未完成任务），不推断、不臆造。
9. **复制对话**：把当前会话按 `[HH:mm] 角色：正文` 写入剪贴板。
10. **界面状态**：窗口打开即聚焦输入框；点快捷命令后光标落在输入框末尾；会话改名为标题行内的就地输入（Enter 保存、Esc 取消）；记忆表单在内容为空被拒时保持展开并保留已输入内容。

## 四、不变量

1. **第五处联网即「Agent 模型连接」，默认关闭**：Agent 的命令解析、记忆、任务与会话全部在本机完成；所有输入一律先经本机命令解析，只有在 Agent 设置里显式开启「启用模型连接」且接口地址（限 `https://` 或本机回环 `http://`，且客户端禁用自动重定向）、模型、密钥齐全时，本地命令之外的输入才发给配置的服务。未勾选「连同常驻记忆与未完成任务一起发送」时，不仅不注入记忆/待办提示词，而且从工具目录和运行时阻断 `list_memories`/`list_tasks` 与详情概览。界面文案不写「无需联网 / 不上传」等绝对表述（受 `LocalFirstCopyTests` 守护）。
2. **写操作需人工确认 + 不假装是语言模型**：模型连接关闭时，认不出的输入回落到 `Guidance`；开启模型后，模型调用写记忆/待办、创建流程（含同名覆盖提醒）或打开应用时只先生成「待确认建议卡片」（`AgentPendingToolAction`），必须老师点击确认才事务性落盘并可单步撤回；并发子代理执行前亦需弹窗确认并受单轮配额限制。
3. **记忆只存文字与时间**：不保存学生名单、成绩或文件内容；窗口不读取任何业务文件。
4. **存储安全与原子写**：`workspace.json`、`model-hub.json`、`model-settings.json` 与 `keys/*.secret` 统一使用 `AgentAtomicFile` 原子写（异常必清 `.tmp`、Unix 下目录 `0700`/文件 `0600`）；损坏文件先改名备份再当空/默认处理；全部读写操作经事务提交，保存失败整次回滚并在状态栏如实显示，删除供应商后自动清理孤立密钥文件。
5. **走查不碰本机数据**：`--agent-shot` 一律注入 `InMemoryAgentWorkspaceStore`。

## 五、边界（本版不做）

- 不做云同步、不做向量检索、不做多设备协同；不内置任何模型推理——唯一的模型通路是用户自配的「Agent 模型连接」（默认关闭）。
- 不做记忆自动抽取（不猜「这句话值得记住」）；记忆必须由用户显式写入。
- 不做定时提醒；任务只有完成 / 未完成两态。

## 六、验证

- 1.52.0 首版历史记录基线：当时测试 55 项（当前随功能扩充详见 `.memory/07-验证与测试资产.md`）。
- 走查：`--agent-shot <png> [--agent-demo] [--width <px>] [--height <px>]`。
  可选状态取证：`--agent-composer`（记忆表单展开）、`--agent-rename`（会话改名态）、
  `--agent-memory-search <关键词>`（搜索无命中）、`--agent-interact`（用真实控件走一遍快捷指令 / 表单 / 改名取消 / 发送，结果写进同名 `.interact.txt`）。
  1.52.0 实测状态：`agent-sessions=1; memories=3; pinned=1; tasks=2; open=2; turns=5; saved=True; error=False; window=1320,880`。
- **本轮视觉改版取证**（首页 / 对话 / 最小窗口 / 交互）：
  - 首页 1320×880 与 1100×720 两种尺寸都无遮挡；1100×720 下首版曾让输入卡压住副标题，改成一行固定说明（计数本来就在左右栏）后解决。
  - `--agent-demo` 对话态：用户块右缘与 Agent 正文左缘都落在 660 列内，与输入卡同一条竖线。
  - `--agent-interact` 六步全过：快捷指令填入 `/记住 ` 且聚焦、记忆表单展开为「收起」、添加后记忆 4 条并收起、改名草稿等于标题、Esc 取消、发送后 5 → 7 条且输入框清空。
  - 1.52.0 历史上录：全量测试 `TeachCraft.Tests` 2899 项（2896 通过，3 项 `SingleInstanceSignalTests` 超时）+ `GradeStrip.Tests` 111 + `GradeWeave.Tests` 182 全绿（最新全量数据以 `.memory/07` 为准）。
- **本轮 UI 优化取证**（品牌标替换星芒 + 问候语改版 + 显示细节，并入 1.52.0）：
  - 首页：品牌矢量标 48px + 「有什么要安排的？」、右上角三个动作按钮隐藏、侧栏 Logo 换矢量画法不再发糊。
  - 对话态：输入卡与状态栏分隔线之间留出 14px 空隙；会话行墨点对齐标题首行；记忆计数单行省略；快捷命令折行有 2px 行距；保存报错限宽 360 省略。
  - 1100×720 走查抓到既有缺陷：`turn-body` 类样式的 `TextWrapping` 对 `SelectableTextBlock` 不生效，长句横向裁切——已修（元素上直写）。
  - `AgentWindow` / `AgentSettingsWindow` 补 `Icon="teachcraft.ico"`，标题栏不再用默认图标。

## 七、模型连接与 CC Switch 风格调度中心（可选的第五处联网）

- 设置窗口 `AgentSettingsWindow`（`980×760`）采用 **CC Switch 风格左右分栏**：
  - **左栏（284px）**：全局「启用模型连接」开关（默认关闭）、7 组内置 OpenAI 兼容预设（DeepSeek / OpenAI / 通义千问 / 智谱 BigModel / Kimi / Ollama / 自定义）、可切换/复制/删除的多供应商档案卡片（每个档案独立启用状态与密钥）。
  - **右栏**：顶部实时启用摘要条 + 三张配置卡：
    1. **01 接口与凭据**：配置名称、超时秒数（5–300）、接口地址（限 `https://` 或本机 `localhost`/`127.0.0.1` 的 `http://`）、API Key 独立加密输入框 + 「测试连接并测速」（校验开启状态并直接测试当前草稿与延迟）。
    2. **02 模型列表**：批量输入（支持逗号/换行）或一键填入预设推荐模型、可选备注、排序与删除，单键标记「设为主」或「设子代理」。会话内可通过主窗口右下角模型胶囊直接切换模型或供应商。
    3. **03 子代理调度与参数**：**子代理模型**（独立指定或跟随主对话模型）、**子代理并发上限**（`1–12`，由 `AgentSubagentDispatcher.RunBatchAsync` 通过 `SemaphoreSlim` 严格限流）、历史消息预算（`2–30` 条，同时受模型上下文长度 Token 预算与安全余量裁剪）、是否连同常驻记忆与未完成任务一起发送、可选采样温度 `Temperature`（`0.00–1.50`，不勾时不写入请求 JSON），以及可选全局系统补充提示。
- **流式输出与工作区工具协作**（`OpenAiCompatibleAgentModelClient.StreamCompleteAsync` + `AgentToolExecutor`）：开启模型连接后，本地命令之外的输入走 SSE 流式响应（支持跨分片 `<think>`/`<thought>` 与 `reasoning_content`、多行 `data:`、`tool_calls` 增量防重复解析，未吐字前断连可安全降级回非流式，禁用 HTTP 重定向并限制响应体积）；模型可调用 11 项工作区工具（受 `SendContext` 权限开关、写操作确认卡片与单轮调用预算上限保护）。
- 存储分离与兼容性：
  - `model-hub.json`（`FileAgentModelHubStore`）保存多供应商与调度参数，绝不写入任何密钥；同时保持与既有 `model-settings.json`（v1 六字段）双向同步。
  - 每个供应商档案的 API Key 按 `keys/<profileId:N>.secret` 独立加密保存（Windows DPAPI / 非 Windows AES-256-GCM 配合 `0700`/`0600` 权限），删档保存后自动清理孤立密钥文件，任何情况下不回显全文，也不进 `workspace.json` 与 `DescribeState()`。
- 网络与边界：只有总开关开启且接口地址、模型与密钥齐全，本地命令之外的输入才发给当前启用档案；「测试连接并测速」只在开启总开关且显式点击时向当前草稿发出最短探测请求。设置窗与主窗均受未保存更改/忙碌关闭拦截、破坏性操作二次确认保护。走查（`--agent-settings-shot` / `--agent-settings-demo` / `--agent-flyout`）与单元测试统一注入内存存储与假客户端，不发起真实网络请求。

## 八、相关

- 入口样式沿用系统坞的 `Button.wb-tile`；会话行改为自绘 `Button.session-select`，避免 Fluent `ListBoxItem` 选中态盖掉自定义底色。
- 「Agent 模型连接」就是第五处联网：默认关闭、由用户显式开启，不复用辑册的 AI 批改通道。

## 九、流程执行器（1.53.0）

> 定位：把「记住 / 忘掉 / 新建任务 / 完成 / 打开应用」编排成命名流程，一条指令跑完。它仍然只在本机工作，不新增联网入口。

### 1. 领域模型（`src/TeachCraft.Core/Agent/AgentModels.cs`）

- `AgentWorkflowStepKind`：`Remember` / `Forget` / `TaskAdd` / `TaskDone` / `OpenApp` 五种，只有这五种，不接受任意命令。
- `AgentWorkflowStep`（Id / Kind / Argument / Tags / Enabled）与 `AgentWorkflow`（Id / Name / Description / Steps / CreatedAt / UpdatedAt）。
- `AgentWorkflowUndoUnit`：一次运行的撤销单元，只记这次运行碰过的条目（新增 / 删除的记忆、新建 / 完成的任务）。
- `AgentWorkflowRunRecord`：落库的运行记录，只留最近 `AgentWorkspace.MaxRunRecords`（20）条。
- `AgentWorkflowRunResult` / `AgentWorkflowStepOutcome`：一次运行的返回值与逐步结果。
- `AgentWorkspace` 升到 **Schema v2**：比 v1 多 `Workflows` / `Undo` / `Runs` 三样。

### 2. 命令（`AgentCommandEngine`，纯函数）

`/流程 列表`、`/流程 新建 名称：步骤 → 步骤`（步骤分隔符：`→`、`⇒`、`->`、`=>`、`；`、`;`、`|`、`｜`、换行；每一步就是单步命令的写法）、`/流程 预览 名称`、`/流程 运行 名称`、`/流程 撤销`、`/流程 删除 名称`；英文别名 `/workflow list|new|preview|run|undo|delete`。
自然语言「运行流程 X」只回一句说明（`WorkflowUsage`），**不会**变成执行。

### 3. 执行器（`AgentWorkflowPlanner`，纯函数）

1. `Plan` 把全部启用的步骤在内存里依次走一遍（后面的步骤看到前面步骤的结果，所以「新建任务 → 完成任务」能命中刚建的那一项），产出 `Staged`（提交后的工作区）、`Undo`（撤销单元）与 `OpenRequests`（打开应用）。
2. 任何一步不过（任务 / 记忆关键词匹配不到、参数为空、认不出应用、可逆步骤排在打开应用之后、流程没名字或没有启用步骤）→ `Staged` 为 null，调用方零修改退出。
3. 视图模型把 `Staged` + 撤销单元 + 运行记录 + 这一轮对话合成一份工作区，**只保存一次**；保存失败整次回滚（连这一轮对话也不留），不可逆步骤一个都不执行。
4. 提交成功之后才执行 `OpenRequests`。打开失败不回滚已保存的记忆与任务，只在状态栏如实报错。

### 4. 不变量

1. **模型写出来的内容不会被执行**：模型回复只作为文字显示；只有用户点「运行」或发送 `/流程 运行` 才执行。
2. **不可逆步骤排在最后**：保存时 `AgentWorkflow.Normalized()` 把 `OpenApp` 稳定排序到末尾；手改文件造成的乱序由 `Plan` 拒绝，不悄悄重排。预览里写明「将打开 归位 · 座位表（不可逆，无法撤销）」。
3. **撤销只动这次运行碰过的条目**：撤销单元按「运行前 → 提交后」的**净变化**计算（同一次运行里先写入又删除同一条记忆，净效果为零，撤销时既不删也不复活），按 Id 精确还原，运行之后手工改过的其他记忆与任务原样保留；被删的记忆按运行前的先后顺序（`AgentWorkflowUndoUnit.MemoryOrder`）放回原位，不是一律插到最前面。撤销本身也只保存一次，失败整次回滚。
4. **流程的保存与删除同样是一次事务**：设置页的「保存流程 / 删除」与 `/流程 新建 / 删除` 都把改动合成一份工作区只保存一次；保存失败时内存与已落盘的工作区都回到保存前，编辑器草稿保持「未保存」并如实报错，不会出现「提示已保存、实际没落盘」。
5. **零副作用的定义**：校验失败时不改记忆 / 任务 / 流程，不写撤销单元与运行记录，不打开任何应用；只有这一轮对话被记下来。
6. **离线**：流程解析、执行、撤销都不调用模型客户端；关闭模型连接时模型请求数为 0。
7. **Schema v1 → v2 无损**：v1 文件缺的 `Workflows` / `Undo` / `Runs` 补成空，会话、记忆、任务一个字段都不改；流程结构损坏（空 Id、空名字、未知步骤类型、重复 Id）时整份文件按「无法识别」处理并留备份。

### 5. 界面

- 主窗口右栏（工作区面板）新增「流程」：列表（点一行展开运行预览）、每行「运行」（未通过校验禁用、含不可逆步骤弹确认）、运行状态行、「撤销上次运行」（只在有可撤销的运行时出现）；「管理流程」打开设置页的流程页。
- 设置页新增「流程」页（分段切换）：左侧是已保存的流程与「新建流程」，右侧是编辑器（名称、说明、步骤的启用 / 参数 / 上移 / 下移 / 删除、添加步骤）与运行预览；「保存流程」把 `OpenApp` 挪到最后；「运行这个流程」只在草稿已保存且没有未保存改动时可用。编辑器打开与关闭对称动画：`PlayWorkflowEditorReveal()` = `AgentEntranceMotion.RunDirectionalReveal(WorkflowEditorGrid, 1, …)`；「取消编辑」「删除流程」及删除当前编辑项走 `PlayWorkflowEditorDismiss()` = `AgentEntranceMotion.RunDirectionalDismiss(WorkflowEditorGrid, 1, …)`；`ReduceMotion` 直接落位。
- **编辑器与空态的可见性只由 code-behind 单点控制**（`SyncWorkflowEditorVisibility()` 按 `IsWorkflowEditorOpen` 摆互斥状态，XAML **不绑** `IsVisible`，**不得**用 `ClearValue(IsVisibleProperty)` 还原绑定——Avalonia 的 `ClearValue` 会把绑定一并清掉，之后编辑器与空态都会退回默认的可见状态、标题与空态提示叠在一起）。退场期间编辑器保持可见并淡出、空态等淡出结束才出现；视图模型自己关掉编辑器（左侧列表删除流程等）时由 `OnSettingsViewModelPropertyChanged` 兜底播退场。空态是居中纸墨卡（「选一个流程开始编辑」+ 说明 + 「新建流程」按钮），编辑器套 `section-card`，标题行带「未保存」标记，步骤类型用只读胶囊。

### 6. 验证

- 新增测试：`AgentWorkflowPlannerTests`、`AgentWorkflowCommandTests`、`AgentWorkflowStoreTests`、`AgentWorkflowViewModelTests`。
- 走查：`--agent-shot <png> --agent-demo --agent-workflow`（已运行 + 可撤销）、`--agent-workflow-invalid`（校验不过、零修改）、`--agent-settings-shot <png> --agent-settings-workflows`（设置页流程编辑与预览）。

---

## 本次体验升级（CC Switch 模型hub · 流式 Markdown · 交互式工作过程 · 悬停模型规格）

### 1. CC Switch 多供应商与单模型规格（`TeachCraft.Core.Agent` / `TeachCraft.App.Agent`）

- `AgentModelHubConfig`（`model-hub.json`，按供应商 Id 分开存储加密 API Key）与 `AgentSettingsDraft` 支持多供应商预设（DeepSeek / OpenAI / 通义千问 / 智谱 / Moonshot / Ollama / 自定义）、模型列表管理（主模型 / 子代理模型 / 备注）、子代理并发上限（1–12）、上下文消息预算（2–30）、自定义温度与附加系统提示词。
- `AgentConfiguredModel` 新增每模型独立 `ReasoningEffort`（`""` 默认 / `low` 低 / `medium` 中 / `high` 高 / `xhigh` 超高 / `max` 极限；1.55.0 起取代旧 `minimal` 极简，旧 `model-hub.json` 里的 `minimal` 读入时映射为 `low`）、`ContextLengthTokens`（`null` 默认 / `64k` / `128k` / `256k` / `512k` / `1M` / `2M`）与可选 `MaxOutputTokens`；通过 `AgentModelHubStore` 序列化到 `model-hub.json`（旧版不含新字段的文件向后兼容），请求时仅当非空才在 `/chat/completions` JSON 顶层附带 `"reasoning_effort"` / `"max_tokens"`。
- 会话内 `ModelSwitcherButton` 弹出卡片采用无框透明宿主 + 双卡片结构（左卡切换模型与供应商，鼠标悬停模型行或键盘聚焦时右侧显示规格卡，可即时点击调整该模型的思考程度与上下文长度并写回本机）。浮窗根网格三列宽度固定（`306,8,248`）：右侧规格卡**常驻占位**，显隐只切 `Opacity` / `IsHitTestVisible`（`ShowHoverSpecCard` / `HideHoverSpecCard` / `ResetHoverSpecCard`），**不得**用 `IsVisible` 或逐帧改根网格 `Height` 做伸缩——否则悬停在模型行之间移动时整个浮窗会上下「一抽一抽」；规格卡内容经 `SyncHoverSpecContent()` 跟随最近悬停的模型，`HoveredQuickModel` 置空时保留上次内容不塌缩；浮窗打开时先用主模型（或首个模型）填好规格卡，初始尺寸即稳定。`AgentMotionTests.ModelFlyout_HoverSpecCard_NeverResizesFlyout_OnlyTogglesOpacityAndHitTest` 守门。

### 2. 实时 Markdown 流式输出与交互式工作过程回看

- `Homework.App.Agent.MarkdownView` 新增 `IsStreaming` 属性：流式输出期间直接使用与完成态相同的 Markdown 解析与排版（标题、列表、粗体、行内代码等实时生效），只在末尾显示 5 档渐变尾迹与呼吸态赤陶竖线游标 ` ▍`，避免回答结束后文本重排跳动。
- `AgentViewModel.SendToModelAsync` 为每轮模型响应保留可交互步骤记录：有 `reasoning_content` 时记为 `Kind="reasoning"` 深度思考卡；直接回答且此前尚无思考/工具步骤时记为 `Kind="model"` 模型生成卡（附请求规格与响应摘要 JSON）；工具执行记为 `Kind="tool"`。
- 回复结束后工作过程抽屉保持交互可用，支持整栏展开/收起、「全部展开 / 全部收起」一键切换，以及点击任意单个步骤独立展开或收起。
- 输入区底部的 `ComposerModeHintText` 移至输入卡外下方居中，保持输入卡底部快捷命令胶囊与模型状态胶囊对称整洁。
- 回归测试补充于 `AgentModelClientTests`、`AgentModelHubTests` 与 `AgentStreamingToolsArchiveTests`。

---

## 十、只读应用摘要（1.55.0）

> 让 Agent 能在本机回答「织序这版还有几个冲突」「辑册这个班还缺几页」，但只给**计数与布尔状态**，绝不含任何学生 / 教师姓名、学号、成绩、文件路径。

### 1. 契约（`src/TeachCraft.Core/Agent/AgentAppSummary.cs`）

- `AgentAppSummary(AppKey, AppName, IsOpen, Counts, Note)`；`Counts` 只允许 `int` / `long` / `bool` 与白名单字符串键（`view` / `selectedClass` / `templateId`，来自固定枚举或目录）。
- `AgentAppSummaryCatalog`：`Keys`（与 `AgentAppCatalog` 同 9 个 key）、`AppNameOf`、`FormatForCommand`（本地命令用中文多行）、`FormatForModel` / `FormatForModelSafe`（模型回执 JSON，超 `AgentContextBudget.DefaultMaxToolOutputCharsForModel` 截断后仍是合法 JSON）、`IsPiiFree`（白名单校验，源码闸门与运行时防御共用）、`FilterPiiFree`、`NotOpen`。
- 各应用 `Counts` 键：`seatgrid`（studentCount/assignedCount/seatCount/groups/rows/columns/isExam/view/projecting）、`classblock`（hasMaster/classCount/selectedClass）、`gradeweave`（hasProject/classCount/conflictTotal/teacherClash/classClash/teacherUnavailable/layeredClash/missingTeacher/periodMismatch/unplaced）、`homework`（hasBatch/studentCount/pendingPages/unmatchedStudents/incompleteStudents/missingPages）、`formledger`（hasRoster/studentCount/hasSheet/rowCount/columnCount/pageCount/templateId）、`meetroster`（classCount/athleteCount/entryCount/scheduleDayCount/scheduleSlotCount；`scheduleDayCount` 排除合成的「全部」项）、`papercraft`（questionCount/previewPageCount）、`gradestrip`（studentCount/subjectCount/examSessionCount）、`rosters`（rosterCount，不列名单名称）。

### 2. 采集与接线

- `AgentAppSummaryReader`（`src/TeachCraft.App/Agent/AgentAppSummaryReader.cs`）只问宿主回调 `Func<string, AgentAppSummary?>`，未注入回调时 9 个应用全部 `IsOpen=false`；回调抛异常也只回落未打开，不把异常文本塞进摘要。
- 宿主回调 `MainWindow.ReadAppSummaryForAgent(key)` 只读已打开窗口的 `Active*Window`（新增 6 个 internal getter：MeetRoster / Homework / PaperCraft / FormLedger / GradeStrip / RosterLibrary），**不调用任何 `Ensure*WindowOpen`、不读归档 / 快照文件**。归位 / 时序 / 织序复用 `ReadRemoteSummary()`；其余 6 个窗口各加 `ReadAgentCounts()`。
- `AgentViewModel` 构造函数末尾新增可选参数 `readAppSummary`（带默认值，不破坏位置参数调用）；`ReadAppSummaries(appKey)` 走注入回调。

### 3. 命令与工具门禁

- `/概况 [应用名]`（`AgentCommandKind.AppSummary`）与自然语言「概况」「应用概况」「各应用状态」「织序现在怎么样」永远本机执行，模型开着也零请求。
- `read_app_summary` 只读工具：仅当 `AgentModelHubConfig.ShareAppSummaries == true` 时进入工具目录（`BuildToolDefinitions(sendContext, shareAppSummaries)`），运行时 `AgentToolExecutor.ExecuteReadAppSummary` 再读 `_vm.ModelHub.ShareAppSummaries` 二次门禁；成功回执是计数 JSON、**不**产生 `AgentPendingToolAction`、**不**入撤销栈。
- `ShareAppSummaries`（默认 `false`）只存在 hub 配置里，不进 legacy `AgentModelSettings`；`model-hub.json` 的 `HubFile.ShareAppSummaries` 可空，旧文件缺字段按 `false` 读入，**不升 `CurrentSchemaVersion`**。

### 4. 设置页与不变量

- `AgentSettingsWindow` 的「连同常驻记忆与未完成任务一起发送」下方新增「允许模型读取各应用只读摘要」复选框（`ShareAppSummariesCheck`），helper 写明「只包含数量与状态…不包含学生姓名、学号、成绩或文件路径」；`DescribeState()` 含 `share-app-summaries=`。
- 不变量：默认关闭 + 双保险；`/概况` 永不联网；不新增联网入口、不做写操作工具；未打开的应用不开窗、不读盘；`src/TeachCraft.App/Agent/` 的 `.cs` 文件不得出现 `HttpClient` / `WebRequest` / `Socket` / `http(s)://`（`LocalFirstCopyTests.AgentCsFiles_ContainNoNetworkPrimitives_AndNoAbsoluteNetworkClaims`）。

### 5. 验证

- 测试：`AgentAppSummaryTests`（白名单 / PII 防护 / 格式化 / 截断 / Reader / 源码闸门）、`AgentCommandEngineTests`（/概况 与自然语言）、`AgentModelHubTests`（ShareAppSummaries 往返 / 旧 JSON / 草稿）、`AgentStreamingToolsArchiveTests`（默认关闭不下发且运行时拒绝、开启后回执为计数 JSON 无确认卡无撤销、本地命令零请求）、`AgentViewModelTests`（/概况 走 Apply）、`LocalFirstCopyTests`（Agent `.cs` 无网络原语、设置页 helper 文案）。
- 走查：`--agent-settings-shot <png> --agent-settings-demo` 的 `.state.txt` 含 `share-app-summaries=False`；加 `--agent-settings-share-summaries` 演示开启态。

---

## 十一、获取模型列表（1.55.0 同轮）

> 设置页「02 模型列表」新增「获取模型列表」按钮：按当前草稿选中供应商的接口地址与密钥向 `GET /models` 请求一次可用模型，弹出「选择模型」窗口勾选后写回草稿（交互参考 CC Switch）。

### 1. Core 契约

- `AgentModelListRequest(BaseUrl, ApiKey, Timeout)`、`AgentModelListResult(Success, ModelIds, Error)`（`src/TeachCraft.Core/Agent/AgentModelSettings.cs`）。
- `IAgentModelClient.ListModelsAsync(request, ct)`：默认实现返回 `当前模型客户端不支持获取模型列表。`，只实现 `CompleteAsync` 的替身客户端无需改动。
- `OpenAiCompatibleAgentModelClient.ListModelsAsync`：`GET {BaseUrl}/models`（若地址指向 `/chat/completions` 先剥掉再拼 `/models`），带 `Bearer` 密钥、`Accept: application/json`，不发送任何对话内容；同样经 `AgentEndpointPolicy` 校验（只允许 `https://` 或本机回环 `http://`）、走 `SharedHandlers.NoRedirect` 禁重定向、按超时秒数计时、响应体 4 MB 上限、错误映射复用 `MapHttpError`（固定中文，不拼异常原文或密钥）。
- 解析：标准 `{"data":[{"id":"..."}]}`；也兼容顶层数组、`{"models":[...]}`、条目为字符串或 `name` / `model` 字段；保持顺序去重，最多 2000 个。

### 2. App 层

- `AgentViewModel.FetchDraftModelListAsync(draft, ct)`（`AgentViewModel.ModelHub.cs`）：取草稿选中供应商的接口地址 / 密钥（草稿里填了新密钥优先，其次已保存密钥）与超时（5–30 秒夹取）；不要求「启用模型连接」打开，但地址或密钥缺失 / 地址非法时不发请求并返回固定中文原因。
- `AgentSettingsDraft.ApplyModelSelection(availableIds, selectedIds)`：接口返回列表里被取消勾选的现有模型移除；勾选但尚未在列表的按接口顺序追加；**不在接口返回列表里的现有模型原样保留**（不因接口没列出就删掉）；已有行保留备注、思考程度与上下文长度。
- `AgentModelPickerViewModel`（`AgentModelPickerViewModel.cs`）：可用模型、勾选、搜索过滤（ID 包含）、只看已选、全选 / 全不选当前可见、`已选 N / 共 M` 计数、`ReplaceAvailable`（刷新后仍存在的保留勾选，新出现的不勾选）。
- `AgentModelPickerWindow.axaml(.cs)`：纸墨弹窗 560×620，「选择模型」标题 + 说明「勾选的模型会加入列表，取消勾选会从列表中移除。」、搜索框 + 全选 / 全不选、计数 + 只看已选、可滚动复选列表（等宽字体）、底部「重新获取 / 取消 / 应用」；点「应用」返回选中 ID，取消 / 关闭返回 null；「重新获取」经同一接口地址与密钥再请求一次并 `ReplaceAvailable`。
- 设置页：`AgentSettingsWindow.axaml`「02 模型列表」标题行在「填入预设推荐」右侧新增「获取模型列表」按钮（`FetchModelsButton`）；`OnFetchModelList` 先请求再 `ShowDialog`，应用后 `ShowFeedback("已应用模型列表：新增 N 个、移除 M 个，共 K 个模型。")`；失败 / 空列表 / 取消都在底部反馈区如实说明。
- 联网边界：`GET /models` 只在老师显式点击「获取模型列表」或弹窗「重新获取」时发出，属于第五处「Agent 模型连接」的同一用户显式触发；不新增联网入口，不发送任何对话 / 记忆 / 名单内容。

### 3. 走查与验证

- 走查：`--agent-model-picker-shot <png>`（合成 13 个模型、已选 6 个，不联网）；`--agent-model-picker-search`（搜索 `glm`）、`--agent-model-picker-only-selected`（只看已选）。
- 测试：`AgentModelClientTests.ListModelsAsync_*`（请求形状 / 地址拼接 / 兼容形状 / 错误映射 / 非法配置不发请求）、`AgentModelHubTests.ModelPicker_*`（草稿套用勾选、未列出的保留、行规格保留）、`ModelPickerViewModel_*`（搜索 / 只看已选 / 全选 / 刷新）、`FetchDraftModelListAsync_*`（草稿目标、草稿密钥优先、非法地址 / 缺密钥不发请求）。
