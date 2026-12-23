using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core;
using Homework.Core.Export;
using Homework.Core.Grading;
using Homework.Core.Models;
using TeachCraft.Shared;

namespace Homework.App;

/// <summary>导出弹窗左侧设置项的一行。</summary>
public sealed record ExportModeOption(HomeworkExportMode Mode, string Title, string Description);

/// <summary>
/// 导出设置弹窗的状态。每次改模式 / 目录 / 覆盖开关都会用最近一次传入的批次与探针
/// 重跑纯规划器，右侧摘要与冲突即时刷新，但绝不落盘。
/// </summary>
public sealed partial class ExportOptionsViewModel : ObservableObject
{
    private HomeworkBatch? _batch;
    private IFileProbe? _probe;
    private bool _hasPreview;
    private HomeworkExportMode _mode = HomeworkExportMode.RenameArchive;
    private string _outputDirectory = string.Empty;
    private bool _overwriteExisting;
    private bool _includeMarksInPdf = true;
    private bool _scanOrderMarksOnly;
    private bool _exportHandoutPdf;
    private bool _exportScoreSheet;
    private bool _hasAnyGrading;
    private GradingTemplate? _reportTemplate;
    private IReadOnlyList<string>? _referencePaperPaths;
    private string _annotationSummaryText = string.Empty;
    private string _previewText = "请先选择输出目录。";
    private IReadOnlyList<string> _conflicts = [];
    private IReadOnlyList<string> _warnings = [];
    private int _pageCount;
    private int _studentCount;

    public ExportOptionsViewModel()
    {
        Modes =
        [
            new ExportModeOption(HomeworkExportMode.RenameArchive, "逐页重命名", "按班级与姓名逐页重命名归档"),
            new ExportModeOption(HomeworkExportMode.MergePdf, "合并为 PDF", "每位学生已匹配的页合并成一份 PDF（含批改留痕）"),
            new ExportModeOption(HomeworkExportMode.ArchiveWithIndex, "归档并生成索引", "逐页重命名并额外生成索引工作簿"),
            new ExportModeOption(HomeworkExportMode.CopyToFolders, "复制到文件夹", "按班级与学生分文件夹复制原文件"),
            new ExportModeOption(HomeworkExportMode.GradedArchive, "批改版导出", "每页导出 PNG，已批改的页画上批改标记"),
            new ExportModeOption(HomeworkExportMode.MarksOnly, "透明批改层（仅结果）", "每页导出透明底 PNG，只画批改标记，便于叠加到原页上"),
            new ExportModeOption(HomeworkExportMode.ScanOrderPdf, "按扫描顺序合并 PDF", "全部页按原始扫描顺序合并为一份 PDF，未匹配/未批改页保留原位"),
        ];
    }

    public IReadOnlyList<ExportModeOption> Modes { get; }

