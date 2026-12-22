---
name: teachcraft-assistant
description: 操作本机「知微 · TeachCraft」教师工具箱与「辑册 · WorkFolio」作业系统的技能包：通过本机 Live IPC 直接拉起并操控运行中的软件界面完成可视化 AI 匹配/批改（优先触发软件内置引擎，需子代理看图时采用内存内联取图 + 画布逐页跟随 + 实时入软件撤销栈，严禁复制图像到临时目录）、投递扫描收件箱、生成 A4 填涂卡、导出归档及调用 14 件本地文档工具。
---

# 知微 · TeachCraft 教学助手（WorkBuddy Skill）

本技能通过本机 **MCP 连接器 `teachcraft`**（`TeachCraft.exe --mcp`）直接协同并可视化驱动正在运行的「知微 · TeachCraft / 辑册 · WorkFolio」桌面窗口。

## 核心准则：直接通过软件以可视化方式工作（严禁临时目录导图 / 绕过 MCP 改 JSON）

1. **禁止使用 Python / 脚本直接改写 `TeachCraft\Homework\batches\*.json`**：那样会绕过领域校验、丢失 AI 匹配建议（`MatchSuggestion`）与撤销栈，还会与已打开的辑册窗口不同步。
2. **禁止再把图片复制到临时目录离线看图**：做姓名匹配或 AI 批改时，**不得**通过脚本或旧兼容工具 `homework_prepare_page_crops` 往 `%TEMP%` 等临时目录复制一批 PNG 再统一回填 JSON；**必须**走软件实时可视化通道：
   - **调度入口**：`homework_visual_ai_match` / `homework_visual_ai_grade`（自动拉起或前置知微「辑册」窗口并进入对应批次；若软件已配置好内置 AI 接口，将直接在软件内触发可视化内置引擎一步到位完成）。
   - **子代理实时看页（无临时文件）**：`homework_inspect_live_page`（同步令在屏辑册窗口切换到目标页并点亮子代理工位槽位，同时在**内存**中直接向子代理返回 PNG 图像块，磁盘零落盘）。
   - **实时流式入画布撤销栈**：`homework_apply_ai_matches` / `homework_apply_ai_gradings`（通过本机 Live IPC 直接写进正在打开的 `BatchWorkspaceViewModel` 撤销栈：绿标/橙色「AI 建议 · 待确认」、原因卡片、「AI 读取原区」与题框标注当场逐页亮起；中途流式提交传 `keepRunning: true`，最后一批传 `keepRunning: false`）。
   - **进度灯牌同步**：`homework_report_external_progress`（同步更新底部活动台与 4 步管线、并发子代理工位、缩略图雷达）。
3. 所有更改实时写入运行中的辑册窗口，**无需也不能让老师关闭重开批次或避开保存**。

## 并行子代理协作策略（姓名匹配 / AI 批改必读）

只要当前任务涉及**姓名匹配**（含未匹配页、重名消歧、待确认 AI 匹配建议核对）或**AI 批改**（含多页/多题批量批改、待人工复核题目复检），必须严格遵循以下三条规则：

1. **使用最多子代理跑并行**：
   - 调用 `homework_visual_ai_match` / `homework_visual_ai_grade` 切入软件实时可视化模式后，若返回 `mode: "workbuddy_live_visual"`（软件未配 API），直接将待处理 `pageId` 拆给**当前支持的最大并行数子代理（智能体团队）**，每子代理领 1–3 页通过 `homework_inspect_live_page` 在软件画布同步高亮与内存看图，并逐页/流式调用 `homework_apply_ai_matches` / `homework_apply_ai_gradings` 实时写入软件（绝不先复制到临时文件夹）。
2. **启动最高并行前必须询问用户是否继续**：
   - 在正式派发最高并行子代理批次之前，**必须先向用户确认是否继续**（清晰说明：拟处理的任务类型、计划拆分的子代理并行数量、分片范围以及预计消耗更多模型额度/积分），经用户明确同意后再启动并发子代理。
3. **子代理未开启时的设置引导**：
   - 若检测到当前 WorkBuddy 未开启子代理/多智能体协作能力（无法创建多个子代理，或智能体团队被禁用），必须主动提醒用户按以下路径开启后重试：
     - 打开 **WorkBuddy 设置** → 左侧功能栏点击 **智能体** → 将 **智能体团队管理** 下拉框由 **禁用** 改为 **开启**（页面说明：*开启后，复杂任务会自动拆给多个智能体协作完成*）。
   - 同时询问用户：是等待用户开启「智能体团队管理」后以最高并行重试，还是暂先按当前模式降级处理。

