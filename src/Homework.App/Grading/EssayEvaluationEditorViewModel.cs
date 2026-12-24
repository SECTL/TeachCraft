using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;
using Homework.Core.Models;
using Homework.Core.Pages;
using SkiaSharp;

namespace Homework.App.Grading;

/// <summary>作文评价预览中的单名学生条目。</summary>
public sealed class EssayPreviewStudentItem
{
    public EssayPreviewStudentItem(
        Guid studentId,
        string studentName,
        string studentNumber,
        string className,
        string assignmentTitle,
        string questionId,
        HomeworkPage? essaySourcePage,
        HomeworkPage? lastOriginalPage,
        int originalPageCount,
        EssayEvaluationReport report,
        string? teacherNote,
        DateTimeOffset gradedAt)
    {
        StudentId = studentId;
        StudentName = studentName;
        StudentNumber = studentNumber;
        ClassName = className;
        AssignmentTitle = assignmentTitle;
        QuestionId = questionId;
        EssaySourcePage = essaySourcePage;
        LastOriginalPage = lastOriginalPage;
        OriginalPageCount = originalPageCount;
        Report = report;
        TeacherNote = teacherNote;
        GradedAt = gradedAt;
    }

    public Guid StudentId { get; }
    public string StudentName { get; }
    public string StudentNumber { get; }
    public string ClassName { get; }
    public string AssignmentTitle { get; }
    public string QuestionId { get; }
    public HomeworkPage? EssaySourcePage { get; }
    public HomeworkPage? LastOriginalPage { get; }
    public int OriginalPageCount { get; }
    public EssayEvaluationReport Report { get; }
    public string? TeacherNote { get; }
    public DateTimeOffset GradedAt { get; }

    public int MeasuredPageCount { get; set; } = 1;
    public bool IsOverflow { get; set; }
    public string PaperSizeLabel { get; set; } = string.Empty;

    public string DisplayName
    {
        get
        {
            var id = string.IsNullOrWhiteSpace(StudentNumber) ? StudentName : $"{StudentNumber} {StudentName}";
            var pages = MeasuredPageCount > 1 ? $" · {MeasuredPageCount}页" : string.Empty;
            var flag = IsOverflow ? " [超1页]" : string.Empty;
            return $"{id}{pages}{flag}";
        }
    }

    public EssaySheetContext ToSheetContext() => new(
        StudentName,
        StudentNumber,
        ClassName,
        AssignmentTitle,
        QuestionId,
        Report,
        TeacherNote,
        GradedAt);

    public override string ToString() => DisplayName;
}

/// <summary>左侧预览底部缩略图条的一项（原卷作文页 或 评价第 N 页）。</summary>
public sealed class EssayPreviewThumbItem : ObservableObject, IDisposable
{
    private bool _isSelected;
    public EssayPreviewThumbItem(int slotIndex, string label, bool isOriginalEssayPage, Bitmap? thumbnail)
    {
        SlotIndex = slotIndex;
        Label = label;
        IsOriginalEssayPage = isOriginalEssayPage;
        Thumbnail = thumbnail;
    }

    public int SlotIndex { get; }
    public string Label { get; }
    public bool IsOriginalEssayPage { get; }
    public Bitmap? Thumbnail { get; private set; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public void Dispose()
    {
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
    }
}

/// <summary>原卷背面留痕模式下暂无作文评价、需自动补留白占位页的已匹配学生条目。</summary>
public sealed record EssayMissingStudentItem(
    Guid StudentId,
    string StudentName,
    string StudentNumber,
    string ClassName,
    HomeworkPage LastOriginalPage,
    string Reason);

/// <summary>作文评价留痕弹窗确认返回结果。</summary>
public sealed record EssayEvaluationDialogResult(
    EssayEvaluationTraceSettings Settings,
    bool InsertPagesNow,
    bool SaveAsDefault);

/// <summary>
/// 作文评价留痕与打印设置视图模型（参考图 5 原卷背面留痕 &amp; 图 6 空白纸打印评价）：
/// 同时驱动批改完成后自动弹出的 <see cref="EssayEvaluationWindow"/>
/// 与「留痕设置…」窗口中的「作文评价留痕」页签。
/// 任一选项切换均纯本机毫秒级重排，绝不重复调用 AI。
/// </summary>
public sealed class EssayEvaluationEditorViewModel : ObservableObject, IDisposable
{
    private const int PreviewRenderMaxEdge = 1500;
    private readonly bool _renderPreviewBitmap;
    private readonly List<EssayPreviewStudentItem> _students;
    private readonly List<EssayMissingStudentItem> _missingEssayStudents;
    private readonly BatchEssayParitySummary _paritySummary;

