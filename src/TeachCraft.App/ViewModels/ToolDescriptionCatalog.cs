using System;
using System.Collections.Generic;

namespace TeachCraft.App.ViewModels;

/// <summary>
/// 说明文案的唯一来源。工具 ID 与常备应用 key 都是稳定契约
/// （见 .memory/03-功能与工具面板.md），界面只从这里取，避免同一段话
/// 在 XAML 与视图模型里各写一份。纯静态数据，可直接做单元测试。
/// </summary>
public static class ToolDescriptionCatalog
{
    public const string GradeStripKey = "gradestrip";
    public const string SeatGridKey = "seatgrid";
    public const string ClassBlockKey = "classblock";
    public const string GradeWeaveKey = "gradeweave";
    public const string MeetRosterKey = "meetroster";
    public const string HomeworkKey = "homework";
    public const string PaperCraftKey = "papercraft";
    public const string FormLedgerKey = "formledger";
    public const string RetryBookKey = "retrybook";
    public const string SubmitBoardKey = "submitboard";

    public static IReadOnlyList<string> ToolIds { get; } = new[]
    {
        "image-convert",
        "image-resize",
        "image-compress",
        "image-watermark",
        "pdf-word",
        "word-pdf",
        "images-pdf",
        "pdf-images",
        "pdf-merge",
        "pdf-split",
        "roster-compare",
        "excel-class-split",
        "exam-paper-layout",
        "certificate-batch",
    };

    /// <summary>案头常备顺序：分晓 / 归位 / 时序 / 织序 / 竞名 / 辑册 / 成卷 / 制式 / 温题 / 交册。</summary>
    public static IReadOnlyList<string> AppKeys { get; } = new[]
    {
        GradeStripKey,
        SeatGridKey,
        ClassBlockKey,
        GradeWeaveKey,
        MeetRosterKey,
        HomeworkKey,
        PaperCraftKey,
        FormLedgerKey,
        RetryBookKey,
        SubmitBoardKey,
    };