## 隐私与安全边界

1. 作业原图、PDF 与学生名单均留在老师本机处理；仅在需要向老师本人汇报缺交/学情时调用明细工具。
2. 若老师要求把统计结果发给公开群聊或需要脱敏输出，调用 `homework_get_batch_report` 时传入 `includeStudentNames: false`。
3. 所有导出或文件处理工具都不会删除或覆盖原始文件；在覆盖任何已有导出文件之前先向老师确认。

## 常见工作流（SOP）

### 1. 软件内可视化协同姓名匹配（优先内置触发 + 子代理实时看页流式写回）

1. 第一时间调用 `homework_visual_ai_match`（可传 `batchId` 或 `batchName`、`autoPairContinuation`、`bringToFront: true`）：
   - 知微桌面端会自动拉起或置前，打开「辑册」并切入该批次；
   - 若返回 `executedInApp: true`（`mode: "software_builtin"`）：说明软件内已直接在画布上完成原生可视化 AI 匹配，无需子代理再看图，直接向老师汇报汇总结果即可！
2. 若返回 `mode: "workbuddy_live_visual"`（软件尚未配置接口或未框选姓名区）：
   - 适用上述「并行子代理协作策略」：确认子代理已开启并征得用户同意后，将 `details.pages` 拆给并行的 SubAgent（每次 1–3 页）。
   - 每个 SubAgent **直接调用 `homework_inspect_live_page`**（传 `pageId` / `pageIds`、`mode: "matchRegion"`、`workerId`、`statusText`、`parallelAgents`、`completedCount`、`totalCount`、`bringToFront: false`）：软件画布会自动跳页并点亮对应子代理工位，同时 MCP 直接返回内存 PNG（**零临时目录文件复制**）。
   - SubAgent 每判完 1–3 页，**立即调用 `homework_apply_ai_matches`**（流式过程传 `keepRunning: true`，末批完成后传 `keepRunning: false`，若本轮顺手补齐了未框选姓名区域可同时回传 `matchRegion`），写入真实且有依据的 `reason`：
     - **高度确定且唯一**：`status: "Matched"`，传入 `studentId` 和 `reason`。
     - **字迹较糊、重名或有疑点**：`status: "Suggested"`、`needsConfirmation: true`，传入 `studentId` 和具体建议原因 `reason`（辑册画布与右栏当场展示橙色「AI 建议 · 待确认」与「AI 读取原区」对照，且整步进入软件撤销栈 `Ctrl+Z`）。
     - **空白 / 无法辨认 / 超出应交页数**：`status: "Unmatched"`，写入明确 `reason`。
     - 若试卷每名学生应交 >= 2 页且背面没写名字、紧跟正面后，可传 `autoPairContinuation: true`。
3. 全部完成后提示老师直接在软件内点击 **「查看下一待确认」** 复核带有橙色标记的页面，或随时用顶栏撤销回退。

### 2. 软件内可视化协同 AI 批改（含题框标注与逐题复核可视化）

0. **批改前先询问用户的留痕与批改设置（若用户尚未明确指定）**：
   - 在启动批改或调用 `homework_apply_ai_gradings` 之前，先简要询问用户以下偏好（用户回答「按默认 / 用常用设置」则直接沿用 `homework_visual_ai_grade` 返回的 `currentGradingPreferences`）：
     - **批改配置**：
       - 解答题批改：`按步骤批`（`ByStep`） / `按答案批`（`ByAnswer`）
       - 客观题错题标记：`仅批对错`（`VerdictOnly`） / `标正确答案`（`ShowCorrectAnswer`）
       - 解答题错题标记：`仅批对错`（`VerdictOnly`） / `标错因分析`（`ShowErrorReason`） / `标步骤得分明细`（`ShowStepScoreBreakdown`） / `标正确答案`（`ShowCorrectAnswer`）
       - 留痕给分：`不标分数`（`None`） / `强调得分如 +5`（`EarnedPoints`） / `强调扣分如 -5`（`DeductedPoints`）
     - **留痕样式**：
       - 结果展示制式：`分数制`（`Score`） / `得分率`（`Rate`） / `等级制`（`Grade`） / `不展示`（`None`）
       - 对错笔迹与配色：默认（绿/橙/红）、传统全红笔（`ClassicRed`）、暖橙（`WarmCoral`）或批阅蓝（`TeacherBlue`），以及正确/半对/错误笔迹风格（`correctStroke` / `partialStroke` / `incorrectStroke`）
       - 批改日期开关：是否在留痕汇总下方标注批改日期（`showGradedDate`）
   - 将用户确认的选择一并传入 `homework_visual_ai_grade`（如需存为本机常用默认设置则传 `savePreferencesAsDefault: true`）与 `homework_apply_ai_gradings`。