    public HomeworkExportMode Mode
    {
        get => _mode;
        set
        {
            if (SetProperty(ref _mode, value))
            {
                OnPropertyChanged(nameof(ShowPdfMarksToggle));
                OnPropertyChanged(nameof(ShowScanOrderMarksOnlyToggle));
                RefreshPreview();
            }
        }
    }

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value)) RefreshPreview();
        }
    }

    public bool OverwriteExisting
    {
        get => _overwriteExisting;
        set
        {
            if (SetProperty(ref _overwriteExisting, value)) RefreshPreview();
        }
    }

    public string PreviewText
    {
        get => _previewText;
        private set => SetProperty(ref _previewText, value);
    }

    public IReadOnlyList<string> Conflicts
    {
        get => _conflicts;
        private set => SetProperty(ref _conflicts, value);
    }

    public IReadOnlyList<string> Warnings
    {
        get => _warnings;
        private set => SetProperty(ref _warnings, value);
    }

    public int PageCount
    {
        get => _pageCount;
        private set => SetProperty(ref _pageCount, value);
    }

    public int StudentCount
    {
        get => _studentCount;
        private set => SetProperty(ref _studentCount, value);
    }

    public bool CanExport => _hasPreview
                             && Conflicts.Count == 0
                             && !string.IsNullOrWhiteSpace(OutputDirectory);

    public string BlockedReason
    {
        get
        {
            if (Conflicts.Count > 0) return $"存在 {Conflicts.Count} 处冲突，无法导出。";
            if (string.IsNullOrWhiteSpace(OutputDirectory)) return "请先选择输出目录。";
            if (!_hasPreview) return "请先生成导出预览。";
            return string.Empty;
        }
    }

    public void UpdatePreview(HomeworkBatch batch, IFileProbe probe)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(probe);

        _batch = batch;
        _probe = probe;
        RefreshPreview();
    }

    public bool IncludeMarksInPdf
    {
        get => _includeMarksInPdf;
        set => SetProperty(ref _includeMarksInPdf, value);
    }

    public bool ScanOrderMarksOnly
    {
        get => _scanOrderMarksOnly;
        set
        {
            if (SetProperty(ref _scanOrderMarksOnly, value))
                RefreshPreview();
        }
    }

    public string AnnotationSummaryText
    {
        get => _annotationSummaryText;
        private set
        {
            if (SetProperty(ref _annotationSummaryText, value))
                OnPropertyChanged(nameof(HasAnnotationSummary));
        }
    }

    public bool HasAnnotationSummary => !string.IsNullOrWhiteSpace(_annotationSummaryText);

    public bool ShowPdfMarksToggle => Mode == HomeworkExportMode.MergePdf;

    public bool ShowScanOrderMarksOnlyToggle => Mode == HomeworkExportMode.ScanOrderPdf;

    public bool ShowReportExportToggles => _hasAnyGrading;

    public bool ExportHandoutPdf
    {
        get => _exportHandoutPdf;
        set
        {
            if (SetProperty(ref _exportHandoutPdf, value))
                RefreshPreview();
        }
    }

    public bool ExportScoreSheet
    {
        get => _exportScoreSheet;
        set
        {
            if (SetProperty(ref _exportScoreSheet, value))
                RefreshPreview();
        }
    }

    public void ConfigureAnnotation(string summaryText, bool hasAnyGrading)
    {
        AnnotationSummaryText = summaryText ?? string.Empty;
        _hasAnyGrading = hasAnyGrading;
        OnPropertyChanged(nameof(ShowReportExportToggles));
        if (hasAnyGrading && Mode == HomeworkExportMode.RenameArchive)
            Mode = HomeworkExportMode.GradedArchive;
    }

    public void ConfigureReport(GradingTemplate? template, IReadOnlyList<string>? referencePaperPaths)
    {
        _reportTemplate = template;
        _referencePaperPaths = referencePaperPaths;
        RefreshPreview();
    }

    public HomeworkExportOptions BuildOptions() =>
        new(
            OutputDirectory,
            Mode,
            OverwriteExisting,
            IncludeMarksInPdf: IncludeMarksInPdf,
            ScanOrderMarksOnly: ScanOrderMarksOnly,
            ExportHandoutPdf: _hasAnyGrading && ExportHandoutPdf,
            ExportScoreSheet: _hasAnyGrading && ExportScoreSheet,
            ReportTemplate: _reportTemplate,
            ReferencePaperPaths: _referencePaperPaths);

    private void RefreshPreview()
    {
        if (_batch is null || _probe is null) return;

        HomeworkExportPlan plan;
        try
        {
            plan = HomeworkExportPlanner.Build(_batch, BuildOptions(), _probe);
        }
        catch (HomeworkException ex)
        {
            _hasPreview = false;
            var message = ErrorText.Describe(ex, "生成导出预览");
            Conflicts = [message];
            Warnings = [];
            PageCount = 0;
            StudentCount = 0;
            PreviewText = message;
            RaiseExportState();
            return;
        }

        _hasPreview = true;
        Conflicts = plan.Conflicts;
        Warnings = plan.Warnings;
        PageCount = plan.PageCount;
        StudentCount = plan.StudentCount;

        if (plan.Conflicts.Count > 0)
        {
            var first = plan.Conflicts[0];
            PreviewText = plan.Conflicts.Count == 1
                ? $"发现 1 处冲突：{first}"
                : $"发现 {plan.Conflicts.Count} 处冲突：{first}…";
        }
        else if (Mode == HomeworkExportMode.ScanOrderPdf)
        {
            var modeLabel = ScanOrderMarksOnly ? "仅留痕套打（白底）" : "含原卷与留痕";
            PreviewText = $"将写入 1 份 PDF（共 {plan.PageCount} 页 · {modeLabel}），严格按原始扫描顺序且不跳过未匹配/未批改页";
        }
        else
        {
            var studentIds = plan.Entries
                .Where(e => e.StudentId.HasValue)
                .Select(e => e.StudentId!.Value)
                .ToHashSet();
            var classCount = _batch.Students
                .Where(s => studentIds.Contains(s.Id))
                .Select(s => s.ClassId)
                .Distinct()
                .Count();

            var text = $"将写入 {plan.Entries.Count} 个文件 · {classCount} 个班级 · {plan.StudentCount} 位学生";
            if (plan.StudentsWithoutPages.Count > 0)
                text += $"（{plan.StudentsWithoutPages.Count} 位学生无页，将跳过）";
            var extraReports = new List<string>();
            if (!string.IsNullOrWhiteSpace(plan.HandoutPdfPath)) extraReports.Add("讲义 PDF");
            if (!string.IsNullOrWhiteSpace(plan.ScoreSheetPdfPath)) extraReports.Add("小分表 PDF");
            if (!string.IsNullOrWhiteSpace(plan.ScoreSheetExcelPath)) extraReports.Add("小分表 Excel");
            if (extraReports.Count > 0)
                text += $"；同步输出 {string.Join("、", extraReports)}";
            PreviewText = text;
        }

        RaiseExportState();
    }

    private void RaiseExportState()
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(BlockedReason));
    }
}