    private EssayEvaluationTraceSettings _settings;
    private int _selectedStudentIndex;
    private int _selectedSlotIndex;
    private bool _saveAsDefault;

    private readonly List<Bitmap> _currentEvaluationBitmaps = [];
    private Bitmap? _currentOriginalEssayBitmap;
    private Bitmap? _activePreviewBitmap;

    private int _overflowStudentCount;
    private int _multiPageStudentCount;
    private string _currentPaperLabel = string.Empty;
    private string _fitBannerTitle = string.Empty;
    private string _fitBannerDetail = string.Empty;
    private string _trimHintText = string.Empty;

    public EssayEvaluationEditorViewModel(
        HomeworkBatch? batch,
        GradingTemplate? template,
        EssayEvaluationTraceSettings? initialSettings = null,
        bool saveAsDefault = false,
        bool renderPreviewBitmap = true)
    {
        _renderPreviewBitmap = renderPreviewBitmap;
        _saveAsDefault = saveAsDefault;
        _paritySummary = batch is not null
            ? HomeworkPaperSizeReader.AnalyzeBatchParity(batch)
            : new BatchEssayParitySummary(0, 1, 0, 1, EssayPrintMode.OriginalPaperBack,
                "演示预览模式：奇数页原卷可直接印在背面，偶数页推荐使用空白纸打印评价。");

        _settings = initialSettings
                    ?? batch?.EssayTraceSettings
                    ?? template?.EssayTraceSettings
                    ?? (_paritySummary.RecommendedPrintMode == EssayPrintMode.OriginalPaperBack
                        ? EssayEvaluationTraceSettings.DefaultForBack
                        : EssayEvaluationTraceSettings.DefaultForBlankPaper);

        _students = batch is not null ? CollectEssayStudents(batch, template) : [];
        _missingEssayStudents = batch is not null ? CollectMissingEssayStudents(batch, template) : [];
        if (_students.Count == 0)
            _students.Add(CreateDemoStudent(template));

        Students = new ObservableCollection<EssayPreviewStudentItem>(_students);
        PreviewThumbs = new ObservableCollection<EssayPreviewThumbItem>();

        RecalculateAllStudentsAndRender();
    }

    public ObservableCollection<EssayPreviewStudentItem> Students { get; }
    public ObservableCollection<EssayPreviewThumbItem> PreviewThumbs { get; }

    public EssayEvaluationTraceSettings Settings => _settings;
    public BatchEssayParitySummary ParitySummary => _paritySummary;

    public bool SaveAsDefault
    {
        get => _saveAsDefault;
        set => SetProperty(ref _saveAsDefault, value);
    }

    public int TotalStudents => _students.Count;
    public bool HasMultipleStudents => _students.Count > 1;
    public int SelectedStudentIndex => _selectedStudentIndex;
    public EssayPreviewStudentItem SelectedStudent => _students[_selectedStudentIndex];

    public EssayPreviewStudentItem? SelectedStudentItem
    {
        get => _students[_selectedStudentIndex];
        set
        {
            if (value is null) return;
            var idx = _students.IndexOf(value);
            if (idx < 0 || idx == _selectedStudentIndex) return;
            _selectedStudentIndex = idx;
            _selectedSlotIndex = 0;
            RebuildCurrentStudentPreview();
            NotifyNavigation();
        }
    }

    public bool CanPrevStudent => _selectedStudentIndex > 0;
    public bool CanNextStudent => _selectedStudentIndex < _students.Count - 1;
    public string StudentCounterText => $"{_selectedStudentIndex + 1} / {_students.Count}";

    // ---------------- 双模式页签（图 5 / 图 6） ----------------

    public bool IsBackPrintMode => _settings.PrintMode == EssayPrintMode.OriginalPaperBack;
    public bool IsBlankPaperMode => _settings.PrintMode == EssayPrintMode.BlankPaper;

    public int MissingEssayStudentCount => _missingEssayStudents.Count;
    public bool HasMissingEssayStudentsNotice => IsBackPrintMode && _missingEssayStudents.Count > 0;
    public string MissingEssayNoticeText =>
        $"检测到 {_missingEssayStudents.Count} 位学生暂无作文评价（未作答 / 批改失败 / 未批改），插入时将自动补 1 页背面留白占位，防止双面打印正反面错位。";

    public bool ShowEvenPageBackWarning => IsBackPrintMode && _paritySummary.EvenPageStudentCount > 0;
    public string ParityGuidanceText => _paritySummary.GuidanceText;