1. 第一时间调用 `homework_visual_ai_grade`（拉起或切入软件内「辑册」目标批次）：
   - 若返回 `executedInApp: true`（`mode: "software_builtin"`），软件已在当前画布完成原生逐题批改并高亮错题框，直接汇报结果。
2. 若返回 `mode: "workbuddy_live_visual"`，按并行子代理规则向用户确认后并发拆分页面：
   - SubAgent 调用 `homework_inspect_live_page`（`mode: "templateQuestions"` 或尚未布置作业时 `"fullPage"`）在内存看图并同步切换软件当前页（禁止复制到临时文件夹）；若作业为答题卡模式（`workMode: "AnswerCard"`），务必结合返回的 `referencePaperImages`（原卷参考图：核对几何图/电路图/函数图像/表格/选项条件，绝不当作学生作答）、`paperContext`、`questionLabel`、`standardAnswer`、`rubric` 理解原卷题意后再对照学生答题卡截图判定；遇到作图题/实物连线题/电路图补全题时，**只要连接拓扑、量程、极性、滑片方向、不交叉等全部符合题目要求，等效连接同样判 `Correct`**，但对连接端点/量程/交叉有任何不确定必须置 `needsManualReview: true` 并说明原因。
   - 每完成几页立即流式调用 `homework_apply_ai_gradings`（传 `templateId`、`keepRunning` 及用户确认的留痕/批改参数），把每页每题 `verdict`（`Correct`/`Partial`/`Incorrect`/`Blank`/`Unreadable`）、`readAnswer`、`expectedAnswer`、`errorReason`、`stepBreakdown`（选择步骤得分明细时必填）、`maxScore`、`isObjective`、`confidence`、`needsManualReview`、**学生手写答案位置**（`cropAnswerRect` 或整页 `answerRect`），以及当大题包含多个小问/填空时的 **`subMarks`**（`[{label, verdict, cropAnswerRect/answerRect}, ...]`）实时写入软件画布与撤销栈，让大题里每一小题都单独把勾叉打在对应答案上。

### 3. 每日作业收齐与缺交巡检

1. 先调用 `homework_list_batches`（`limit: 10`）列出最新批次，按老师提到的批次名称或最新更新时间确定 `batchId`。
2. 调用 `homework_get_batch_report`：
   - 先汇总 `batch.pageCount`、`matchedPageCount`、`unmatchedPageCount` 与 `unconfirmedAiMatchPages`。
   - 从 `submissionSummary.missingStudents` 与 `submissionSummary.incompleteStudents` 列出**未交学生**和**少页学生（如应交 2 页只交 1 页）**。
   - 若老师问及错题情况，依据 `gradingSummary` 与 `questionBreakdown` 整理全班正确率最低的前几题与 `manualReviewCount > 0` 的待复核题目。

### 4. 把群里 / 邮件收到的作业投递进辑册

1. 当老师说“把桌面/下载目录的这几份作业导入辑册”时：
   - 仅筛选 `png` / `jpg` / `jpeg` / `bmp` / `pdf` 文件路径。
   - 调用 `homework_deliver_to_scan_inbox` 将文件以原子写入方式复制进辑册扫描收件箱（不删原件）。
2. 提示老师：若辑册已打开「扫描 → 收件文件夹」监听，新投递的文件会自动进入批次；也可通过 `homework_scan_inbox_status` 确认当前待导入队列。

### 5. 生成可打印 A4 学号填涂答题卡

1. 确认学号位数 `columns`（1–12）、标题 `title`、可选班级 `className` 与输出路径 `outputPath`（`.pdf` 或 `.png`）。
2. 调用 `homework_create_fillin_sheet` 生成 300 DPI 标准 A4 版面，并向老师回报实际输出路径。