    private static readonly Dictionary<string, ToolDescription> Tools = new(StringComparer.Ordinal)
    {
        ["image-convert"] = new ToolDescription(
            "图片格式转换",
            "把 PNG、JPG、WebP 互相转一遍。手机拍的竖图按 EXIF 方向摆正；透明背景转 JPG 时先铺白底，不会压出一块黑。",
            new[] { "三格式互转", "EXIF 摆正", "白底兜底", "画质可调" },
            "PNG / JPG / WebP / BMP / GIF",
            "*-转换.png | jpg | webp",
            "本机 SkiaSharp 解码与编码，本机处理",
            new[]
            {
                "格式任选：PNG 无损，JPG / WebP 可调画质 40–100。",
                "透明背景转 JPG 前先画一层白底，透明区不会变成纯黑。",
                "输出名自动加「-转换」，不会顺手覆盖刚导入的原图。",
            }),

        ["image-resize"] = new ToolDescription(
            "图片尺寸调整",
            "按宽高、按百分比或等比缩放，一次把像素尺寸改到位；EXIF 方向照样摆正，竖拍的照片不会躺倒。",
            new[] { "宽高像素", "等比缩放", "百分比", "方向摆正" },
            "任意常见图片（PNG / JPG / WebP / BMP / GIF）",
            "*-缩放.<原扩展名>",
            "本机 SkiaSharp 三次卷积缩放，本机处理",
            new[]
            {
                "只填宽度或高度，另一边按原图比例自动算，不会被拉变形。",
                "填百分比则整图等比缩到指定比例，适合做课件配图。",
                "目标边长超过 40000 像素会直接拒绝，避免内存被吃满。",
            }),

        ["image-compress"] = new ToolDescription(
            "图片压缩",
            "在画质与体积之间找平衡：JPG / WebP 调画质，所有格式都能限制最长边；完成后直接告诉你从多少 KB 压到多少 KB。",
            new[] { "画质 40–100", "最长边限制", "体积对比", "PNG 无损" },
            "PNG / JPG / WebP",
            "*-压缩.<原扩展名>",
            "本机重编码，压缩前后都只在这台电脑上",
            new[]
            {
                "PNG 无损，画质滑块不改画质，体积收益主要来自缩小边长。",
                "JPG / WebP 按画质重新编码，适合把照片压进公众号或课件。",
                "结果栏显示压缩前后体积，一眼看出这次到底省了多少。",
            }),

        ["image-watermark"] = new ToolDescription(
            "图片加水印",
            "给图片压一行文字水印：五个落点、字号与不透明度都可调；深色图自动用白字、浅色图自动用墨字，并加一层反色阴影保证可读。",
            new[] { "五档位置", "自动黑白字", "反色阴影", "字号倍率" },
            "任意常见图片（PNG / JPG / WebP / BMP / GIF）",
            "*-水印.<原扩展名>",
            "本机 SkiaSharp 绘制，水印文字不离开这台电脑",
            new[]
            {
                "字号按图宽的 3.2% 起算，可在 0.4–4 倍之间调整。",
                "先画阴影再画正文，浅底深底都看得清，不糊成一团。",
                "水印文字留空会提示先填内容，不会输出一张白图。",
            }),

        ["pdf-word"] = new ToolDescription(
            "PDF 转 Word",
            "两种转换方式：要改文字选「可编辑文字」，要保版式选「保留版面」。前者按内容顺序抽出段落，后者把每页渲成图片嵌进 DOCX。",
            new[] { "文字可编辑", "版面保真", "DPI 72–300", "分页保留" },
            "PDF（加密文档需先解除密码）",
            "*-转换.docx",
            "本机 PdfPig 提取 / PDFium 渲染，本机处理",
            new[]
            {
                "文字模式逐行抽取正文并保留分页，适合二次编辑。",
                "版面模式每页按 DPI 渲成 PNG，再按 A4 内容区嵌入。",
                "版面模式视觉保真但不可编辑，用来存档或打印更稳。",
            }),

        ["word-pdf"] = new ToolDescription(
            "Word 转 PDF",
            "把 DOCX 排成 A4 PDF：标题层级、加粗斜体下划线、居左居右与表格边框都保留，页脚带页码。",
            new[] { "A4 自动排版", "表格保留", "页脚页码", "无需装 Word" },
            ".docx（Word 文档）",
            "与原文件同名的 .pdf（可另选位置）",
            "本机 QuestPDF 排版，本机处理",
            new[]
            {
                "读段落与表格后按 A4 排版，不依赖本机是否装了 Word。",
                "不渲染内嵌图片、页眉页脚、分栏与浮动对象，长文档先自查。",
                "输出路径与源 DOCX 相同时会被拒绝，原文件始终安全。",
            }),

        ["images-pdf"] = new ToolDescription(
            "图片合成 PDF",
            "多张图片按你排的顺序合成一份 PDF，一页一张；A4 按图片横竖自动切换，长边适配、内容居中。",
            new[] { "顺序可控", "横竖自适应", "A4 居中", "一页一图" },
            "多张图片（可一次多选，也可以追加）",
            "图片合成.pdf",
            "本机 QuestPDF 排版，本机处理",
            new[]
            {
                "列表里每行都能上移、下移、移除，顺序就是最终页序。",
                "横图自动用横向 A4，竖图用纵向 A4，长边贴合页面。",
                "保存时若已存在同名文件，会先问一次是否覆盖。",
            }),

        ["pdf-images"] = new ToolDescription(
            "PDF 转图片",
            "把 PDF 逐页导成 PNG，DPI 可从 72 调到 300；输出到指定文件夹，长文档会在进度条上显示「第 N 页 / 共 M 页」。",
            new[] { "逐页 PNG", "DPI 72–300", "进度可见", "输出到文件夹" },
            "PDF 文档",
            "<输出文件夹>\\*-第N页.png",
            "本机 PDFium 渲染，逐页写盘，本机处理",
            new[]
            {
                "逐页渲染逐页写盘，几十页的扫描件也不会把内存撑爆。",
                "150 DPI 适合课件与截图，300 DPI 适合印刷与投稿。",
                "导出目录可以和 PDF 放在一起，但绝不会写回源 PDF。",
            }),

        ["pdf-merge"] = new ToolDescription(
            "PDF 合并",
            "两份以上的 PDF 按你排的顺序拼成一份；列表顺序就是页序，排错了可以上移下移再合并。",
            new[] { "顺序可调", "至少两份", "原文件不动", "输出保护" },
            "多份 PDF（至少 2 份）",
            "合并结果.pdf",
            "本机 PDFsharp 导入页对象，本机处理",
            new[]
            {
                "少于两份会提示先补齐，不会生成一份空文件。",
                "输出路径不能覆盖任何一份输入，Core 层直接拒绝。",
                "只想留中间几页时，合并后再用「PDF 拆分提取」。",
            }),

        ["roster-compare"] = new ToolDescription(
            "名单核对",
            "把应交名单与已交名单逐行核对，列出未交、重复提交与名单外姓名，并将应交名单重名标为错误。",
            new[] { "两份名单", "精确匹配", "重复计数", "本机核对" },
            "两份 .txt / .xlsx / .xls 名单文件",
            "*-核对报告.txt（UTF-8）",
            "本机逐行比较与写入文本",
            new[]
            {
                "第 1 份是应交名单，第 2 份是已交名单；可用上下箭头调整顺序。",
                "TXT 按行读取，Excel 自动寻找「姓名」列；都去掉首尾空白并将内部连续空白合为一个空格。",
                "报告保留重复行计数；应交名单重名列为错误，已交重名列出次数。",
            }),

        ["excel-class-split"] = new ToolDescription(
            "Excel按班拆表",
            "把 Excel 总表按班级拆成单独的工作簿，导出前先核对工作表、班级列和班级预览。",
            new[] { "一份总表", "班级预览", "每班一份", "本机处理" },
            "一份 .xlsx / .xls 工作簿",
            "在所选文件夹中为每个班级导出一份 .xlsx 文件",
            "在本机预览并按所选班级列分组",
            new[]
            {
                "从一份 Excel 工作簿中选定要拆分的工作表。",
                "有多个可能的班级列时，须选定班级列并核对预览后才能拆分。",
                "按班级分别写入所选输出文件夹，原工作簿不变。",
            }),

        ["exam-paper-layout"] = new ToolDescription(
            "试卷排版",
            "把单页 PDF 试卷重新排成 2 合 1 或小册子版式，可选 300 / 600 / 1200 DPI 最终印刷清晰度。",
            new[] { "2 合 1", "小册子", "比例不变", "原文件不动" },
            "一份 PDF 试卷",
            "排版后的 PDF",
            "本机 PDFium 300 DPI 渲染后排版",
            new[]
            {
                "2 合 1：两页原试卷放在一张横向 A4 上。",
                "小册子：按折页顺序重新排列，页数不足四页时自动补白页。",
                "输出清晰度按最终打印尺寸计算，原页面保持比例并居中；输出不能覆盖原 PDF。",
            }),

        ["certificate-batch"] = new ToolDescription(
            "奖状生成",
            "把一张奖状底图套入获奖名单，生成一人一页的 PDF；工作表和姓名/奖项列均由你明确指定。",
            new[] { "底图加名单", "列映射明确", "位置可调", "批量 PDF" },
            "PNG / JPG / WebP / BMP 底图 + XLSX / XLS 名单",
            "A4 PDF · 每位获奖者一页",
            "本机 SkiaSharp 绘制；预览与导出共用坐标",
            new[]
            {
                "分别选择底图和名单，并明确指定工作表、表头行、姓名列与奖项列，不自动猜列。",
                "姓名与奖项的位置、字号可调；预览和导出共享相同坐标。",
                "按名单逐行生成，重复姓名不会被合并，输出不会覆盖底图或名单。",
            }),

        ["pdf-split"] = new ToolDescription(
            "PDF 拆分提取",
            "填一段页码范围就能抽出想要的那几页，写成 1-3,5 就够；留空表示整份原样另存一份。",
            new[] { "页码范围", "中英文逗号", "越界即报错", "原文件不动" },
            "PDF 文档",
            "*-提取.pdf",
            "本机 PDFsharp 复制页对象，本机处理",
            new[]
            {
                "支持 1-3,5 与 1–3、1~3 等写法，中英文逗号都能识别。",
                "页码超出总页数会明确报错，不会静默截成半份文件。",
                "输出路径与源 PDF 相同时拒绝写入，原文件全程只读。",
            }),
    };

