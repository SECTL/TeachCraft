using System.Text.Json;
using System.Text.Json.Nodes;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Persistence;
using Homework.Core.Recognition;
using Homework.Core.Scanning;
using PaperCraft.Core;
using TeachCraft.Core.Tools;
using TeachCraft.Shared;

namespace TeachCraft.Mcp;

/// <summary>
/// 向 WorkBuddy 暴露的 8 项本地知微工具（只读教学进度与统计、扫描收件投递、A4 填涂卡生成、
/// 作业归档导出，以及 14 件本地文档/图片/表格/排版/奖状工具统一入口）。全程在本机存储目录与指定路径运行。
/// </summary>
public static class TeachCraftMcpTools
{
    public static IReadOnlyList<McpToolDefinition> BuildAll(TeachCraftMcpEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(env);
        var tracker = new McpActivityTracker(env);

        McpToolDefinition[] definitions =
        [
            new(
                "teachcraft_overview",
                "查看本机「知微 · TeachCraft」版本、工作目录、已保存作业批次数量、已布置作业数量及扫描收件箱概况（只读，不含学生姓名与凭据）。",
                Schema([], required: []),
                (args, _) => Task.FromResult(RunOverview(env))),

            new(
                "homework_list_batches",
                "列出本机辑册已保存的作业批次（按更新时间倒序），返回页数、已匹配/未匹配数、批改正确率与待审查统计。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["state"] = StringEnumProp("按批次状态过滤", ["all", "Editing", "Committed"]),
                    ["limit"] = IntProp("最多返回条数（1–100，默认 20）", 1, 100),
                }, required: []),
                (args, _) => Task.FromResult(RunListBatches(env, args))),