### 6. 导出批改结果 / 分班拆表 / 试卷拼版 / 奖状

- 导出作业归档与索引表：确保目标 `outputDirectory` 清晰，调用 `homework_export_batch`（推荐默认 `ArchiveWithIndex` 或按学生合并 `MergePdf`）。
- 教务文档批处理：调用 `teachcraft_run_tool`，常用场景示例：
  - `RosterCompare`：`inputs: [应交名单.xlsx, 已交名单.xlsx]` 生成漏交核对报表
  - `ExcelClassSplit`：`inputs: [年级总表.xlsx]` 按班级拆成独立工作簿
  - `ExamPaperLayout`：`layoutMode: "two-up"` 或 `"booklet"` 输出高分拼版试卷 PDF
  - `CertificateBatch`：`inputs: [奖状底图.png, 获奖名单.xlsx]` 批量生成奖状
  - `PdfMerge` / `PdfSplit` / `ImagesToPdf` / `PdfToImages` / `ImageCompress`

### 7. 软件内可视化协同「成卷 · PaperCraft」（对话改卷、调智学网答题卡与内存看图核验）

当老师要求导入、修改、体检、排版试卷或调整配套答题卡（含 1:1 智学网网阅卡）时，**直接通过 `papercraft_*` MCP 工具操控运行中的成卷窗口**（所有修改自动进入成卷撤销栈 `Ctrl+Z`，且可纯内存看图核验，零临时文件落盘）：

1. **查看现状 / 导入试卷**：
   - `papercraft_get_paper`：读取当前成卷窗口的标题、大题统计、全部版面与智学网 8 项参数、体检诊断（缺答案题号、答题卡附图题号、重复题号）与试题清单；传 `filePath` 可只读离线解析 `.docx` / `.pdf`。
   - `papercraft_import_paper`：拉起成卷窗口并把本机 `.docx` / `.pdf` 试卷（或 `loadDemo: true` 演示卷）载入画布。
2. **改题目 / 改大题 / 调序顺排**（`papercraft_edit_questions`）：
   - `operation: "update"` + `updates: [...]`：单步批量改题号、大题名、题干、选项、答案、解析、分值或题型；**仅改分值/答案/大题名时不要传 `stem`**，可完整保留原图文混排块与插图。
   - `operation: "rename_section"`：批量重命名或归并大题（如把第 23、24 题归入 `五、实验探究题`）。
   - `operation: "add"` / `"remove"` / `"reorder"`：增删试题、移动题序或 `renumberFrom: 1` 从 1 起顺排题号。
3. **调整排版与智学网答题卡**（`papercraft_update_settings`）：
   - 支持纸张分栏（`B4TwoColumn`/`A4Single`/`A4TwoColumn`/`A3ThreeColumn`/`SixteenKSingle`）、字号行距、600 DPI、选择题括号大小统一（`CompactFullwidth`/`StandardFullwidth`/`WideFullwidth`）、卷头/密封线/评分栏开关、答题卡样式（`ByPaperOrder`/`ByQuestionType`/`Zhixuewang`）及全部 8 项智学网参数（`zhixueLayout`、`zhixueExamIdMode`、`zhixueExamIdDigits`、`zhixueEnableForbiddenZone`、`zhixueShowTopReportBannerAndQr`、`zhixueShowPageFooter`、`zhixueSplitSingleAndMultipleChoice`、`zhixueSyncExamIdGridToHomework`）。
4. **纯内存视觉检查**（`papercraft_inspect_preview`）：
   - 切换成卷窗口至 `StudentPaper` / `TeacherAnswers` / `AnswerCard` 与目标 `pageNumber`，直接返回内存 PNG 图像块供核验版面与答题卡细节（禁止把预览图复制到临时目录）。
5. **导出成品 / 同步到辑册 / 撤销**（`papercraft_export_or_sync`）：
   - `action: "export"` + `outputDirectory`：一键导出 600 DPI 矢量 PDF、Word、教师答案卷、配套答题卡与拼版 PDF（传 `filePath` 时支持无窗口离线导出）。
   - `action: "sync_homework"`：同步到「辑册 · 布置作业」（答题卡模式自动预填题框与准考证号填涂区）。
   - `action: "undo"`：撤销最近一步 Live 修改。