    private static readonly Dictionary<string, ToolDescription> Apps = new(StringComparer.Ordinal)
    {
        [GradeStripKey] = new ToolDescription(
            "分晓",
            "一位老师从智学网导出总表，到手里攥着一叠裁好的成绩条，中间只隔着一次拖放。多场考试按顺序排好，进退步、学科诊断与学生画像一并计算。",
            new[] { "成绩条导出", "多考对比", "学科诊断", "学生画像" },
            ".xlsx / .xlsm / .xls（成绩总表与智学网分析报表）",
            "A4 横向成绩条 .xlsx",
            "本机处理",
            new[]
            {
                "多场考试按时间排序，任选一场作基准算进退步。",
                "学科诊断：得分率、分段分布与教学建议。",
                "学生画像：单科对照、班级位置、历次走势。",
            }),

        [SeatGridKey] = new ToolDescription(
            "归位",
            "导入班级名单，自动识别姓名、性别、身高与视力；可锁定座位、设互斥与结对，支持过道门窗、考场模式与桌贴打印。",
            new[] { "名单自动识别", "八种排法", "考场与桌贴", "教室画布" },
            ".xlsx / .xls / .csv（带表头或不带表头的名单都认）",
            "PNG / A4 PDF / Excel 座位表 + 考场桌贴 + 配置 .xlsx",
            "本机 SkiaSharp + QuestPDF，本机处理",
            new[]
            {
                "排法：名单顺序、男女交替、随机、按身高、按视力、同性同桌、成绩均衡、成绩分层。",
                "可锁定座位、设「绝不相邻」与「必须同桌」，重排时保留，并逐条说明哪条没满足。",
                "考场模式排单人桌并导桌贴；可双击座位用拼音找人、全屏投影到教室大屏，或导出 PPTX。",
            }),

        [ClassBlockKey] = new ToolDescription(
            "时序",
            "导入课程总表，自动认出年级、学期、月份与全部班级；选中一个班，就能得到一张可直接打印的课程表。",
            new[] { "只收 xlsx", "班级自动识别", "作息模板", "PNG + PDF" },
            ".xlsx 课程总表（带分工表、午学、课服 / 晚修更好）",
            "PNG 图片 / A4 PDF",
            "本机 ClosedXML 读取 + QuestPDF 排版，本机处理",
            new[]
            {
                "行序由作息模板驱动，内置七 / 八 / 九三套预设可另存。",
                "主课默认只显示学科，勾选后学科加粗、教师排第二行。",
                "课服五天内容一致才合并成一格，不一致就逐日如实显示。",
            }),

        [GradeWeaveKey] = new ToolDescription(
            "织序",
            "时序的上游：先把全年级的课排出来，再交给时序排版。教研、走班、会议先定，剩下的一次排清冲突。",
            new[] { "五步流程", "自动编排", "七类冲突", "Excel / PNG / PDF" },
            "年级工作簿 .xlsx（分工表 / 确认表 / 课程表 / 会议备注）或 .weave.json 工程",
            "总表 / 分工表 / 教师职位表 / 班级课表 / 教师课表 / 冲突页",
            "本机 ClosedXML + QuestPDF，本机处理",
            new[]
            {
                "作息未确认时生成按钮禁用，节次一改就要重新确认。",
                "20 班 / 62 教师 / 694 节正课的真实规模能排满，排不完会如实报告。",
                "每 2 秒自动保存，关窗前再补写一次，不会丢最后几秒的改动。",
            }),

        [MeetRosterKey] = new ToolDescription(
            "竞名",
            "一份秩序册也能整本导进来：名单、日程与分组表一次读齐，选中班级即高亮，还能导出只含该班选手的参赛手册。",
            new[] { "秩序册整本导入", "规则体检", "单班高亮", "导出参赛手册" },
            "班级报名表 .xlsx（可多选）、秩序册 .xlsx，或往届「竞赛日程 / 项目分组表」",
            "按班回写的报名表 + 全部或单班的 Excel / PDF 参赛手册",
            "本机 ClosedXML 读写、SkiaSharp 排版，本机处理",
            new[]
            {
                "秩序册一次读齐名单与赛程，号码布、领队与工作人员都带进来。",
                "赛程勾「仅显示该班选手」只留本班条目，导出时整行加底色。",
                "导出分四页 Excel 或纸墨版式 A4 PDF，跨页自动重复表头。",
            }),

        [HomeworkKey] = new ToolDescription(
            "辑册",
            "把扫描的作业页按学生归档：导入图片或 PDF，或用扫描任务直接接收，逐张匹配，四种导出一次配好。",
            new[] { "扫描任务", "图片与 PDF 拆页", "名单导入或手填", "逐张匹配", "四种导出" },
            "作业照片 JPG / PNG、扫描 PDF；Windows 可直接用 WIA 扫描仪，其他平台监听收件文件夹；班级名单 .xlsx / .xls / .csv，也可手动录入",
            "按学生归档的文件夹、每人一份 PDF，或带 Excel 索引的成品",
            "本机 SkiaSharp / PdfSharp 处理；扫描任务经 WIA 或本机收件文件夹；原始文件只读不改",
            new[]
            {
                "扫描任务：Windows 按驱动能力显示扫描选项，或监听收件文件夹自动导入当前批次 / 新建批次。",
                "导入即拆页，缩略图按文件名自然排序，扫描顺序不对可手动调整。",
                "名单支持 Excel 与粘贴录入，可混多个班级，按班级分文件夹导出。",
                "四种导出：改名归档、每人合并 PDF、归档加索引、仅分文件夹。",
            }),

        [PaperCraftKey] = new ToolDescription(
            "成卷",
            "在浏览器打开学科网登录组卷并下载后，自动清除水印、重排双栏/三栏密封线考卷、生成答题卡并一键同步到「辑册 · 布置作业」。",
            new[] { "学科网衔接", "B4/A3 多栏密封线", "题答分离 Word/PDF", "配套答题卡", "直通辑册批改" },
            "学科网 / 组卷网下载的 .docx / .pdf 试卷（或手动监听浏览器下载目录）",
            "精排考卷 PDF & Word + 教师答案解析卷 + 配套 A4 答题卡 + 2 合 1 / 小册子 PDF",
            "外部组卷页面由老师本人在系统浏览器打开操作；文档解析、排版、Word/PDF 导出与答题卡生成在本机处理",
            new[]
            {
                "一键打开学科网组卷网，老师自行登录选题下载；也可开启下载目录监听自动接管新下载试卷。",
                "自动剥离页眉水印与随题答案解析，支持 A4 单双栏、B4 横版双栏、A3 三栏、16K 与左侧装订密封线、总分表。",
                "支持生成配套 A4 答题卡（含精确判卡框）并一键写入「辑册 · 布置作业」，形成出卷到 AI 批改闭环。",
            }),

        [FormLedgerKey] = new ToolDescription(
            "制式",
            "花名册、作业登记、值日表这些每学期都要从空白工作簿重画一遍的表，选一张模板、套上班级名单，几分钟得到一张能直接打印、也能继续用 Excel 改的成品。",
            new[] { "20 张模板", "名单多表复用", "表头可调", "xlsx 与 PDF" },
            "内置模板 + 班级名单（.xlsx / .xls / .csv，带不带表头都认；也可以粘贴录入）",
            ".xlsx（继续用 Excel 维护）与 A4 PDF（多页重复表头）",
            "本机 ClosedXML 读写、SkiaSharp 排版，本机处理",
            new[]
            {
                "20 张模板：花名册、作业登记、成绩登记、课堂表现、出勤登记、阅读记录、值日与轮值、请假与家校联系。",
                "一份名单供所有模板共用；日期列按起始日期自动铺开，可设间隔与跳过周末。",
                "宽表打印按列拆页，每组重复序号与姓名列；成品导出后由你自己在 Excel 里维护。",
            }),

        [RetryBookKey] = new ToolDescription(
            "温题",
            "把作业和试卷里错的题圈下来，按学生或知识点归堆，一键拼成错题重练卷并排出答题卡。",
            new[] { "圈选采集", "错题本归堆", "重练卷导出", "答题卡" },
            "辑册归档批次 + 本机图片 / PDF；名单来自本机名单库",
            "错题本 xlsx 清单、重练卷 A4 PDF 与可选 1:1 答题卡 PDF",
            "本机 SkiaSharp 裁图与成卷排版，本机处理",
            new[]
            {
                "从辑册批次页面或本机图片 / PDF 上拖拽框选错题区域，自动裁图入本。",
                "按知识点、学生或搜索归堆错题，标记已掌握，导出错题清单 xlsx。",
                "勾选错题生成重练卷，复用成卷排版引擎输出 PDF 与按题序答题卡。",
            }),

        [SubmitBoardKey] = new ToolDescription(
            "交册",
            "集中查看各科作业提交情况（已交 / 待登记 / 未交），复用归位（SeatGrid）卡片与检查面板布局，支持从官方 SECTL 云、局域网直连或 JSON 快照同步，并导出 6 列 Excel 清单。",
            new[] { "提交网格", "三态筛选", "云/局域网联动", "导出 xlsx" },
            "官方 SECTL 云作业板快照、局域网只读教室端或本地 JSON 快照",
            "6 列 Excel 工作簿（班级 / 日期 / 科目 / 姓名 / 状态 / 登记时间）",
            "复用归位 UI 控件，本机处理；云与局域网仅在主动开启并操作时连接",
            new[]
            {
                "按已交 / 待登记 / 未交三态着色展示学生卡片，支持科目切换、检索与未交优先排序。",
                "支持轻点卡片切换状态，可回传官方 SECTL 云或导出 6 列 xlsx。",
                "与「设置 → 集控与设备」共享教室端联动状态，局域网配对码仅放请求头。",
            }),
    };

    /// <summary>按工具 ID 取说明；ID 不存在时返回 null（界面隐藏说明区，不崩）。</summary>
    public static ToolDescription? ForTool(string? toolId) =>
        toolId is not null && Tools.TryGetValue(toolId, out var description) ? description : null;

    /// <summary>按常备应用 key 取说明；key 不存在时返回 null。</summary>
    public static ToolDescription? ForApp(string? appKey) =>
        appKey is not null && Apps.TryGetValue(appKey, out var description) ? description : null;
}