    public string BackModeWarningText => _paritySummary.EvenPageStudentCount > 0
        ? $"确保作文/试卷背面是空白！检测到 {_paritySummary.EvenPageStudentCount} 位学生原卷为偶数页（常见 {_paritySummary.TypicalOriginalPageCount} 页），背面可能已有试题，建议切到【空白纸打印评价】。"
        : "确保作文/试卷背面是空白（奇数页末页背面通常为空白），否则请切到【空白纸打印评价】。";

    // ---------------- 白纸尺寸（图 6） ----------------

    public bool IsPaperMatchOriginal => _settings.BlankPaperSize == EssayBlankPaperSize.MatchOriginal;
    public bool IsPaperA3 => _settings.BlankPaperSize == EssayBlankPaperSize.A3;
    public bool IsPaperA4 => _settings.BlankPaperSize == EssayBlankPaperSize.A4;
    public bool IsPaperK8 => _settings.BlankPaperSize == EssayBlankPaperSize.K8;
    public bool IsPaperK16 => _settings.BlankPaperSize == EssayBlankPaperSize.K16;

    // ---------------- 评分形式与密度 ----------------

    public bool IsScoreGrade => _settings.ScoreDisplayMode == EssayScoreDisplayMode.Grade;
    public bool IsScorePoints => _settings.ScoreDisplayMode == EssayScoreDisplayMode.Score;
    public bool IsScoreBoth => _settings.ScoreDisplayMode == EssayScoreDisplayMode.ScoreAndGrade;

    public bool IsDensityStandard => _settings.Density == EssayLayoutDensity.Standard;
    public bool IsDensityCompact => _settings.Density == EssayLayoutDensity.Compact;

    // ---------------- 评价内容多选（图 5 & 图 6 全部项） ----------------

    public bool ShowOverallComment => _settings.ShowOverallComment;
    public bool ShowDimensions => _settings.ShowDimensions;
    public bool ShowStrengths => _settings.ShowStrengths;
    public bool ShowRevisionSuggestions => _settings.ShowRevisionSuggestions;
    public bool ShowWordCorrections => _settings.ShowWordCorrections;
    public bool ShowGoodSentences => _settings.ShowGoodSentences;
    public bool ShowUpgradeSuggestions => _settings.ShowUpgradeSuggestions;
    public bool ShowSentenceFixes => _settings.ShowSentenceFixes;
    public bool ShowPolishedEssay => _settings.ShowPolishedEssay;
    public bool ShowWordCountAndGenre => _settings.ShowWordCountAndGenre;
    public bool ShowPrintDate => _settings.ShowPrintDate;
    public bool ShowCustomRequirements => _settings.ShowCustomRequirements;
    public bool ShowTeacherNote => _settings.ShowTeacherNote;

