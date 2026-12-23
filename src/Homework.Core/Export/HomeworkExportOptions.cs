namespace Homework.Core.Export;

/// <summary>作业导出的六种形态。</summary>
public enum HomeworkExportMode
{
    /// <summary>按「班级/班级_学号_姓名_第N页.ext」逐页重命名归档。</summary>
    RenameArchive,
    /// <summary>每名学生已匹配的页合并成一份 PDF。</summary>
    MergePdf,
    /// <summary>逐页重命名归档，并额外产出一份索引工作簿。</summary>
    ArchiveWithIndex,
    /// <summary>按「班级/学生/原文件名」复制到文件夹。</summary>
    CopyToFolders,
    /// <summary>每页一张 PNG：已批改的页画上批改标记，未批改的页原样输出。</summary>
    GradedArchive,
    /// <summary>每页一张透明底 PNG：只画批改标记，不含页面、题目与背景。</summary>
    MarksOnly,
    /// <summary>全部页严格按原始扫描顺序（page.Index）合并成一份 PDF，未匹配与未批改页保留原位不跳过。</summary>
    ScanOrderPdf,
}

/// <summary>导出选项。覆盖开关只影响「目标已存在」这一类冲突，对导入来源永远无效。</summary>
public sealed record HomeworkExportOptions(
    string OutputDirectory,
    HomeworkExportMode Mode,
    bool OverwriteExisting = false,
    Homework.Core.Grading.GradingMarkStyle? MarkStyle = null,
    bool IncludeMarksInPdf = true,
    bool ScanOrderMarksOnly = false,
    bool ExportHandoutPdf = false,
    bool ExportScoreSheet = false,
    Homework.Core.Grading.GradingTemplate? ReportTemplate = null,
    IReadOnlyList<string>? ReferencePaperPaths = null);