            new(
                "homework_get_batch_report",
                "查看指定作业批次的详细报告：全班应交/实交/缺交名单、待确认 AI 匹配页、全班按题错题分布以及每位学生的批改统计。若后续需要智能体协同做姓名匹配或 AI 批改，应使用最多子代理跑并行，并在执行最高并行前先询问用户是否继续；若子代理未开启，提醒用户在「WorkBuddy 设置 > 智能体 > 智能体团队管理」打开。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称（精确或包含匹配）"),
                    ["includeStudentNames"] = BoolProp("是否包含学生姓名与学号明细（默认 true；设 false 可脱敏只看汇总）"),
                    ["includeQuestionBreakdown"] = BoolProp("是否返回按题错题与待人工审查分布（默认 true）"),
                    ["templateId"] = StringProp("可选，关联的已布置作业 GUID（templateId）；省略时自动按题目编号匹配已有作业信息"),
                }, required: []),
                (args, _) => Task.FromResult(RunBatchReport(env, args))),

            new(
                "homework_scan_inbox_status",
                "读取辑册扫描收件箱配置及当前等待导入的图片 / PDF 文件列表（只读）。",
                Schema([], required: []),
                (args, _) => Task.FromResult(RunScanInboxStatus(env))),

            new(
                "homework_deliver_to_scan_inbox",
                "把本机下载或收到的学生作业图片 / PDF（png/jpg/jpeg/bmp/pdf）原子复制到辑册扫描收件箱；源件不会被删除或改名，辑册打开「扫描任务 → 收件文件夹」监听时会自动吸入批次。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["filePaths"] = StringArrayProp("待投递的源文件完整路径列表"),
                    ["inboxDirectory"] = StringProp("可选目标收件文件夹路径；不传则使用辑册已配置的扫描收件箱"),
                }, required: ["filePaths"]),
                (args, _) => Task.FromResult(RunDeliverToScanInbox(env, args))),

            new(
                "homework_create_fillin_sheet",
                "使用辑册排版管线生成可打印的 300 DPI A4 学号填涂答题卡（PDF 或 PNG，支持 1–12 位学号列）。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["outputPath"] = StringProp("输出文件路径（推荐以 .pdf 或 .png 结尾）"),
                    ["columns"] = IntProp("学号位数 / 填涂列数（1–12）", 1, 12),
                    ["title"] = StringProp("页眉标题（默认「学号填涂答题卡」）"),
                    ["className"] = StringProp("可选班级副标题（如「八年级1班」）"),
                    ["format"] = StringEnumProp("输出格式（不传则按输出扩展名推断，默认 pdf）", ["pdf", "png"]),
                    ["overwrite"] = BoolProp("目标已存在时是否允许覆盖（默认 false）"),
                }, required: ["outputPath", "columns"]),
                (args, _) => Task.FromResult(RunCreateFillInSheet(args))),

            new(
                "homework_export_batch",
                "按辑册导出引擎把已保存批次无损导出到指定目录（重命名归档、按学生合并 PDF、带索引工作簿、分文件夹、带批改标记图或纯标记层），绝不修改原件。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["outputDirectory"] = StringProp("导出目标文件夹完整路径"),
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["mode"] = StringEnumProp("导出形态（默认 ArchiveWithIndex）",
                    [
                        "RenameArchive",
                        "MergePdf",
                        "ArchiveWithIndex",
                        "CopyToFolders",
                        "GradedArchive",
                        "MarksOnly",
                    ]),
                    ["overwriteExisting"] = BoolProp("目标文件已存在时是否允许覆盖（默认 false）"),
                }, required: ["outputDirectory"]),
                (args, token) => Task.FromResult(RunExportBatch(env, args, token))),

            new(
                "teachcraft_run_tool",
                "调用知微内置 14 件本地文档/教学处理工具之一：图片转格式/缩放/压缩/水印、PDF转Word/Word转PDF/图合PDF/PDF转图/PDF合并/PDF拆分、名单核对、Excel按班拆分、试卷拼版、奖状批量生成。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["kind"] = StringEnumProp("工具类型", Enum.GetNames<ToolKind>()),
                    ["inputs"] = StringArrayProp("输入文件路径列表（名单核对依次为应交、已交；奖状生成依次为底图、Excel 名单）"),
                    ["output"] = StringProp("输出文件或输出目录路径（不能与任一输入路径相同）"),
                    ["format"] = StringProp("图片转换目标格式：png / jpg / webp"),
                    ["width"] = IntProp("图片缩放目标宽度（像素）", 1, 20000),
                    ["height"] = IntProp("图片缩放目标高度（像素）", 1, 20000),
                    ["percent"] = NumberProp("图片缩放百分比（如 50）"),
                    ["keepAspect"] = BoolProp("图片缩放是否等比（默认 true）"),
                    ["quality"] = IntProp("图片编码质量 1–100（默认 85）", 1, 100),
                    ["maxEdge"] = IntProp("图片压缩长边上限（像素）", 16, 20000),
                    ["watermarkText"] = StringProp("图片水印文字"),
                    ["watermarkPosition"] = StringEnumProp("水印位置（默认 BottomRight）", Enum.GetNames<WatermarkPosition>()),
                    ["watermarkOpacity"] = NumberProp("水印透明度 0.05–1.0（默认 0.8）"),
                    ["watermarkScale"] = NumberProp("水印相对字号倍率 0.3–3.0（默认 1.0）"),
                    ["pageRange"] = StringProp("PDF 拆分页码范围（如 \"1-3,5\"）"),
                    ["keepLayout"] = BoolProp("PDF 转 Word 是否保留版式图片模式（默认 false 提取文本）"),
                    ["dpi"] = IntProp("渲染 DPI（默认 150）", 72, 600),
                    ["layoutMode"] = StringEnumProp("试卷拼版模式（two-up 或 booklet，默认 two-up）", ["two-up", "booklet"]),
                    ["examPaperDpi"] = IntProp("试卷拼版输出 DPI（默认 600）", 150, 1200),
                    ["certificateWorksheet"] = StringProp("奖状生成指定工作表名（留空取首表）"),
                    ["certificateHeaderRow"] = IntProp("奖状名单表头行号（1 基，默认 1）", 1, 1000),
                    ["certificateNameColumn"] = IntProp("奖状姓名列下标（0 基，-1 自动匹配）", -1, 1000),
                    ["certificateAwardColumn"] = IntProp("奖状奖项列下标（0 基，-1 自动匹配）", -1, 1000),
                }, required: ["kind", "inputs", "output"]),
                (args, token) => Task.FromResult(RunTool(args, token))),

            new(
                "homework_visual_ai_match",
                "直接拉起知微「辑册」窗口并打开目标批次启动可视化 AI 匹配（优先自动触发软件内置「AI 匹配」；若软件尚未配置模型接口或未框选姓名区，则返回实时工作区明细并指示并行子代理调用 homework_inspect_live_page 在内存中取图 + 同步驱动画布切页，绝不复制文件到临时目录）。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["useBuiltinWhenAvailable"] = BoolProp("若软件已配置好 AI 匹配接口，是否直接在软件内运行内置 AI 匹配（默认 true）"),
                    ["autoPairContinuation"] = BoolProp("是否开启匹配后自动顺延背面未匹配页（默认 false）"),
                    ["bringToFront"] = BoolProp("是否自动激活并置前知微辑册窗口（默认 true）"),
                }, required: []),
                (args, token) => TeachCraftMcpHomeworkSync.RunVisualAiMatchAsync(env, args, token, tracker)),

            new(
                "homework_visual_ai_grade",
                "直接拉起知微「辑册」窗口并打开目标批次启动可视化 AI 批改（优先自动触发软件内置「AI 批改」；若软件尚未配置模型接口，则返回实时工作区与已布置作业明细）。发起批改前若用户尚未明确留痕与批改策略，请先询问：解答题批改（按步骤批/按答案批）、客观题错题标记、解答题错题标记、留痕给分（不标/+N/-N）、结果展示制式（分数制/得分率/等级制/不展示）、对错笔迹与配色、批改日期开关。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["templateId"] = StringProp("可选，指定使用的已布置作业 GUID（templateId）"),
                    ["useBuiltinWhenAvailable"] = BoolProp("若软件已配置好 AI 批改接口，是否直接在软件内运行内置 AI 批改（默认 true）"),
                    ["bringToFront"] = BoolProp("是否自动激活并置前知微辑册窗口（默认 true）"),
                    ["subjectiveStrategy"] = StringEnumProp("解答题批改策略：ByStep（按步骤批）、ByAnswer（按答案批）", ["ByStep", "ByAnswer"]),
                    ["objectiveWrongMark"] = StringEnumProp("客观题错题标记：VerdictOnly（仅批对错）、ShowCorrectAnswer（标正确答案）", ["VerdictOnly", "ShowCorrectAnswer"]),
                    ["subjectiveWrongMark"] = StringEnumProp("解答题错题标记：VerdictOnly（仅批对错）、ShowErrorReason（标错因分析）、ShowStepScoreBreakdown（标步骤得分明细）、ShowCorrectAnswer（标正确答案）", ["VerdictOnly", "ShowErrorReason", "ShowStepScoreBreakdown", "ShowCorrectAnswer"]),
                    ["scoreCalloutMode"] = StringEnumProp("留痕给分：None（不标分数）、EarnedPoints（强调得分如 +5）、DeductedPoints（强调扣分如 -5）", ["None", "EarnedPoints", "DeductedPoints"]),
                    ["summaryDisplayMode"] = StringEnumProp("结果展示制式：Score（分数制）、Rate（得分率）、Grade（等级制）、None（不展示）", ["Score", "Rate", "Grade", "None"]),
                    ["markPalette"] = StringEnumProp("对错配色预设：Default（绿/橙/红）、ClassicRed（全朱红）、WarmCoral（全暖橙）、ForestGreen（翠绿/暖橙/朱红）、TeacherBlue（全批阅蓝）", ["Default", "ClassicRed", "WarmCoral", "ForestGreen", "TeacherBlue"]),
                    ["correctStroke"] = StringEnumProp("正确标记笔迹：ClassicCheck、SoftCheck、CrispCheck", ["ClassicCheck", "SoftCheck", "CrispCheck"]),
                    ["partialStroke"] = StringEnumProp("半对标记笔迹：CheckSlash、SlashOnly、HalfCheck", ["CheckSlash", "SlashOnly", "HalfCheck"]),
                    ["incorrectStroke"] = StringEnumProp("错误标记笔迹：Cross、Circle、Backslash", ["Cross", "Circle", "Backslash"]),
                    ["showGradedDate"] = BoolProp("是否在留痕汇总下方标注批改日期"),
                    ["savePreferencesAsDefault"] = BoolProp("是否同时存为本机常用默认留痕与批改设置（默认 false）"),
                }, required: []),
                (args, token) => TeachCraftMcpHomeworkSync.RunVisualAiGradeAsync(env, args, token, tracker)),

            new(
                "homework_inspect_live_page",
                "用于 WorkBuddy / SubAgent 直接在软件可视化联动模式下看图识别：立即通知已打开的知微辑册窗口切换到目标作业页、点亮子代理工位徽章并在内存里直接返回 PNG 图像块（零临时文件落盘，禁止再复制到临时目录）。建议每次取 1–3 页以便并发流式写回。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["pageId"] = StringProp("单页 GUID（与 pageIds 二选一；都不传时取下一张未匹配页）"),
                    ["pageIds"] = StringArrayProp("最多 4 页 GUID 数组；建议并行子代理各领 1–3 页并发执行"),
                    ["mode"] = StringEnumProp("看图模式：matchRegion（优先姓名框，未框选自动回退整页）、templateQuestions（按已布置作业逐题裁图）、fullPage（整页）", ["matchRegion", "templateQuestions", "fullPage"]),
                    ["templateId"] = StringProp("当 mode=templateQuestions 时使用的已布置作业 GUID"),
                    ["maxEdge"] = IntProp("返回图像长边像素上限（200–2200，默认 1200）", 200, 2200),
                    ["workerId"] = StringProp("当前子代理工位编号（如 W1），将实时显示在辑册界面上"),
                    ["statusText"] = StringProp("当前子代理状态说明，如：正在识读第 3 页姓名框"),
                    ["parallelAgents"] = IntProp("当前并发执行的子代理总路数（0–64）", 0, 64),
                    ["completedCount"] = IntProp("当前累计已完成页数", 0, 100000),
                    ["totalCount"] = IntProp("本轮总页数", 0, 100000),
                    ["bringToFront"] = BoolProp("是否置前窗口（默认 false，避免多子代理并发时频繁抢焦点）"),
                }, required: []),
                (args, token) => TeachCraftMcpHomeworkSync.RunInspectLivePageAsync(env, args, token, tracker)),

            new(
                "homework_get_batch_details",
                "读取指定作业批次的完整数据明细：包含批次元数据、已框选 MatchRegion/FillInRegion 坐标、全班学生 roster（studentId/班/学号/姓名/剩余可匹配页数）、逐页 pageId/原图路径/现有 AI 匹配建议与原因（matchSuggestion）、以及已保存的布置作业信息与题框坐标。严禁直接读取或手改 batches/*.json 原始文件。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称（精确或包含匹配）"),
                    ["onlyUnmatched"] = BoolProp("是否只返回未匹配学生的页（默认 false）"),
                    ["includeGradingDetails"] = BoolProp("是否附带每页逐题批改结果明细（默认 false）"),
                }, required: []),
                (args, _) => Task.FromResult(TeachCraftMcpHomeworkSync.RunGetBatchDetails(env, args))),

            new(
                "homework_prepare_page_crops",
                "兼容工具（导出裁图文件到目录）：仅当确需把裁剪图写入磁盘给外部脚本时使用；在 WorkBuddy SubAgent 进行 AI 匹配/批改时，请改用 homework_visual_ai_match 与 homework_inspect_live_page 直接内存取图并联动软件画布，不要复制文件到临时目录。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一；都不传时取最新一份批次）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["pageIds"] = StringArrayProp("指定要裁剪的页 GUID 列表；省略时 matchRegion 默认取未匹配页，其余模式取全部页"),
                    ["mode"] = StringEnumProp("裁剪模式：matchRegion（姓名/学号框）、fullPage（整页）、templateQuestions（按已布置作业逐题）", ["matchRegion", "fullPage", "templateQuestions"]),
                    ["templateId"] = StringProp("当 mode=templateQuestions 时使用的已布置作业 GUID"),
                    ["maxEdge"] = IntProp("输出 PNG 长边上限（200–3000，默认 1400）", 200, 3000),
                    ["outputDirectory"] = StringProp("可选输出文件夹；省略时放到本机临时目录 TeachCraft/WorkBuddyCrops 下"),
                }, required: []),
                (args, token) => Task.FromResult(TeachCraftMcpHomeworkSync.RunPreparePageCrops(env, args, token, tracker))),

            new(
                "homework_report_external_progress",
                "向知微与辑册窗口实时推送 WorkBuddy Agent 与并行子代理正在做什么（并行路数、正在处理的 pageId、实时流水），让老师不用切窗口也能直观看见进度。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["action"] = StringEnumProp("进度类型", ["match-progress", "grade-progress"]),
                    ["phase"] = StringEnumProp("阶段标识（默认自动推断）", ["reading", "cropping", "matching", "grading", "tool", "done"]),
                    ["parallelAgents"] = IntProp("当前并发执行的子代理数量（0–64）", 0, 64),
                    ["completedCount"] = IntProp("已完成页数或条数", 0, 100000),
                    ["totalCount"] = IntProp("总页数或总条数", 0, 100000),
                    ["summaryText"] = StringProp("状态摘要文案（如：WorkBuddy 8 子代理并行匹配中 6/12）"),
                    ["matchedCount"] = IntProp("已直接匹配数", 0, 100000),
                    ["suggestedCount"] = IntProp("待确认建议数", 0, 100000),
                    ["unmatchedCount"] = IntProp("未匹配数", 0, 100000),
                    ["gradedCount"] = IntProp("已批改页数", 0, 100000),
                    ["highlightPageId"] = StringProp("可选，当前焦点页 GUID（辑册可自动切换预览跟随焦点）"),
                    ["activePageIds"] = StringArrayProp("可选，当前多子代理正在同时处理的页 GUID 列表（界面标出「Agent 处理中」）"),
                    ["entries"] = ObjectArrayProp(
                        "可选，最近一批完成记录胶囊，用于展示到实时流水",
                        new Dictionary<string, JsonObject>
                        {
                            ["tag"] = StringProp("短标签，如 匹配 / AI建议 / 批改"),
                            ["targetLabel"] = StringProp("对象，如 第3页 · 陈屿"),
                            ["outcomeText"] = StringProp("结论，如 疑似陈屿，请确认"),
                            ["tone"] = StringEnumProp("色彩语义", ["neutral", "success", "warning", "error"]),
                            ["pageId"] = StringProp("关联页 GUID"),
                        },
                        required: ["targetLabel", "outcomeText"]),
                    ["workers"] = ObjectArrayProp(
                        "可选，并发子代理工位状态数组（不传时按 activePageIds / parallelAgents 自动生成可视工位）",
                        new Dictionary<string, JsonObject>
                        {
                            ["workerId"] = StringProp("子代理标识，如 W1"),
                            ["targetLabel"] = StringProp("处理对象，如 第1-3页 / 未知2"),
                            ["statusText"] = StringProp("当前动作或发现，如 识别姓名中… / 疑似陈屿"),
                            ["state"] = StringEnumProp("工位状态", ["running", "done", "warning", "error"]),
                            ["pageId"] = StringProp("关联作业页 GUID（点击可直达该页）"),
                        },
                        required: ["targetLabel", "statusText"]),
                }, required: ["action", "completedCount", "totalCount"]),
                (args, token) => TeachCraftMcpHomeworkSync.RunReportExternalProgressAsync(env, args, token, tracker)),

            new(
                "homework_apply_ai_matches",
                "把 WorkBuddy AI 匹配结论实时写入知微辑册窗口（若桌面端正在运行则直接进入画布与撤销栈并即时刷新绿/橙 AI 建议徽标与原因卡片，支持流式逐页写入；桌面端未打开时自动安全写入本机快照）。严禁直接改写批次 JSON 文件。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["autoPairContinuation"] = BoolProp("当每人应交 >= 2 页时，是否紧接着按顺序将背面未匹配页自动顺延配对给前页学生（默认 false）"),
                    ["keepRunning"] = BoolProp("流式逐页写入时传 true，保持软件进度条处于并行执行中；最后一批完成后传 false"),
                    ["matchRegion"] = RectProp("可选，若由 AI 定位到了统一姓名区域则同步写入归一化坐标 {x,y,width,height}"),
                    ["summaryText"] = StringProp("可选，写入实时同步提示条的摘要文案"),
                    ["matches"] = ObjectArrayProp(
                        "每页匹配结果数组：包含 pageId、studentId（未匹配可省略）、status（Matched|Suggested|Unmatched）、reason（AI 读数/依据/待确认原因）",
                        new Dictionary<string, JsonObject>
                        {
                            ["pageId"] = StringProp("作业页 GUID"),
                            ["studentId"] = StringProp("匹配到的学生 GUID；Unmatched 时留空或不传"),
                            ["status"] = StringEnumProp("匹配结论状态", ["Matched", "Suggested", "Unmatched"]),
                            ["needsConfirmation"] = BoolProp("是否需要老师人工确认（Suggested 建议设为 true）"),
                            ["reason"] = StringProp("AI 识别到的姓名/学号原文及判断或失败原因（将展示在辑册面板和徽标中）"),
                            ["overwriteExisting"] = BoolProp("是否允许覆盖该页原有匹配（默认 false）"),
                        },
                        required: ["pageId"]),
                }, required: ["matches"]),
                (args, token) => TeachCraftMcpHomeworkSync.RunApplyAiMatchesAsync(env, args, token, tracker)),

            new(
                "homework_apply_ai_gradings",
                "把 WorkBuddy AI 批改结论实时写入知微辑册窗口（若桌面端正在运行则直接进入画布与撤销栈并实时刷新题框对错标注与逐题复核栏；桌面端未打开时自动安全写入本机快照）。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["batchId"] = StringProp("批次 GUID（与 batchName 二选一）"),
                    ["batchName"] = StringProp("批次名称"),
                    ["templateId"] = StringProp("可选，关联已布置作业 GUID（将自动补齐题框归一化坐标与满分值）"),
                    ["modelName"] = StringProp("可选，记录的模型标识（默认 WorkBuddy）"),
                    ["preserveManualGrades"] = BoolProp("是否保留老师已人工确认的题目结论（默认 true）"),
                    ["keepRunning"] = BoolProp("流式逐页写入时传 true；最后一批传 false"),
                    ["summaryText"] = StringProp("可选，实时同步摘要文案"),
                    ["subjectiveStrategy"] = StringEnumProp("可选，同步更新解答题批改策略", ["ByStep", "ByAnswer"]),
                    ["objectiveWrongMark"] = StringEnumProp("可选，同步更新客观题错题标记", ["VerdictOnly", "ShowCorrectAnswer"]),
                    ["subjectiveWrongMark"] = StringEnumProp("可选，同步更新解答题错题标记", ["VerdictOnly", "ShowErrorReason", "ShowStepScoreBreakdown", "ShowCorrectAnswer"]),
                    ["scoreCalloutMode"] = StringEnumProp("可选，同步更新留痕给分显示", ["None", "EarnedPoints", "DeductedPoints"]),
                    ["summaryDisplayMode"] = StringEnumProp("可选，同步更新结果展示制式", ["Score", "Rate", "Grade", "None"]),
                    ["markPalette"] = StringEnumProp("可选，对错配色预设", ["Default", "ClassicRed", "WarmCoral", "ForestGreen", "TeacherBlue"]),
                    ["showGradedDate"] = BoolProp("可选，是否在留痕汇总下方标注批改日期"),
                    ["gradings"] = ObjectArrayProp(
                        "按页写入的批改结论数组",
                        new Dictionary<string, JsonObject>
                        {
                            ["pageId"] = StringProp("作业页 GUID"),
                            ["results"] = ObjectArrayProp(
                                "该页各题批改条目",
                                new Dictionary<string, JsonObject>
                                {
                                    ["questionId"] = StringProp("题号（如 1、15.2）"),
                                    ["verdict"] = StringEnumProp("判定", ["Correct", "Partial", "Incorrect", "Blank", "Unreadable"]),
                                    ["readAnswer"] = StringProp("识别到的学生作答内容"),
                                    ["expectedAnswer"] = StringProp("标准答案（省略时自动从已布置作业继承）"),
                                    ["errorReason"] = StringProp("错因或批改评语"),
                                    ["summary"] = StringProp("简要评语（当未传 errorReason 时使用）"),
                                    ["confidence"] = NumberProp("0..1 置信度"),
                                    ["score"] = NumberProp("得分（省略时按已布置作业满分与判定自动计算）"),
                                    ["maxScore"] = NumberProp("满分（省略时自动从已布置作业继承，用于计算得分率与 -N 扣分）"),
                                    ["stepBreakdown"] = StringProp("可选，步骤得分明细（如 列式+2，计算-1）"),
                                    ["isObjective"] = BoolProp("可选，是否为客观题（用于区分客观题正确答案与解答题错因标注）"),
                                    ["needsManualReview"] = BoolProp("是否标记为待人工复核"),
                                    ["reviewReason"] = StringProp("待复核说明"),
                                    ["region"] = RectProp("可选自定义归一化题框 {x,y,width,height}"),
                                    ["answerRect"] = RectProp("推荐填写：学生手写答案（优先框住最终作答/结论）在整页中的归一化坐标 {x,y,width,height}，用于把批改勾叉直接打在答案上"),
                                    ["cropAnswerRect"] = RectProp("推荐填写：若通过 homework_inspect_live_page(mode:\"templateQuestions\") 看裁图定位，传答案在该裁图内的归一化坐标 {x,y,width,height}，软件会自动换算到整页"),
                                    ["subMarks"] = ObjectArrayProp(
                                        "可选，大题包含多个小问/多个填空时必传：按小问逐项打 ✓ / ✕",
                                        new Dictionary<string, JsonObject>
                                        {
                                            ["label"] = StringProp("小问标签，如 (1)、(2)"),
                                            ["verdict"] = StringEnumProp("小问判定", ["Correct", "Partial", "Incorrect", "Blank", "Unreadable"]),
                                            ["answerRect"] = RectProp("整页坐标 {x,y,width,height}"),
                                            ["cropAnswerRect"] = RectProp("裁图内归一化坐标 {x,y,width,height}（自动换算到整页）"),
                                        },
                                        required: ["verdict"]),
                                },
                                required: ["questionId", "verdict"]),
                        },
                        required: ["pageId", "results"]),
                }, required: ["gradings"]),
                (args, token) => TeachCraftMcpHomeworkSync.RunApplyAiGradingsAsync(env, args, token, tracker)),

            new(
                "papercraft_get_paper",
                "读取知微「成卷 · PaperCraft」当前打开试卷的概况、全部排版/卷头/智学网答题卡参数、大题统计、体检诊断（缺答案/答题卡附图/重复题号）与试题清单；也可传 filePath 只读解析本机 .docx/.pdf 试卷。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["filePath"] = StringProp("可选，本机 .docx/.pdf 文件路径（不传则读取正在运行的成卷窗口实时内容）"),
                    ["includeQuestions"] = BoolProp("是否返回试题列表（默认 true）"),
                    ["includeFullStem"] = BoolProp("是否返回完整题干/选项/解析（默认 false 返回摘要）"),
                    ["sectionFilter"] = StringProp("可选，按大题名包含筛选"),
                    ["kindFilter"] = StringEnumProp("可选，按题型筛选", Enum.GetNames<ParsedQuestionKind>()),
                    ["missingAnswerOnly"] = BoolProp("仅返回缺少标准答案的题目（默认 false）"),
                    ["questionIds"] = StringArrayProp("可选，仅返回指定题号"),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 false）"),
                }, required: []),
                (args, token) => TeachCraftMcpPaperCraftSync.RunGetPaperAsync(env, args, token)),

            new(
                "papercraft_import_paper",
                "拉起知微「成卷 · PaperCraft」窗口并实时导入本机 Word (.docx) / PDF 试卷或载入内置演示卷（自动进入成卷撤销栈）。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["filePath"] = StringProp("本机 .docx 或 .pdf 文件完整路径"),
                    ["loadDemo"] = BoolProp("是否载入内置示例演示卷（默认 false）"),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 true）"),
                }, required: []),
                (args, token) => TeachCraftMcpPaperCraftSync.RunImportPaperAsync(env, args, token)),

            new(
                "papercraft_edit_questions",
                "实时修改运行中「成卷 · PaperCraft」窗口里的试题（批量改题干/选项/答案/解析/分值/题型、重命名或归并大题、增删题、移动与顺排题号）；每次调用合并为 1 步可撤销操作并立即刷新预览。改分值/答案/大题名时不要传 stem 可完整保留图文混排块。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["operation"] = StringEnumProp("操作类型", ["update", "rename_section", "add", "remove", "reorder"]),
                    ["updates"] = ObjectArrayProp(
                        "operation=update 时的批量修改条目数组",
                        new Dictionary<string, JsonObject>
                        {
                            ["questionId"] = StringProp("原题号（必填）"),
                            ["newId"] = StringProp("新题号"),
                            ["sectionTitle"] = StringProp("新大题名（如 四、作图题、五、实验探究题）"),
                            ["stem"] = StringProp("新题干正文（保留原插图）"),
                            ["optionsText"] = StringProp("新选项文本"),
                            ["answer"] = StringProp("新标准答案"),
                            ["explanation"] = StringProp("新解析"),
                            ["score"] = NumberProp("新分值（>=0）"),
                            ["kind"] = StringEnumProp("新题型", Enum.GetNames<ParsedQuestionKind>()),
                        },
                        required: ["questionId"]),
                    ["reason"] = StringProp("修改原因说明（写入撤销栈）"),
                    ["fromSection"] = StringProp("operation=rename_section 时的原大题包含匹配"),
                    ["toSection"] = StringProp("operation=rename_section 时的目标大题名"),
                    ["setKind"] = StringEnumProp("operation=rename_section 时可选同步统一题型", Enum.GetNames<ParsedQuestionKind>()),
                    ["id"] = StringProp("operation=add 时的新题号"),
                    ["sectionTitle"] = StringProp("operation=add 时的大题名"),
                    ["kind"] = StringEnumProp("operation=add 时的题型", Enum.GetNames<ParsedQuestionKind>()),
                    ["score"] = NumberProp("operation=add 时的分值"),
                    ["stem"] = StringProp("operation=add 时的题干"),
                    ["optionsText"] = StringProp("operation=add 时的选项"),
                    ["answer"] = StringProp("operation=add 时的答案"),
                    ["explanation"] = StringProp("operation=add 时的解析"),
                    ["afterQuestionId"] = StringProp("operation=add/reorder 时的锚点题号"),
                    ["insertIndex"] = IntProp("operation=add 时的 0 基位置", 0, 500),
                    ["questionIds"] = StringArrayProp("operation=remove/rename_section 时的题号列表"),
                    ["renumber"] = BoolProp("operation=remove 后是否顺排剩余题号"),
                    ["moveQuestionId"] = StringProp("operation=reorder 时要移动的题号"),
                    ["targetIndex"] = IntProp("operation=reorder 时的目标 0 基下标", 0, 500),
                    ["orderedIds"] = StringArrayProp("operation=reorder 时的完整/前置新顺序"),
                    ["renumberFrom"] = IntProp("operation=reorder 时从该数字起重新顺排全部题号（如 1）", 1, 999),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 true）"),
                }, required: ["operation"]),
                (args, token) => TeachCraftMcpPaperCraftSync.RunEditQuestionsAsync(env, args, token)),

            new(
                "papercraft_update_settings",
                "实时调整「成卷 · PaperCraft」纸张分栏、字号行距、600 DPI、选择题括号大小、卷头/密封线/评分栏、印前拼版、答题卡样式（ByPaperOrder / ByQuestionType / Zhixuewang）及智学网全部 8 项参数（单步可撤销并刷新预览）。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["mainTitle"] = StringProp("主标题"),
                    ["subtitle"] = StringProp("副标题"),
                    ["metaLine"] = StringProp("时长与满分说明"),
                    ["noticeLine"] = StringProp("注意事项"),
                    ["bindingFieldsText"] = StringProp("密封线考生栏文字"),
                    ["headerAlignment"] = StringEnumProp("卷头对齐", Enum.GetNames<ExamHeaderAlignment>()),
                    ["showMainTitle"] = BoolProp("显示主标题"),
                    ["showSubtitle"] = BoolProp("显示副标题"),
                    ["showMetaLine"] = BoolProp("显示时长满分"),
                    ["showNoticeLine"] = BoolProp("显示注意事项"),
                    ["showCandidateFields"] = BoolProp("显示密封线考生填写栏"),
                    ["showBindingLine"] = BoolProp("每张纸均印密封线"),
                    ["showScoreTable"] = BoolProp("显示卷首评分栏"),
                    ["paperSize"] = StringEnumProp("纸张与分栏", Enum.GetNames<ExamPaperSize>()),
                    ["answerMode"] = StringEnumProp("答案分离模式", Enum.GetNames<AnswerOutputMode>()),
                    ["postLayout"] = StringEnumProp("印前拼版", Enum.GetNames<PrintPostLayout>()),
                    ["blankPlacement"] = StringEnumProp("补白位置", Enum.GetNames<PostLayoutBlankPlacement>()),
                    ["imageSizePreset"] = StringEnumProp("插图密度", Enum.GetNames<ExamImageSizePreset>()),
                    ["choiceParenthesisStyle"] = StringEnumProp("选择题括号统一", Enum.GetNames<ChoiceParenthesisStyle>()),
                    ["keepAnswerSpaceOnStudentPaper"] = BoolProp("启用答题卡时保留学生卷留白"),
                    ["preventOrphanLastPage"] = BoolProp("自动收拢末页孤行/孤框"),
                    ["teacherPaperMode"] = StringEnumProp("教师卷纸张模式", Enum.GetNames<TeacherEditionPaperMode>()),
                    ["titleFontSizePt"] = NumberProp("标题字号 pt（12–28）"),
                    ["bodyFontSizePt"] = NumberProp("正文字号 pt（8–16）"),
                    ["lineSpacing"] = NumberProp("行距倍率（1.1–2.2）"),
                    ["pdfDpi"] = IntProp("PDF DPI（150–1200，推荐 600）", 150, 1200),
                    ["answerCardStyle"] = StringEnumProp("答题卡样式", Enum.GetNames<ExamAnswerCardStyle>()),
                    ["generateAnswerCard"] = BoolProp("生成配套答题卡"),
                    ["exportDocx"] = BoolProp("导出 Word"),
                    ["exportPdf"] = BoolProp("导出 PDF"),
                    ["syncAsAnswerCardMode"] = BoolProp("同步到辑册采用答题卡模式"),
                    ["zhixueLayout"] = StringEnumProp("智学网栏数", Enum.GetNames<ZhixueCardLayout>()),
                    ["zhixueExamIdMode"] = StringEnumProp("智学网考号版式", Enum.GetNames<ZhixueExamIdMode>()),
                    ["zhixueExamIdDigits"] = IntProp("智学网考号位数（4–12）", 4, 12),
                    ["zhixueEnableForbiddenZone"] = BoolProp("智学网启用禁止作答区"),
                    ["zhixueShowTopReportBannerAndQr"] = BoolProp("智学网显示顶部报告查询栏与二维码"),
                    ["zhixueShowPageFooter"] = BoolProp("智学网显示底部页码与识别方块"),
                    ["zhixueSplitSingleAndMultipleChoice"] = BoolProp("智学网拆分单多选"),
                    ["zhixueSyncExamIdGridToHomework"] = BoolProp("同步到辑册时记录准考证号填涂区"),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 true）"),
                }, required: []),
                (args, token) => TeachCraftMcpPaperCraftSync.RunUpdateSettingsAsync(env, args, token)),

            new(
                "papercraft_inspect_preview",
                "切换「成卷 · PaperCraft」预览视图（StudentPaper / TeacherAnswers / AnswerCard）与页码，并在内存中直接返回 PNG 图像块供视觉检查（零临时文件落盘）；也可传 filePath 离线渲染预览。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["filePath"] = StringProp("可选，离线预览本机 .docx/.pdf 路径（省略时查看运行中的成卷窗口）"),
                    ["previewKind"] = StringEnumProp("预览视图", ["StudentPaper", "TeacherAnswers", "AnswerCard"]),
                    ["answerCardStyle"] = StringEnumProp("可选，同时切换答题卡样式", Enum.GetNames<ExamAnswerCardStyle>()),
                    ["pageNumber"] = IntProp("1 基页码（默认当前页或第 1 页）", 1, 200),
                    ["maxEdge"] = IntProp("返回 PNG 长边像素上限（300–2800，默认 1600）", 300, 2800),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 false）"),
                }, required: []),
                (args, token) => TeachCraftMcpPaperCraftSync.RunInspectPreviewAsync(env, args, token)),

            new(
                "papercraft_export_or_sync",
                "一键导出「成卷 · PaperCraft」排版成品（PDF/Word/教师答案卷/配套答题卡/拼版）到 outputDirectory、同步到「辑册 · 布置作业」（sync_homework），或撤销最近一步修改（undo）。传 filePath 可在无窗口时离线导出或同步。",
                Schema(new Dictionary<string, JsonObject>
                {
                    ["action"] = StringEnumProp("执行动作", ["export", "sync_homework", "undo"]),
                    ["outputDirectory"] = StringProp("action=export 时的输出文件夹完整路径"),
                    ["asAnswerCardMode"] = BoolProp("action=sync_homework 时是否采用答题卡判卡模式"),
                    ["filePath"] = StringProp("可选，离线处理本机 .docx/.pdf 路径"),
                    ["paperSize"] = StringEnumProp("离线模式可选纸张规格", Enum.GetNames<ExamPaperSize>()),
                    ["answerCardStyle"] = StringEnumProp("离线模式可选答题卡样式（默认 Zhixuewang）", Enum.GetNames<ExamAnswerCardStyle>()),
                    ["pdfDpi"] = IntProp("离线模式可选 PDF DPI（默认 600）", 150, 1200),
                    ["zhixueLayout"] = StringEnumProp("离线模式可选智学网栏数", Enum.GetNames<ZhixueCardLayout>()),
                    ["zhixueExamIdDigits"] = IntProp("离线模式可选考号位数（4–12）", 4, 12),
                    ["mainTitle"] = StringProp("离线模式可选覆盖主标题"),
                    ["bringToFront"] = BoolProp("是否置前成卷窗口（默认 true）"),
                }, required: ["action"]),
                (args, token) => TeachCraftMcpPaperCraftSync.RunExportOrSyncAsync(env, args, token)),
        ];

        return definitions.Select(tracker.WrapTool).ToArray();
    }

    // ----------------------------- 工具实现 -----------------------------

    private static McpToolCallResult RunOverview(TeachCraftMcpEnvironment env)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        var scanPrefs = new ScanTaskPreferencesStore(env.ScanPreferencesPath).Load().Normalized();

        var batchSnapshots = SafeListSnapshots(batchStore);
        var templates = SafeListTemplates(templateStore);
        var waitingFiles = EnumerateInboxFiles(scanPrefs.InboxFolder);

        return McpToolCallResult.Json(new
        {
            product = "知微 · TeachCraft",
            version = TeachCraftMcpEnvironment.ServerVersion,
            operatingSystem = Environment.OSVersion.ToString(),
            batchesDirectory = batchStore.RootDirectory,
            savedBatchCount = batchSnapshots.Count,
            templatesDirectory = templateStore.RootDirectory,
            gradingTemplateCount = templates.Count,
            scanInboxDirectory = scanPrefs.InboxFolder,
            scanInboxExists = Directory.Exists(scanPrefs.InboxFolder),
            scanInboxWaitingCount = waitingFiles.Count,
        });
    }

    private static McpToolCallResult RunListBatches(TeachCraftMcpEnvironment env, JsonObject args)
    {
        var stateFilter = GetString(args, "state") ?? "all";
        if (!string.Equals(stateFilter, "all", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(stateFilter, "Editing", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(stateFilter, "Committed", StringComparison.OrdinalIgnoreCase))
        {
            return McpToolCallResult.Fail("参数 state 只能是 all、Editing 或 Committed。");
        }

        var limit = Math.Clamp(GetInt(args, "limit") ?? 20, 1, 100);
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        var snapshots = SafeListSnapshots(batchStore);

        var items = new List<object>();
        var skippedCount = 0;

        foreach (var snapshot in snapshots)
        {
            HomeworkBatch batch;
            try
            {
                batch = HomeworkBatch.Restore(snapshot);
            }
            catch (HomeworkException)
            {
                skippedCount++;
                continue;
            }

            if (!string.Equals(stateFilter, "all", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(batch.State.ToString(), stateFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var breakdown = GradingStatistics.ForBatch(batch);
            var matchedPages = batch.Pages.Count(p => p.StudentId is not null);
            var gradedPages = batch.Pages.Count(p => p.Grading is { Count: > 0 });
            var pendingAiSuggestions = batch.Pages.Count(p => p.MatchSuggestion is { NeedsConfirmation: true });

            items.Add(new
            {
                id = batch.Id,
                name = batch.Name,
                state = batch.State.ToString(),
                updatedAt = batch.UpdatedAt,
                expectedPagesPerStudent = batch.ExpectedPagesPerStudent,
                pageCount = batch.Pages.Count,
                matchedPageCount = matchedPages,
                unmatchedPageCount = batch.UnmatchedCount,
                pendingAiSuggestionCount = pendingAiSuggestions,
                studentCount = batch.Students.Count,
                classNames = batch.Classes.Select(c => c.Name).ToArray(),
                gradedPageCount = gradedPages,
                accuracyText = breakdown.AccuracyText,
                manualReviewCount = breakdown.ManualReviewCount,
                hasFillInRegion = batch.FillInRegion is not null,
                hasMatchRegion = batch.MatchRegion is not null,
            });

            if (items.Count >= limit) break;
        }

        return McpToolCallResult.Json(new
        {
            totalSaved = snapshots.Count,
            returned = items.Count,
            skippedBroken = skippedCount,
            batches = items,
        });
    }

    private static McpToolCallResult RunBatchReport(TeachCraftMcpEnvironment env, JsonObject args)
    {
        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        var resolved = ResolveBatch(batchStore, GetString(args, "batchId"), GetString(args, "batchName"));
        if (resolved is null)
            return McpToolCallResult.Fail("找不到指定的作业批次（请先确认批次名称或编号，或确认本机已有保存的作业归档）。");

        var batch = resolved;
        var includeStudentNames = GetBool(args, "includeStudentNames") ?? true;
        var includeQuestionBreakdown = GetBool(args, "includeQuestionBreakdown") ?? true;

        var templateStore = new FileGradingTemplateStore(env.TemplatesDirectory);
        var template = ResolveTemplate(templateStore, batch, GetString(args, "templateId"));

        var overall = GradingStatistics.ForBatch(batch);
        var rows = ClassProgressIndex.Build(batch, template);

        var missingStudents = rows
            .Where(r => r.PageCount == 0)
            .Select((r, idx) => new
            {
                className = r.ClassName,
                number = includeStudentNames ? r.Number : string.Empty,
                name = includeStudentNames ? r.StudentName : $"缺交学生{idx + 1}",
                expectedPages = r.ExpectedPages,
            })
            .ToArray();

        var incompleteStudents = rows
            .Where(r => r.PageCount > 0 && r.PageCount < r.ExpectedPages)
            .Select((r, idx) => new
            {
                className = r.ClassName,
                number = includeStudentNames ? r.Number : string.Empty,
                name = includeStudentNames ? r.StudentName : $"未齐学生{idx + 1}",
                submittedPages = r.PageCount,
                expectedPages = r.ExpectedPages,
                missingPages = r.ExpectedPages - r.PageCount,
            })
            .ToArray();

        var completeStudentCount = rows.Count(r => r.PageCount >= r.ExpectedPages);

        var studentById = batch.Students.ToDictionary(s => s.Id);
        var unconfirmedAiMatchPages = batch.Pages
            .Where(p => p.MatchSuggestion is { NeedsConfirmation: true })
            .OrderBy(p => p.Index)
            .Select(p => new
            {
                pageLabel = p.UnknownLabel,
                index = p.Index + 1,
                suggestedStudent = includeStudentNames && p.StudentId is { } sid && studentById.TryGetValue(sid, out var st)
                    ? st.Name
                    : (p.StudentId.HasValue ? "(已隐藏姓名)" : string.Empty),
                reason = p.MatchSuggestion?.Reason ?? string.Empty,
            })
            .ToArray();

        var questionBreakdown = includeQuestionBreakdown
            ? BuildQuestionBreakdown(batch, template)
            : Array.Empty<object>();

        var studentSummaries = rows
            .Select((r, idx) =>
            {
                var stBreakdown = GradingStatistics.ForStudent(batch, r.StudentId, template);
                return new
                {
                    className = r.ClassName,
                    number = includeStudentNames ? r.Number : string.Empty,
                    name = includeStudentNames ? r.StudentName : $"学生{idx + 1}",
                    pageCount = r.PageCount,
                    expectedPages = r.ExpectedPages,
                    gradedCount = r.GradedCount,
                    totalCount = r.TotalCount,
                    correctCount = stBreakdown.Correct,
                    partialCount = stBreakdown.Partial,
                    incorrectCount = stBreakdown.Incorrect,
                    manualReviewCount = stBreakdown.ManualReviewCount,
                    accuracyText = stBreakdown.AccuracyText,
                    scoreText = stBreakdown.HasScore ? $"{stBreakdown.CorrectScore:0.##}/{stBreakdown.TotalScore:0.##}" : string.Empty,
                };
            })
            .ToArray();

        return McpToolCallResult.Json(new
        {
            batch = new
            {
                id = batch.Id,
                name = batch.Name,
                state = batch.State.ToString(),
                updatedAt = batch.UpdatedAt,
                pageCount = batch.Pages.Count,
                matchedPageCount = batch.Pages.Count(p => p.StudentId is not null),
                unmatchedPageCount = batch.UnmatchedCount,
                expectedPagesPerStudent = batch.ExpectedPagesPerStudent,
                studentCount = batch.Students.Count,
                templateName = template?.Name ?? string.Empty,
                warnings = batch.Warnings,
            },
            gradingSummary = new
            {
                gradedCount = overall.Total,
                correct = overall.Correct,
                partial = overall.Partial,
                incorrect = overall.Incorrect,
                blank = overall.Blank,
                unreadable = overall.Unreadable,
                manualReviewCount = overall.ManualReviewCount,
                accuracyText = overall.AccuracyText,
                hasScore = overall.HasScore,
                correctScore = overall.CorrectScore,
                totalScore = overall.TotalScore,
            },
            submissionSummary = new
            {
                completeStudentCount,
                incompleteStudentCount = incompleteStudents.Length,
                missingStudentCount = missingStudents.Length,
                missingStudents,
                incompleteStudents,
            },
            unconfirmedAiMatchPages,
            questionBreakdown,
            students = studentSummaries,
        });
    }

    private static McpToolCallResult RunScanInboxStatus(TeachCraftMcpEnvironment env)
    {
        var prefs = new ScanTaskPreferencesStore(env.ScanPreferencesPath).Load().Normalized();
        var waiting = EnumerateInboxFiles(prefs.InboxFolder);

        return McpToolCallResult.Json(new
        {
            inboxDirectory = prefs.InboxFolder,
            exists = Directory.Exists(prefs.InboxFolder),
            importToCurrentBatch = prefs.ImportToCurrent,
            preferredDpi = prefs.ResolutionDpi,
            preferredColorMode = prefs.ColorMode.ToString(),
            waitingFileCount = waiting.Count,
            waitingFiles = waiting,
        });
    }

    private static McpToolCallResult RunDeliverToScanInbox(TeachCraftMcpEnvironment env, JsonObject args)
    {
        var filePaths = GetStringArray(args, "filePaths");
        if (filePaths.Count == 0)
            return McpToolCallResult.Fail("请提供至少一个要投递的作业图片或 PDF 文件路径（filePaths）。");

        var prefs = new ScanTaskPreferencesStore(env.ScanPreferencesPath).Load().Normalized();
        var rawInbox = GetString(args, "inboxDirectory");
        var inboxDir = Path.GetFullPath(string.IsNullOrWhiteSpace(rawInbox) ? prefs.InboxFolder : rawInbox);
        Directory.CreateDirectory(inboxDir);

        var delivered = new List<object>();
        var skipped = new List<object>();

        foreach (var rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string sourceFull;
            try
            {
                sourceFull = Path.GetFullPath(rawPath);
            }
            catch (Exception ex)
            {
                skipped.Add(new { source = rawPath, reason = ErrorText.Describe(ex, "解析源路径") });
                continue;
            }

            if (!File.Exists(sourceFull))
            {
                skipped.Add(new { source = sourceFull, reason = "找不到源文件。" });
                continue;
            }

            if (ScanFileClassifier.IsTemporary(sourceFull) || !ScanFileClassifier.IsSupported(sourceFull))
            {
                skipped.Add(new { source = sourceFull, reason = "仅支持投递 png / jpg / jpeg / bmp / pdf 正式文件。" });
                continue;
            }

            var targetName = Path.GetFileName(sourceFull);
            var candidateDest = Path.GetFullPath(Path.Combine(inboxDir, targetName));
            if (string.Equals(sourceFull, candidateDest, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(new { source = sourceFull, reason = "该文件已在扫描收件箱内。" });
                continue;
            }

            var finalDest = UniqueDestinationPath(inboxDir, targetName);
            var tmpDest = finalDest + ".tmp";
            try
            {
                File.Copy(sourceFull, tmpDest, overwrite: true);
                File.Move(tmpDest, finalDest, overwrite: false);
                delivered.Add(new
                {
                    source = sourceFull,
                    destination = finalDest,
                    kind = ScanFileClassifier.KindOf(sourceFull).ToString(),
                });
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmpDest)) File.Delete(tmpDest); }
                catch { /* 清理临时文件失败不影响返回错误说明 */ }
                skipped.Add(new { source = sourceFull, reason = ErrorText.Describe(ex, "投递文件到收件箱") });
            }
        }

        if (delivered.Count == 0 && skipped.Count > 0)
        {
            return new McpToolCallResult(
                JsonSerializer.Serialize(new
                {
                    inboxDirectory = inboxDir,
                    deliveredCount = 0,
                    skippedCount = skipped.Count,
                    skipped,
                }, McpStdioServer.PrettyOptions),
                IsError: true);
        }

        return McpToolCallResult.Json(new
        {
            inboxDirectory = inboxDir,
            deliveredCount = delivered.Count,
            skippedCount = skipped.Count,
            delivered,
            skipped,
        });
    }

    private static McpToolCallResult RunCreateFillInSheet(JsonObject args)
    {
        var rawOutput = GetString(args, "outputPath");
        var columns = GetInt(args, "columns") ?? 0;
        if (string.IsNullOrWhiteSpace(rawOutput))
            return McpToolCallResult.Fail("请提供输出文件路径（outputPath）。");
        if (columns < FillInOptions.MinColumns || columns > FillInOptions.MaxColumns)
            return McpToolCallResult.Fail($"填涂列数必须在 {FillInOptions.MinColumns}–{FillInOptions.MaxColumns} 之间。");

        var title = GetString(args, "title");
        if (string.IsNullOrWhiteSpace(title)) title = "学号填涂答题卡";
        var className = GetString(args, "className");
        var overwrite = GetBool(args, "overwrite") ?? false;

        var format = (GetString(args, "format") ?? string.Empty).Trim().ToLowerInvariant();
        var fullOutput = Path.GetFullPath(rawOutput);
        if (string.IsNullOrEmpty(format))
            format = string.Equals(Path.GetExtension(fullOutput), ".png", StringComparison.OrdinalIgnoreCase)
                ? "png"
                : "pdf";

        if (format != "pdf" && format != "png")
            return McpToolCallResult.Fail("输出格式仅支持 pdf 或 png。");

        var expectedExt = "." + format;
        if (!string.Equals(Path.GetExtension(fullOutput), expectedExt, StringComparison.OrdinalIgnoreCase))
            fullOutput += expectedExt;

        if (!overwrite && File.Exists(fullOutput))
            return McpToolCallResult.Fail($"目标文件已存在：{Path.GetFileName(fullOutput)}（如需覆盖请显式设置 overwrite=true）。");

        var options = new FillInTemplateOptions(title.Trim(), string.IsNullOrWhiteSpace(className) ? null : className.Trim(), columns);
        byte[] bytes = format == "png"
            ? FillInTemplateRenderer.RenderPng(options)
            : FillInTemplateRenderer.RenderPdf(options);

        var parent = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var tmpPath = fullOutput + ".tmp";
        try
        {
            File.WriteAllBytes(tmpPath, bytes);
            File.Move(tmpPath, fullOutput, overwrite);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }

        var pageWidth = (int)Math.Round(210d / 25.4 * options.Dpi);
        var pageHeight = (int)Math.Round(297d / 25.4 * options.Dpi);
        return McpToolCallResult.Json(new
        {
            outputPath = fullOutput,
            format,
            columns,
            title = options.Title,
            className = options.ClassName ?? string.Empty,
            pixelWidth = pageWidth,
            pixelHeight = pageHeight,
            dpi = options.Dpi,
            bytesWritten = bytes.LongLength,
        });
    }

    private static McpToolCallResult RunExportBatch(
        TeachCraftMcpEnvironment env, JsonObject args, CancellationToken cancellationToken)
    {
        var rawOutDir = GetString(args, "outputDirectory");
        if (string.IsNullOrWhiteSpace(rawOutDir))
            return McpToolCallResult.Fail("请提供导出目标文件夹路径（outputDirectory）。");

        var modeText = GetString(args, "mode") ?? nameof(HomeworkExportMode.ArchiveWithIndex);
        if (int.TryParse(modeText, out _) ||
            !Enum.TryParse<HomeworkExportMode>(modeText, ignoreCase: true, out var mode) ||
            !Enum.IsDefined(mode))
        {
            return McpToolCallResult.Fail("未知的导出形态，请从 RenameArchive / MergePdf / ArchiveWithIndex / CopyToFolders / GradedArchive / MarksOnly 中选择。");
        }

        var batchStore = new FileHomeworkBatchStore(env.BatchesDirectory);
        var batch = ResolveBatch(batchStore, GetString(args, "batchId"), GetString(args, "batchName"));
        if (batch is null)
            return McpToolCallResult.Fail("找不到要导出的作业批次，请确认批次名称或编号。");

        var overwriteExisting = GetBool(args, "overwriteExisting") ?? false;
        var outDir = Path.GetFullPath(rawOutDir);
        var options = new HomeworkExportOptions(outDir, mode, overwriteExisting);
        var plan = HomeworkExportPlanner.Build(batch, options, new PhysicalFileProbe());
        var result = HomeworkExporter.Execute(batch, options, plan, cancellationToken: cancellationToken);

        return McpToolCallResult.Json(new
        {
            batchId = batch.Id,
            batchName = batch.Name,
            outputDirectory = outDir,
            mode = mode.ToString(),
            filesWritten = result.FilesWritten,
            studentsWritten = result.StudentsWritten,
            indexPath = result.IndexPath ?? string.Empty,
            warnings = result.Warnings,
        });
    }

    private static McpToolCallResult RunTool(JsonObject args, CancellationToken cancellationToken)
    {
        var kindText = GetString(args, "kind");
        if (string.IsNullOrWhiteSpace(kindText) ||
            int.TryParse(kindText, out _) ||
            !Enum.TryParse<ToolKind>(kindText, ignoreCase: true, out var kind) ||
            !Enum.IsDefined(kind))
        {
            return McpToolCallResult.Fail("未知的工具类型（kind）。请查看工具说明枚举值。");
        }

        var inputs = GetStringArray(args, "inputs");
        var output = GetString(args, "output") ?? string.Empty;

        var watermarkPosText = GetString(args, "watermarkPosition") ?? nameof(WatermarkPosition.BottomRight);
        if (int.TryParse(watermarkPosText, out _) ||
            !Enum.TryParse<WatermarkPosition>(watermarkPosText, ignoreCase: true, out var watermarkPos) ||
            !Enum.IsDefined(watermarkPos))
        {
            return McpToolCallResult.Fail("无效的 watermarkPosition 参数。");
        }

        var request = new ToolRequest
        {
            Kind = kind,
            Inputs = inputs.Select(Path.GetFullPath).ToList(),
            Output = string.IsNullOrWhiteSpace(output) ? string.Empty : Path.GetFullPath(output),
            Format = GetString(args, "format"),
            Width = GetInt(args, "width"),
            Height = GetInt(args, "height"),
            Percent = GetDouble(args, "percent"),
            KeepAspect = GetBool(args, "keepAspect") ?? true,
            Quality = GetInt(args, "quality") ?? 85,
            MaxEdge = GetInt(args, "maxEdge"),
            WatermarkText = GetString(args, "watermarkText"),
            WatermarkPosition = watermarkPos,
            WatermarkOpacity = GetDouble(args, "watermarkOpacity") ?? 0.8d,
            WatermarkScale = GetDouble(args, "watermarkScale") ?? 1.0d,
            PageRange = GetString(args, "pageRange"),
            KeepLayout = GetBool(args, "keepLayout") ?? false,
            Dpi = GetInt(args, "dpi") ?? 150,
            LayoutMode = GetString(args, "layoutMode") ?? "two-up",
            ExamPaperDpi = GetInt(args, "examPaperDpi") ?? 600,
            CertificateWorksheet = GetString(args, "certificateWorksheet"),
            CertificateHeaderRow = GetInt(args, "certificateHeaderRow") ?? 1,
            CertificateNameColumn = GetInt(args, "certificateNameColumn") ?? -1,
            CertificateAwardColumn = GetInt(args, "certificateAwardColumn") ?? -1,
        };

        var summary = ToolDispatcher.Run(request, progress: null, cancellationToken);
        return McpToolCallResult.Json(new
        {
            kind = kind.ToString(),
            output = request.Output,
            summary,
        });
    }

    // ----------------------------- 内部辅助与 Schema 构建 -----------------------------

    private static IReadOnlyList<HomeworkBatchSnapshot> SafeListSnapshots(FileHomeworkBatchStore store)
    {
        try { return store.List(); }
        catch { return Array.Empty<HomeworkBatchSnapshot>(); }
    }

    internal static IReadOnlyList<GradingTemplate> SafeListTemplates(FileGradingTemplateStore store)
    {
        try { return store.List(); }
        catch { return Array.Empty<GradingTemplate>(); }
    }

    internal static HomeworkBatch? ResolveBatch(FileHomeworkBatchStore store, string? batchIdText, string? batchName)
    {
        if (!string.IsNullOrWhiteSpace(batchIdText))
        {
            if (!Guid.TryParse(batchIdText.Trim(), out var id))
                throw new HomeworkException("批次编号格式不是有效的 GUID。");
            var loaded = store.Load(id);
            return loaded is null ? null : HomeworkBatch.Restore(loaded);
        }

        var snapshots = SafeListSnapshots(store);
        if (string.IsNullOrWhiteSpace(batchName))
        {
            foreach (var s in snapshots)
            {
                try { return HomeworkBatch.Restore(s); }
                catch (HomeworkException) { }
            }
            return null;
        }

        var query = batchName.Trim();
        var batches = new List<HomeworkBatch>();
        foreach (var s in snapshots)
        {
            try { batches.Add(HomeworkBatch.Restore(s)); }
            catch (HomeworkException) { }
        }

        return batches.FirstOrDefault(b => string.Equals(b.Name, query, StringComparison.OrdinalIgnoreCase))
            ?? batches.FirstOrDefault(b => b.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    internal static GradingTemplate? ResolveTemplate(
        FileGradingTemplateStore store, HomeworkBatch batch, string? templateIdText)
    {
        if (!string.IsNullOrWhiteSpace(templateIdText))
        {
            if (!Guid.TryParse(templateIdText.Trim(), out var id))
                throw new HomeworkException("布置作业编号（templateId）格式不是有效的 GUID。");
            return store.Load(id);
        }

        var templates = SafeListTemplates(store);
        if (templates.Count == 0) return null;

        var gradedQuestionIds = batch.Pages
            .Where(p => p.Grading is { Count: > 0 })
            .SelectMany(p => p.Grading!.Keys)
            .ToHashSet(StringComparer.Ordinal);
        if (gradedQuestionIds.Count == 0) return null;

        return templates
            .Select(t => (Template: t, Overlap: t.Questions.Count(q => gradedQuestionIds.Contains(q.Id))))
            .Where(x => x.Overlap > 0)
            .OrderByDescending(x => x.Overlap)
            .ThenBy(x => Math.Abs(x.Template.Questions.Count - gradedQuestionIds.Count))
            .Select(x => x.Template)
            .FirstOrDefault();
    }

    private static object[] BuildQuestionBreakdown(HomeworkBatch batch, GradingTemplate? template)
    {
        var labels = template?.Questions.ToDictionary(q => q.Id, q => q.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        var stats = new Dictionary<string, (int Graded, int Correct, int Partial, int Incorrect, int Blank, int Unreadable, int ManualReview)>(
            StringComparer.Ordinal);

        foreach (var page in batch.Pages)
        {
            if (page.StudentId is null || page.Grading is null) continue;
            foreach (var (qid, res) in page.Grading)
            {
                var cur = stats.GetValueOrDefault(qid);
                stats[qid] = (
                    cur.Graded + 1,
                    cur.Correct + (res.Verdict == GradingVerdict.Correct ? 1 : 0),
                    cur.Partial + (res.Verdict == GradingVerdict.Partial ? 1 : 0),
                    cur.Incorrect + (res.Verdict == GradingVerdict.Incorrect ? 1 : 0),
                    cur.Blank + (res.Verdict == GradingVerdict.Blank ? 1 : 0),
                    cur.Unreadable + (res.Verdict == GradingVerdict.Unreadable ? 1 : 0),
                    cur.ManualReview + (res.NeedsManualReview ? 1 : 0));
            }
        }

        return stats
            .OrderBy(kv => kv.Key, GradingStatistics.QuestionIdComparer)
            .Select(kv => new
            {
                questionId = kv.Key,
                label = labels.TryGetValue(kv.Key, out var lbl) && !string.IsNullOrWhiteSpace(lbl)
                    ? lbl
                    : $"第 {kv.Key} 题",
                gradedCount = kv.Value.Graded,
                correctCount = kv.Value.Correct,
                partialCount = kv.Value.Partial,
                incorrectCount = kv.Value.Incorrect,
                blankCount = kv.Value.Blank,
                unreadableCount = kv.Value.Unreadable,
                manualReviewCount = kv.Value.ManualReview,
                accuracyPercent = kv.Value.Graded == 0
                    ? 0
                    : (int)Math.Round(kv.Value.Correct * 100d / kv.Value.Graded),
            })
            .ToArray<object>();
    }

    private static IReadOnlyList<object> EnumerateInboxFiles(string inboxDir)
    {
        if (string.IsNullOrWhiteSpace(inboxDir) || !Directory.Exists(inboxDir))
            return Array.Empty<object>();

        try
        {
            return Directory.EnumerateFiles(inboxDir)
                .Where(p => !ScanFileClassifier.IsTemporary(p) && ScanFileClassifier.IsSupported(p))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(p =>
                {
                    var info = new FileInfo(p);
                    return (object)new
                    {
                        fileName = info.Name,
                        fullPath = info.FullName,
                        kind = ScanFileClassifier.KindOf(p).ToString(),
                        sizeBytes = info.Length,
                        lastWriteTimeLocal = info.LastWriteTime,
                    };
                })
                .ToList();
        }
        catch
        {
            return Array.Empty<object>();
        }
    }

    private static string UniqueDestinationPath(string directory, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = Path.Combine(directory, fileName);
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(directory, $"{stem}_{i}{ext}");
        return candidate;
    }

    private sealed class PhysicalFileProbe : IFileProbe
    {
        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
    }

    internal static string? GetString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    internal static int? GetInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        return node is JsonValue v && v.TryGetValue<int>(out var val) ? val : null;
    }

    internal static double? GetDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return null;
    }

    internal static bool? GetBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        return node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    }

    internal static List<string> GetStringArray(JsonObject obj, string key)
    {
        var result = new List<string>();
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonArray arr) return result;
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                result.Add(s);
        }
        return result;
    }

    private static JsonObject Schema(Dictionary<string, JsonObject> properties, string[] required)
    {
        var props = new JsonObject();
        foreach (var (k, v) in properties) props[k] = v;

        var req = new JsonArray();
        foreach (var r in required) req.Add(r);

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = req,
            ["additionalProperties"] = false,
        };
    }

    private static JsonObject StringProp(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description,
    };

    private static JsonObject StringEnumProp(string description, string[] choices)
    {
        var arr = new JsonArray();
        foreach (var c in choices) arr.Add(c);
        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = arr,
        };
    }

    private static JsonObject IntProp(string description, int min, int max) => new()
    {
        ["type"] = "integer",
        ["description"] = description,
        ["minimum"] = min,
        ["maximum"] = max,
    };

    private static JsonObject NumberProp(string description) => new()
    {
        ["type"] = "number",
        ["description"] = description,
    };

    private static JsonObject BoolProp(string description) => new()
    {
        ["type"] = "boolean",
        ["description"] = description,
    };

    private static JsonObject StringArrayProp(string description) => new()
    {
        ["type"] = "array",
        ["description"] = description,
        ["items"] = new JsonObject { ["type"] = "string" },
    };

    private static JsonObject RectProp(string description) => new()
    {
        ["type"] = "object",
        ["description"] = description,
        ["properties"] = new JsonObject
        {
            ["x"] = NumberProp("归一化左坐标 0..1"),
            ["y"] = NumberProp("归一化上坐标 0..1"),
            ["width"] = NumberProp("归一化宽度 0..1"),
            ["height"] = NumberProp("归一化高度 0..1"),
        },
        ["required"] = new JsonArray("x", "y", "width", "height"),
        ["additionalProperties"] = false,
    };

    private static JsonObject ObjectArrayProp(
        string description,
        Dictionary<string, JsonObject> itemProperties,
        string[] required)
    {
        var props = new JsonObject();
        foreach (var (k, v) in itemProperties) props[k] = v;

        var req = new JsonArray();
        foreach (var r in required) req.Add(r);

        return new JsonObject
        {
            ["type"] = "array",
            ["description"] = description,
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = req,
                ["additionalProperties"] = false,
            },
        };
    }
}
