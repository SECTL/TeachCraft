---
name: teachcraft-assistant
description: 操作本机「知微 · TeachCraft」教师工具箱与「辑册 · WorkFolio」作业系统的技能包：读取批次明细与名单、裁剪姓名/题目区域供并发视觉识别、写入带 AI 建议与原因的匹配/批改结果并实时同步到已打开的辑册窗口（支持最多子代理并行及执行前确认）、向扫描收件箱投递作业、生成 A4 学号填涂答题卡、导出归档，以及调用 14 件本地文档工具。
---

# 知微 · TeachCraft 教学助手（WorkBuddy Skill）

本技能通过本机 **MCP 连接器 `teachcraft`**（`TeachCraft.exe --mcp`）直接读取和协同知微在本机保存的作业批次与文档工具。

## 严禁绕过 MCP 手改批次 JSON

1. **禁止使用 Python / 脚本直接改写 `TeachCraft\Homework\batches\*.json`**：那样会绕过领域校验、丢失 AI 匹配建议（`MatchSuggestion`）和题目框坐标，还会让已打开的辑册窗口与磁盘不同步。
2. 所有姓名匹配与 AI 批改**必须且只需**通过官方 MCP 工具执行：
   - 读结构：`homework_get_batch_details`
   - 裁区域图：`homework_prepare_page_crops`
   - 推进度：`homework_report_external_progress`（传入 `parallelAgents`、`phase`、`completedCount`、`totalCount`、`summaryText`、`highlightPageId`、`activePageIds` 与 `entries`，让老师直接在知微主窗口底部实时活动条和辑册 HUD 中看见当前进度、并发子代理路数、正在处理的页徽标与过程流水，无需紧盯 WorkBuddy 窗口）
   - 写回匹配：`homework_apply_ai_matches`
   - 写回批改：`homework_apply_ai_gradings`
3. 写回成功后，**已打开的辑册窗口会自动实时热刷新可视化**（直接显示红框、页列表橙色「AI 建议 · 待确认」徽标、画布左上角与右栏的原因卡片、过程流水条以及待复核框线），**无需也不能让老师关闭重开批次或避开保存**。

## 并行子代理协作策略（姓名匹配 / AI 批改必读）

只要当前任务涉及**姓名匹配**（含未匹配页、重名消歧、待确认 AI 匹配建议核对）或**AI 批改**（含多页/多题批量批改、待人工复核题目复检），必须严格遵循以下三条规则：

1. **使用最多子代理跑并行**：
   - 先用 `homework_prepare_page_crops` 切好裁剪图，再将作业页、学生分片或题目分片拆给**当前支持的最大并行数子代理（智能体团队）**并发执行，最后统一汇总写回，避免单智能体串行处理拖慢全班进度。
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

### 1. 协同姓名匹配（含 AI 建议与可视化同步）

1. 调用 `homework_get_batch_details`（传入 `onlyUnmatched: true` 可只看未匹配页）拿到准确 `batch.id`、`matchRegion`、全部 `roster`（`studentId` / `number` / `name` / `remainingCapacity`）与待匹配页 `pages`（`pageId` / `index` / `sourcePath`）。
2. 调用 `homework_prepare_page_crops`：若已有 `matchRegion`，用 `mode: "matchRegion"` 仅裁剪姓名/学号区；若未框选，用 `mode: "fullPage"` 渲染页图。
3. 适用上述「并行子代理协作策略」：检查子代理开关并向用户确认是否以最多子代理并行识别；子代理每完成一批分片，立即调用 `homework_report_external_progress`（`action: "match-progress"`，附带 `parallelAgents`、`completedCount`、`totalCount`、`summaryText`、`highlightPageId`、`activePageIds`、`entries`）让知微与已打开的辑册窗口同步跳出「Agent 处理中」徽标、实时进度与逐页流水。
4. 汇总子代理结果，逐页写入真实且有依据的 `reason`（如读到的姓名/学号字迹、同音字或残缺判断）：
   - **高度确定且唯一**：`status: "Matched"`，传入 `studentId` 和 `reason`。
   - **字迹较糊、重名或有疑点**：`status: "Suggested"`、`needsConfirmation: true`，传入 `studentId` 和具体建议原因 `reason`（辑册将在列表标出橙色「AI 建议 · 待确认」，并在画布左上角与右栏弹出原因卡和「确认 AI 建议」按钮）。
   - **空白 / 无法辨认 / 超出应交页数**：`status: "Unmatched"`，写入明确 `reason`（在画布与列表直接显示说明）。
   - 若试卷每名学生应交 >= 2 页且背面没写名字、紧跟正面后，可同时传 `autoPairContinuation: true`。
5. 调用 `homework_apply_ai_matches` 一次或分批写入；写入完成后告诉老师 **已自动实时同步到打开的辑册窗口**，重点提示老师点击窗口顶部或右栏的 **「查看下一待确认」** 复核带有橙色标记的页面即可。

### 2. 协同 AI 批改（含题框标注与逐题复核可视化）

1. 调用 `homework_get_batch_details` 获取 `templates`（含每题 `id`、`label`、`standardAnswer`、`maxScore`、`region`）和已匹配学生页。
2. 调用 `homework_prepare_page_crops`（有模板优先用 `mode: "templateQuestions"`，无模板用 `mode: "fullPage"`）。
3. 按并行子代理规则向用户确认后并发看图批改，每批完成后立即调用 `homework_report_external_progress`（`action: "grade-progress"`，附带 `parallelAgents`、`completedCount`、`totalCount`、`summaryText`、`highlightPageId`、`activePageIds`、`entries`）同步可视化进度。
4. 调用 `homework_apply_ai_gradings`（传入 `templateId`）写回每页每题的 `verdict`（`Correct`/`Partial`/`Incorrect`/`Blank`/`Unreadable`）、`readAnswer`、`expectedAnswer`、`errorReason`、`confidence`、`needsManualReview` 等；辑册画布将实时画出题框与对错标记并刷新「待人工审查」队列。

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