    public string CustomRequirementNote
    {
        get => _settings.CustomRequirementNote ?? string.Empty;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_settings.CustomRequirementNote, normalized, StringComparison.Ordinal)) return;
            _settings = _settings with { CustomRequirementNote = normalized };
            RecalculateAllStudentsAndRender();
        }
    }

    // ---------------- 预览图、纸张尺寸与溢出提醒 ----------------

    public Bitmap? ActivePreviewBitmap
    {
        get => _activePreviewBitmap;
        private set => SetProperty(ref _activePreviewBitmap, value);
    }

    public string CurrentPaperLabel => _currentPaperLabel;
    public int OverflowStudentCount => _overflowStudentCount;
    public int MultiPageStudentCount => _multiPageStudentCount;
    public bool HasBackOverflowWarning => IsBackPrintMode && _overflowStudentCount > 0;
    public bool HasBlankMultiPageNotice => IsBlankPaperMode && _multiPageStudentCount > 0;
    public bool IsAllSinglePageFit => !HasBackOverflowWarning && !HasBlankMultiPageNotice;
    public bool CanJumpOverflowStudent => _overflowStudentCount > 0;
    public string FitBannerTitle => _fitBannerTitle;
    public string FitBannerDetail => _fitBannerDetail;
    public string TrimHintText => _trimHintText;
    public bool HasTrimHint => !string.IsNullOrWhiteSpace(_trimHintText);
    public string SummaryLine => _settings.Summary();

    // ---------------- 操作方法 ----------------

    public void SetPrintMode(EssayPrintMode mode)
    {
        if (_settings.PrintMode == mode) return;
        _settings = _settings with { PrintMode = mode };
        RecalculateAllStudentsAndRender();
    }

    public void SetBlankPaperSize(EssayBlankPaperSize size)
    {
        if (_settings.BlankPaperSize == size) return;
        _settings = _settings with { BlankPaperSize = size };
        RecalculateAllStudentsAndRender();
    }

    public void SetScoreDisplayMode(EssayScoreDisplayMode mode)
    {
        if (_settings.ScoreDisplayMode == mode) return;
        _settings = _settings with { ScoreDisplayMode = mode };
        RecalculateAllStudentsAndRender();
    }

    public void SetDensity(EssayLayoutDensity density)
    {
        if (_settings.Density == density) return;
        _settings = _settings with { Density = density };
        RecalculateAllStudentsAndRender();
    }

    public void ToggleOverallComment() => UpdateSettings(_settings with { ShowOverallComment = !_settings.ShowOverallComment });
    public void ToggleDimensions() => UpdateSettings(_settings with { ShowDimensions = !_settings.ShowDimensions });
    public void ToggleStrengths() => UpdateSettings(_settings with { ShowStrengths = !_settings.ShowStrengths });
    public void ToggleRevisionSuggestions() => UpdateSettings(_settings with { ShowRevisionSuggestions = !_settings.ShowRevisionSuggestions });
    public void ToggleWordCorrections() => UpdateSettings(_settings with { ShowWordCorrections = !_settings.ShowWordCorrections });
    public void ToggleGoodSentences() => UpdateSettings(_settings with { ShowGoodSentences = !_settings.ShowGoodSentences });
    public void ToggleUpgradeSuggestions() => UpdateSettings(_settings with { ShowUpgradeSuggestions = !_settings.ShowUpgradeSuggestions });
    public void ToggleSentenceFixes() => UpdateSettings(_settings with { ShowSentenceFixes = !_settings.ShowSentenceFixes });
    public void TogglePolishedEssay() => UpdateSettings(_settings with { ShowPolishedEssay = !_settings.ShowPolishedEssay });
    public void ToggleWordCountAndGenre() => UpdateSettings(_settings with { ShowWordCountAndGenre = !_settings.ShowWordCountAndGenre });
    public void TogglePrintDate() => UpdateSettings(_settings with { ShowPrintDate = !_settings.ShowPrintDate });
    public void ToggleCustomRequirements() => UpdateSettings(_settings with { ShowCustomRequirements = !_settings.ShowCustomRequirements });
    public void ToggleTeacherNote() => UpdateSettings(_settings with { ShowTeacherNote = !_settings.ShowTeacherNote });

    public void QuickTrimForSingleBackPage()
    {
        _settings = _settings with
        {
            ShowPolishedEssay = false,
            Density = EssayLayoutDensity.Compact,
        };
        RecalculateAllStudentsAndRender();
    }

    public void SwitchToBlankPaperMode() => SetPrintMode(EssayPrintMode.BlankPaper);

    public void PrevStudent()
    {
        if (!CanPrevStudent) return;
        _selectedStudentIndex--;
        _selectedSlotIndex = 0;
        RebuildCurrentStudentPreview();
        NotifyNavigation();
    }

    public void NextStudent()
    {
        if (!CanNextStudent) return;
        _selectedStudentIndex++;
        _selectedSlotIndex = 0;
        RebuildCurrentStudentPreview();
        NotifyNavigation();
    }

    public void JumpNextOverflowStudent()
    {
        if (_overflowStudentCount <= 0) return;
        for (var step = 1; step <= _students.Count; step++)
        {
            var candidate = (_selectedStudentIndex + step) % _students.Count;
            if (_students[candidate].IsOverflow)
            {
                _selectedStudentIndex = candidate;
                _selectedSlotIndex = 0;
                RebuildCurrentStudentPreview();
                NotifyNavigation();
                return;
            }
        }
    }

    public void SelectPreviewThumb(EssayPreviewThumbItem? thumb)
    {
        if (thumb is null) return;
        _selectedSlotIndex = thumb.SlotIndex;
        SyncActivePreviewFromSlot();
    }

    public EssayEvaluationDialogResult BuildResult(bool insertPagesNow) =>
        new(_settings, insertPagesNow, _saveAsDefault);

    public void Dispose()
    {
        DisposePreviewBitmaps();
    }

    private void UpdateSettings(EssayEvaluationTraceSettings next)
    {
        _settings = next;
        RecalculateAllStudentsAndRender();
    }

    private void RecalculateAllStudentsAndRender()
    {
        var overflowCount = 0;
        var multiCount = 0;
        var firstHints = Array.Empty<string>();

        for (var i = 0; i < _students.Count; i++)
        {
            var st = _students[i];
            var targetPaper = HomeworkPaperSizeReader.ResolveTargetPaper(_settings, st.LastOriginalPage);
            var measure = EssayEvaluationSheetRenderer.Measure(st.ToSheetContext(), _settings, targetPaper);
            st.MeasuredPageCount = measure.PageCount;
            st.IsOverflow = measure.IsBackPrintOverflow;
            st.PaperSizeLabel = targetPaper.DisplayLabel;
            if (measure.ExceedsSinglePage) multiCount++;
            if (measure.IsBackPrintOverflow)
            {
                overflowCount++;
                if (firstHints.Length == 0 && measure.SuggestedTrimHints.Count > 0)
                    firstHints = measure.SuggestedTrimHints.ToArray();
            }
        }

        _overflowStudentCount = overflowCount;
        _multiPageStudentCount = multiCount;

        var current = SelectedStudent;
        _currentPaperLabel = $"当前纸张尺寸：{current.PaperSizeLabel}（原卷 {current.OriginalPageCount} 页）";

        if (IsBackPrintMode && overflowCount > 0)
        {
            _fitBannerTitle = $"内容超出 1 页：全班有 {overflowCount} / {_students.Count} 位学生单面背面放不下";
            _fitBannerDetail = $"已按实际试卷尺寸自动分页展示（绝不截断漏字）；当前学生「{current.StudentName}」共 {current.MeasuredPageCount} 页。";
            _trimHintText = firstHints.Length > 0
                ? string.Join(" ", firstHints)
                : "建议取消「全文润色」等项，或切换为「空白纸打印评价」。";
        }
        else if (IsBlankPaperMode && multiCount > 0)
        {
            _fitBannerTitle = $"已完整分页：全班有 {multiCount} 位学生的评价为多页（当前学生 {current.MeasuredPageCount} 页）";
            _fitBannerDetail = "空白纸模式将按所选尺寸完整插入多页，不遗漏任何评语；如需缩为单页可取消部分评价项。";
            _trimHintText = string.Empty;
        }
        else
        {
            _fitBannerTitle = $"适配完成：全班 {_students.Count} 位学生均可在 1 页内完整排下";
            _fitBannerDetail = IsBackPrintMode
                ? $"已读取试卷实际尺寸（{current.PaperSizeLabel}），可直接插入并套打在原卷背面。"
                : $"已按 {current.PaperSizeLabel} 完成排版，可直接插入并批量打印在空白纸上。";
            _trimHintText = string.Empty;
        }

        // 刷新下拉显示文本（页数 / 超页徽标）
        var currentRef = SelectedStudent;
        Students.Clear();
        foreach (var s in _students) Students.Add(s);

        RebuildCurrentStudentPreview();
        OnPropertyChanged(string.Empty);
        OnPropertyChanged(nameof(SelectedStudentItem));
        _ = currentRef;
    }

    private void RebuildCurrentStudentPreview()
    {
        DisposePreviewBitmaps();
        if (!_renderPreviewBitmap)
        {
            ActivePreviewBitmap = null;
            return;
        }

        var st = SelectedStudent;
        var targetPaper = HomeworkPaperSizeReader.ResolveTargetPaper(_settings, st.LastOriginalPage);
        using var rendered = EssayEvaluationSheetRenderer.Render(
            st.ToSheetContext(), _settings, targetPaper, PreviewRenderMaxEdge);

        var evalThumbs = new List<Bitmap?>(rendered.Pages.Count);
        foreach (var skPage in rendered.Pages)
        {
            if (GradingPreviewBitmap.ToBitmap(skPage) is { } bmp)
            {
                _currentEvaluationBitmaps.Add(bmp);
                evalThumbs.Add(CreateThumbFromSkBitmap(skPage));
            }
        }

        Bitmap? origThumb = null;
        if (st.EssaySourcePage is { } srcPage && !string.IsNullOrWhiteSpace(srcPage.SourcePath) && File.Exists(srcPage.SourcePath))
        {
            try
            {
                using var decoded = PageImageDecoder.DecodePage(srcPage, 1100, GradingOptions.PdfDpi);
                _currentOriginalEssayBitmap = GradingPreviewBitmap.ToBitmap(decoded.Bitmap);
                if (_currentOriginalEssayBitmap is not null)
                    origThumb = CreateThumbFromSkBitmap(decoded.Bitmap);
            }
            catch
            {
                _currentOriginalEssayBitmap = null;
            }
        }

        var slot = 0;
        if (_currentOriginalEssayBitmap is not null)
        {
            PreviewThumbs.Add(new EssayPreviewThumbItem(
                slot++, "原卷正面", isOriginalEssayPage: true, origThumb));
        }

        for (var i = 0; i < _currentEvaluationBitmaps.Count; i++)
        {
            var label = _currentEvaluationBitmaps.Count > 1 ? $"评价 P{i + 1}" : "评价页";
            var thumb = i < evalThumbs.Count ? evalThumbs[i] : null;
            PreviewThumbs.Add(new EssayPreviewThumbItem(
                slot++, label, isOriginalEssayPage: false, thumb));
        }

        // 默认选中第一张评价页（而非原卷正面）以便直观审看排版变化。
        var firstEvalSlot = _currentOriginalEssayBitmap is not null ? 1 : 0;
        if (_selectedSlotIndex < 0 || _selectedSlotIndex >= PreviewThumbs.Count)
            _selectedSlotIndex = Math.Min(firstEvalSlot, Math.Max(0, PreviewThumbs.Count - 1));
        else if (_selectedSlotIndex == 0 && _currentOriginalEssayBitmap is not null && PreviewThumbs.Count > 1)
            _selectedSlotIndex = firstEvalSlot;

        SyncActivePreviewFromSlot();
    }

    private void SyncActivePreviewFromSlot()
    {
        for (var i = 0; i < PreviewThumbs.Count; i++)
            PreviewThumbs[i].IsSelected = PreviewThumbs[i].SlotIndex == _selectedSlotIndex;

        if (_currentOriginalEssayBitmap is not null)
        {
            if (_selectedSlotIndex == 0)
            {
                ActivePreviewBitmap = _currentOriginalEssayBitmap;
                return;
            }
            var evalIdx = _selectedSlotIndex - 1;
            ActivePreviewBitmap = evalIdx >= 0 && evalIdx < _currentEvaluationBitmaps.Count
                ? _currentEvaluationBitmaps[evalIdx]
                : _currentEvaluationBitmaps.FirstOrDefault();
        }
        else
        {
            ActivePreviewBitmap = _selectedSlotIndex >= 0 && _selectedSlotIndex < _currentEvaluationBitmaps.Count
                ? _currentEvaluationBitmaps[_selectedSlotIndex]
                : _currentEvaluationBitmaps.FirstOrDefault();
        }
    }

    private void NotifyNavigation()
    {
        OnPropertyChanged(nameof(SelectedStudent));
        OnPropertyChanged(nameof(SelectedStudentItem));
        OnPropertyChanged(nameof(SelectedStudentIndex));
        OnPropertyChanged(nameof(CanPrevStudent));
        OnPropertyChanged(nameof(CanNextStudent));
        OnPropertyChanged(nameof(StudentCounterText));
        var cur = SelectedStudent;
        _currentPaperLabel = $"当前纸张尺寸：{cur.PaperSizeLabel}（原卷 {cur.OriginalPageCount} 页）";
        OnPropertyChanged(nameof(CurrentPaperLabel));
    }

    private void DisposePreviewBitmaps()
    {
        ActivePreviewBitmap = null;
        foreach (var thumb in PreviewThumbs) thumb.Dispose();
        PreviewThumbs.Clear();
        foreach (var bmp in _currentEvaluationBitmaps) bmp.Dispose();
        _currentEvaluationBitmaps.Clear();
        _currentOriginalEssayBitmap?.Dispose();
        _currentOriginalEssayBitmap = null;
    }

    private static Bitmap? CreateThumbFromSkBitmap(SKBitmap source)
    {
        try
        {
            using var image = SKImage.FromBitmap(source);
            using var data = image.Encode(SKEncodedImageFormat.Png, 85);
            if (data is null) return null;
            using var ms = new MemoryStream(data.ToArray());
            return Bitmap.DecodeToWidth(ms, 130);
        }
        catch
        {
            return null;
        }
    }

    public static List<EssayPreviewStudentItem> CollectEssayStudents(HomeworkBatch batch, GradingTemplate? template)
    {
        var classNames = batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var studentsById = batch.Students.ToDictionary(s => s.Id);
        var title = !string.IsNullOrWhiteSpace(template?.Name) ? template!.Name : batch.Name;

        // 按扫描顺序（每位学生首次出现的原卷 Index）收集，保持与批次主界面及打印顺序一致。
        var seenStudents = new HashSet<Guid>();
        var result = new List<EssayPreviewStudentItem>();

        foreach (var page in batch.Pages.OrderBy(p => p.Index))
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation || page.StudentId is not { } sid)
                continue;
            if (page.Grading is not { Count: > 0 })
                continue;

            var essayEntry = page.Grading
                .OrderBy(kv => kv.Key, GradingStatistics.QuestionIdComparer)
                .FirstOrDefault(kv => kv.Value.EssayReport is not null);
            if (essayEntry.Value?.EssayReport is not { } report)
                continue;
            if (!seenStudents.Add(sid))
                continue;

            studentsById.TryGetValue(sid, out var student);
            var origPages = batch.OriginalPagesOf(sid);
            var lastOrig = origPages.Count > 0 ? origPages[^1] : page;
            var clsName = student is not null && classNames.TryGetValue(student.ClassId, out var cn) ? cn : string.Empty;

            result.Add(new EssayPreviewStudentItem(
                studentId: sid,
                studentName: student?.Name ?? page.UnknownLabel,
                studentNumber: student?.Number ?? string.Empty,
                className: clsName,
                assignmentTitle: title,
                questionId: essayEntry.Key,
                essaySourcePage: page,
                lastOriginalPage: lastOrig,
                originalPageCount: Math.Max(1, origPages.Count),
                report: report,
                teacherNote: essayEntry.Value.TeacherNote,
                gradedAt: essayEntry.Value.GradedAt));
        }

        return result;
    }

    /// <summary>
    /// 收集批次里已有原始作业页、但没有生成作文评阅报告的已匹配学生（空白未作答 / 失败 / 未批改）。
    /// 原卷背面留痕模式下必须为这些学生补插 1 页背面留白占位，防止后续所有学生正反面错位。
    /// </summary>
    public static List<EssayMissingStudentItem> CollectMissingEssayStudents(HomeworkBatch batch, GradingTemplate? template)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var classNames = batch.Classes.ToDictionary(c => c.Id, c => c.Name);
        var studentsById = batch.Students.ToDictionary(s => s.Id);
        var withReport = CollectEssayStudents(batch, template).Select(s => s.StudentId).ToHashSet();

        var seen = new HashSet<Guid>();
        var missing = new List<EssayMissingStudentItem>();
        foreach (var page in batch.Pages.OrderBy(p => p.Index))
        {
            if (page.Kind == HomeworkPageKind.EssayEvaluation || page.StudentId is not { } sid)
                continue;
            if (withReport.Contains(sid) || !seen.Add(sid))
                continue;

            var origPages = batch.OriginalPagesOf(sid);
            if (origPages.Count == 0) continue;
            var lastOrig = origPages[^1];
            studentsById.TryGetValue(sid, out var student);
            var clsName = student is not null && classNames.TryGetValue(student.ClassId, out var cn) ? cn : string.Empty;

            var reason = ResolveMissingEssayReason(origPages);
            missing.Add(new EssayMissingStudentItem(
                sid,
                student?.Name ?? lastOrig.UnknownLabel,
                student?.Number ?? string.Empty,
                clsName,
                lastOrig,
                reason));
        }

        return missing;
    }

    private static string ResolveMissingEssayReason(IReadOnlyList<HomeworkPage> originalPages)
    {
        var allResults = originalPages
            .Where(p => p.Grading is { Count: > 0 })
            .SelectMany(p => p.Grading!.Values)
            .ToList();
        if (allResults.Count == 0)
            return "本页尚未批改，背面留白占位（双面打印逐份对齐）。";

        var essayResults = allResults.Where(r => r.IsEssay).ToList();
        if (essayResults.Count > 0)
        {
            if (essayResults.All(r => r.Verdict == GradingVerdict.Blank))
                return "作文区域未作答，背面留白占位（双面打印逐份对齐）。";
            return "作文暂未生成评阅报告，背面留白占位（请人工查看）。";
        }

        return "未检测到作文评阅结果，背面留白占位（双面打印逐份对齐）。";
    }

    private static EssayPreviewStudentItem CreateDemoStudent(GradingTemplate? template)
    {
        var isEnglish = template?.EssayConfig?.Subject == EssaySubject.English
                        || (template?.Questions.Any(q => q.EssayConfig?.Subject == EssaySubject.English) ?? false);
        var report = isEnglish
            ? new EssayEvaluationReport(
                Subject: EssaySubject.English,
                EarnedScore: 13.0d,
                MaxScore: 15.0d,
                GradeLabel: "A-",
                DetectedGenre: "演讲稿",
                DetectedWordCount: 88,
                DetectedTitle: "My Favourite Musician—Lang Lang",
                OverallComment: "文章紧扣“我最喜爱的音乐家——朗朗”主题，完整涵盖早年经历、重要成就与个人感悟三个思维导图要点，结构清晰自然，语言流畅。",
                Dimensions:
                [
                    new("内容要点", 3.0, 3.0, 5),
                    new("词汇运用", 2.5, 3.0, 4),
                    new("语法准确", 2.0, 3.0, 4),
                    new("篇章连贯", 2.5, 3.0, 4),
                    new("表达亮点", 3.0, 3.0, 5),
                ],
                Strengths:
                [
                    new("要点齐全", "完整覆盖了思维导图中的早期学琴经历、奥运演出与文化大使身份，切题度高。"),
                    new("过渡自然", "段间使用 Besides、What's more 等衔接词，行文节奏明快。"),
                ],
                RevisionSuggestions:
                [
                    new("时态统一", "叙述 2008 年北京奥运会演出经历时，动词应统一使用一般过去时。"),
                    new("句式升格", "结尾表达学习精神时可尝试使用定语从句或 It encourages me to... 句型增强感染力。"),
                ],
                WordCorrections:
                [
                    new("practise", "practiced", "叙述早年坚持练琴经历需用过去式"),
                    new("achivements", "achievements", "拼写漏写字母 e"),
                ],
                GoodSentences:
                [
                    new("As an ambassador for Chinese culture, he brings the beauty of music to the whole world.", "身份概括精准，用词地道自然。"),
                ],
                UpgradeSuggestions:
                [
                    new("He works very hard and never gives up.", "可用“not only... but also...”或具体细节升格表达。", "His perseverance and passion for music have inspired millions of young learners never to give up."),
                ],
                SentenceFixes:
                [
                    new("He play the piano since he was three years old.", "He has played the piano since he was three years old.", "since 引导时间状语从句，主句应用现在完成时。"),
                ],
                PolishedEssay: "China has many great musicians, and my favourite is Lang Lang. Born with a deep love for music, he began playing the piano at the age of three and practiced hard every single day.\nThrough years of effort, he achieved remarkable success. He performed at the 2008 Beijing Olympic Opening Ceremony and has held concerts across the globe as an ambassador for Chinese culture.\nWhat touches me most is his spirit of never giving up. Whenever I face difficulties in my studies, his story encourages me to keep moving forward.")
            : new EssayEvaluationReport(
                Subject: EssaySubject.Chinese,
                EarnedScore: 43.0d,
                MaxScore: 50.0d,
                GradeLabel: "A-",
                DetectedGenre: "记叙文",
                DetectedWordCount: 640,
                DetectedTitle: "那束微光",
                OverallComment: "文章围绕日常小事展开，切题自然，情感真挚。细节描写有画面感，若能进一步凝练高潮段的心理变化并删去个别重复叙述，立意将更具感染力。",
                Dimensions:
                [
                    new("内容切题", 9.0, 10.0, 5),
                    new("中心立意", 8.5, 10.0, 4),
                    new("文本选材", 8.5, 10.0, 4),
                    new("谋篇布局", 8.5, 10.0, 4),
                    new("语言表达", 8.5, 10.0, 4),
                ],
                Strengths:
                [
                    new("细节生动", "开篇环境与动作描写结合紧密，快速带入场景。"),
                    new("结构完整", "首尾呼应点题，线索清晰。"),
                ],
                RevisionSuggestions:
                [
                    new("深化细节", "转折处情感推进偏快，可补充一处神态或对话细节。"),
                ],
                WordCorrections:
                [
                    new("即然", "既然", "同音别字，表示推论前提应用“既”"),
                ],
                GoodSentences:
                [
                    new("路灯洒下的微黄光晕把影子拉得很长，却恰好照亮了脚下的石阶。", "以景衬情，自然扣题。"),
                ],
                UpgradeSuggestions:
                [
                    new("我当时非常感动，觉得自己不能放弃。", "直接抒情略平，建议借动作与内心独白侧面烘托。", "鼻尖一阵发酸，我攥紧手中的笔记本，心底那簇快要熄灭的火苗又重新亮了起来。"),
                ],
                SentenceFixes:
                [
                    new("通过这件事，使我明白了坚持的意义。", "这件事让我明白了坚持的意义。", "“通过……使……”连用导致句子缺少主语。"),
                ],
                PolishedEssay: "暮色渐沉，巷口那盏老路灯悄然亮起，洒下一圈柔和的微光……");

        return new EssayPreviewStudentItem(
            Guid.Empty, "苏晚晴（示例）", "20260101", "九年级(1)班",
            template?.Name ?? "作文精批演示", "81",
            null, null, 3, report, "书写工整，继续保持！", DateTimeOffset.Now);
    }
}
