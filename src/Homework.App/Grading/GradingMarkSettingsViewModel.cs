using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;

namespace Homework.App.Grading;

/// <summary>「留痕与批改设置」弹窗结果（识别到作文题时一并回传作文评价留痕设置）。</summary>
public sealed record GradingMarkSettingsResult(
    GradingPolicy Policy,
    GradingMarkStyle MarkStyle,
    bool SaveAsDefault,
    EssayEvaluationTraceSettings? EssayTraceSettings = null);

/// <summary>
/// 「留痕与批改设置」弹窗的视图模型：维护批改配置（解答题批改/错题标记/留痕给分）与
/// 卷面留痕样式（展示制式/对错笔迹与配色/批改日期），任一改动实时重渲染演示卷。
/// </summary>
public sealed class GradingMarkSettingsViewModel : ObservableObject, IDisposable
{
    private readonly bool _renderPreviewBitmap;
    private readonly EssayEvaluationEditorViewModel? _essayEditor;
    private GradingPolicy _policy;
    private GradingMarkStyle _markStyle;
    private bool _saveAsDefault;
    private bool _isEssayTabSelected;
    private Bitmap? _demoPreview;
    private bool _syncing;
    private bool _hideSummaryInDemo;
    private bool _hideStudentInfoInDemo;

    public GradingMarkSettingsViewModel(
        GradingPolicy? initialPolicy = null,
        GradingMarkStyle? initialStyle = null,
        bool saveAsDefault = false,
        bool renderPreviewBitmap = true,
        EssayEvaluationEditorViewModel? essayEditor = null,
        bool openEssayTabInitially = false)
    {
        _policy = initialPolicy ?? GradingPolicy.Default;
        _markStyle = initialStyle ?? GradingMarkStyle.Default;
        _saveAsDefault = saveAsDefault;
        _renderPreviewBitmap = renderPreviewBitmap;
        _essayEditor = essayEditor;
        _isEssayTabSelected = openEssayTabInitially && essayEditor is not null;
        RebuildPreview();
    }

    public EssayEvaluationEditorViewModel? EssayEditor => _essayEditor;

    /// <summary>仅当当前批次识别并批改到作文题时才开放「作文评价留痕」页签。</summary>
    public bool HasEssayEditor => _essayEditor is not null;

    public bool IsEssayTabSelected
    {
        get => _isEssayTabSelected && HasEssayEditor;
        private set
        {
            var next = value && HasEssayEditor;
            if (!SetProperty(ref _isEssayTabSelected, next)) return;
            OnPropertyChanged(nameof(IsRegularTabSelected));
        }
    }

    public bool IsRegularTabSelected => !IsEssayTabSelected;

    public void SelectRegularTab() => IsEssayTabSelected = false;
    public void SelectEssayTab() { if (HasEssayEditor) IsEssayTabSelected = true; }

    public GradingPolicy Policy => _policy;

    public GradingMarkStyle MarkStyle => _markStyle;

    public bool SaveAsDefault
    {
        get => _saveAsDefault;
        set => SetProperty(ref _saveAsDefault, value);
    }

    public Bitmap? DemoPreview
    {
        get => _demoPreview;
        private set
        {
            var old = _demoPreview;
            if (!SetProperty(ref _demoPreview, value)) return;
            old?.Dispose();
        }
    }

    public string SummaryLine => $"{_markStyle.Summary()}  |  {_policy.Summary()}";

    public string TodaySampleText => $"在留痕汇总下方标注批改日期，如 {DateTimeOffset.Now:yyyy.MM.dd}";

    // ---------------- 总分展示制式（4 张卡片） ----------------

    public bool IsSummaryScore => _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Score;
    public bool IsSummaryRate => _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Rate;
    public bool IsSummaryGrade => _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Grade;
    public bool IsSummaryNone => _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.None;

    public void SetSummaryDisplayMode(GradingSummaryDisplayMode mode)
    {
        if (!_markStyle.HasCustomSummaryItems && _markStyle.SummaryDisplayMode == mode) return;
        _markStyle = _markStyle with
        {
            SummaryDisplayMode = mode,
            ShowSummaryScore = false,
            ShowSummaryGrade = false,
            ShowSummaryWrongCount = false,
            ShowSummaryAccuracyRate = false,
            ShowSummaryScoreRate = false,
        };
        RaiseAllAndRefresh();
    }

    // ---------------- 学生基础信息（多选，正面统一位置可拖动） ----------------

    public bool ShowStudentName
    {
        get => _markStyle.ShowStudentName;
        set
        {
            if (_markStyle.ShowStudentName == value) return;
            _markStyle = _markStyle with { ShowStudentName = value };
            RaiseAllAndRefresh();
        }
    }

    public bool ShowStudentNumber
    {
        get => _markStyle.ShowStudentNumber;
        set
        {
            if (_markStyle.ShowStudentNumber == value) return;
            _markStyle = _markStyle with { ShowStudentNumber = value };
            RaiseAllAndRefresh();
        }
    }

    // ---------------- 作业汇总信息（多选，正面统一位置可拖动） ----------------

    public bool EffectiveShowSummaryScore => _markStyle.HasCustomSummaryItems
        ? _markStyle.ShowSummaryScore
        : _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Score;

    public bool EffectiveShowSummaryGrade => _markStyle.HasCustomSummaryItems
        ? _markStyle.ShowSummaryGrade
        : _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Grade;

    public bool EffectiveShowSummaryScoreRate => _markStyle.HasCustomSummaryItems
        ? _markStyle.ShowSummaryScoreRate
        : _markStyle.SummaryDisplayMode == GradingSummaryDisplayMode.Rate;

    public bool ShowSummaryWrongCount => _markStyle.ShowSummaryWrongCount;
    public bool ShowSummaryAccuracyRate => _markStyle.ShowSummaryAccuracyRate;
    public bool ShowProcessGradingFrame => _markStyle.ShowProcessGradingFrame;
    public bool ShowMainQuestionScore => _markStyle.ShowMainQuestionScore;
    public bool ShowSubQuestionScore => _markStyle.ShowSubQuestionScore;

    public void ToggleSummaryScore() => UpdateSummaryMultiFlags(score: !EffectiveShowSummaryScore);
    public void ToggleSummaryGrade() => UpdateSummaryMultiFlags(grade: !EffectiveShowSummaryGrade);
    public void ToggleSummaryWrongCount() => UpdateSummaryMultiFlags(wrongCount: !_markStyle.ShowSummaryWrongCount);
    public void ToggleSummaryAccuracyRate() => UpdateSummaryMultiFlags(accuracyRate: !_markStyle.ShowSummaryAccuracyRate);
    public void ToggleSummaryScoreRate() => UpdateSummaryMultiFlags(scoreRate: !EffectiveShowSummaryScoreRate);

    private void UpdateSummaryMultiFlags(
        bool? score = null, bool? grade = null, bool? wrongCount = null,
        bool? accuracyRate = null, bool? scoreRate = null)
    {
        var s = score ?? EffectiveShowSummaryScore;
        var g = grade ?? EffectiveShowSummaryGrade;
        var w = wrongCount ?? _markStyle.ShowSummaryWrongCount;
        var a = accuracyRate ?? _markStyle.ShowSummaryAccuracyRate;
        var r = scoreRate ?? EffectiveShowSummaryScoreRate;

        var primaryMode = s ? GradingSummaryDisplayMode.Score
            : r ? GradingSummaryDisplayMode.Rate
            : g ? GradingSummaryDisplayMode.Grade
            : GradingSummaryDisplayMode.None;

        _markStyle = _markStyle with
        {
            SummaryDisplayMode = primaryMode,
            ShowSummaryScore = s,
            ShowSummaryGrade = g,
            ShowSummaryWrongCount = w,
            ShowSummaryAccuracyRate = a,
            ShowSummaryScoreRate = r,
        };
        RaiseAllAndRefresh();
    }

    public void ToggleStudentName() => ShowStudentName = !ShowStudentName;
    public void ToggleStudentNumber() => ShowStudentNumber = !ShowStudentNumber;
    public void ToggleGradedDate() => ShowGradedDate = !ShowGradedDate;

    public void ToggleProcessGradingFrame()
    {
        _markStyle = _markStyle with { ShowProcessGradingFrame = !_markStyle.ShowProcessGradingFrame };
        RaiseAllAndRefresh();
    }

    public void ToggleProcessErrorReason() => ShowSubjectiveErrorReason = !ShowSubjectiveErrorReason;

    public void ToggleMainQuestionScore()
    {
        _markStyle = _markStyle with { ShowMainQuestionScore = !_markStyle.ShowMainQuestionScore };
        RaiseAllAndRefresh();
    }

    public void ToggleSubQuestionScore()
    {
        _markStyle = _markStyle with { ShowSubQuestionScore = !_markStyle.ShowSubQuestionScore };
        RaiseAllAndRefresh();
    }

    // ---------------- 等级设置（内联可编辑） ----------------

    private bool _isGradeEditorOpen;
    public bool IsGradeEditorOpen
    {
        get => _isGradeEditorOpen;
        set => SetProperty(ref _isGradeEditorOpen, value);
    }

    public void ToggleGradeEditor() => IsGradeEditorOpen = !IsGradeEditorOpen;

    public string GradeThresholdSummary
    {
        get
        {
            var tiers = _markStyle.EffectiveGradeThresholds;
            return string.Join(" / ", tiers.Take(4).Select(t => $"{t.Label}≥{t.MinPercent:0}%"));
        }
    }

    public string GradeLabel0 { get => GetTierLabel(0); set => SetTierLabel(0, value); }
    public string GradeLabel1 { get => GetTierLabel(1); set => SetTierLabel(1, value); }
    public string GradeLabel2 { get => GetTierLabel(2); set => SetTierLabel(2, value); }
    public string GradeLabel3 { get => GetTierLabel(3); set => SetTierLabel(3, value); }
    public string GradeLabel4 { get => GetTierLabel(4); set => SetTierLabel(4, value); }

    public decimal GradeMin0 { get => (decimal)GetTierMin(0); set => SetTierMin(0, (double)value); }
    public decimal GradeMin1 { get => (decimal)GetTierMin(1); set => SetTierMin(1, (double)value); }
    public decimal GradeMin2 { get => (decimal)GetTierMin(2); set => SetTierMin(2, (double)value); }
    public decimal GradeMin3 { get => (decimal)GetTierMin(3); set => SetTierMin(3, (double)value); }

    private IReadOnlyList<GradingGradeThreshold> EditableTiers()
    {
        var cur = _markStyle.EffectiveGradeThresholds.ToList();
        var defaults = GradingGradeThreshold.DefaultSet;
        while (cur.Count < 5)
            cur.Add(defaults[cur.Count]);
        return cur;
    }

    private string GetTierLabel(int idx) => EditableTiers()[idx].Label;
    private double GetTierMin(int idx) => EditableTiers()[idx].MinPercent;

    private void SetTierLabel(int idx, string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        var list = EditableTiers().ToList();
        if (string.Equals(list[idx].Label, trimmed, StringComparison.Ordinal)) return;
        list[idx] = list[idx] with { Label = trimmed };
        _markStyle = _markStyle with { GradeThresholds = list };
        RaiseAllAndRefresh();
    }

    private void SetTierMin(int idx, double value)
    {
        var clamped = Math.Clamp(Math.Round(value, 1), 0d, 100d);
        var list = EditableTiers().ToList();
        if (Math.Abs(list[idx].MinPercent - clamped) < 0.01d) return;
        list[idx] = list[idx] with { MinPercent = clamped };
        _markStyle = _markStyle with { GradeThresholds = list };
        RaiseAllAndRefresh();
    }

    public void ApplyLetterGradesPreset()
    {
        _markStyle = _markStyle with
        {
            GradeThresholds =
            [
                new("A", 90d),
                new("B", 80d),
                new("C", 70d),
                new("D", 60d),
                new("E", 0d),
            ],
        };
        RaiseAllAndRefresh();
    }

    public void ResetGradeThresholds()
    {
        _markStyle = _markStyle with { GradeThresholds = null };
        RaiseAllAndRefresh();
    }

    // ---------------- 对 / 半对 / 错 笔迹与颜色 ----------------

    public CorrectMarkStroke CorrectStroke => _markStyle.CorrectStroke;
    public GradingMarkColor CorrectColor => _markStyle.CorrectColor;
    public PartialMarkStroke PartialStroke => _markStyle.PartialStroke;
    public GradingMarkColor PartialColor => _markStyle.PartialColor;
    public IncorrectMarkStroke IncorrectStroke => _markStyle.IncorrectStroke;
    public GradingMarkColor IncorrectColor => _markStyle.IncorrectColor;

    public bool IsCorrectClassic => CorrectStroke == CorrectMarkStroke.ClassicCheck;
    public bool IsCorrectSoft => CorrectStroke == CorrectMarkStroke.SoftCheck;
    public bool IsCorrectCrisp => CorrectStroke == CorrectMarkStroke.CrispCheck;
    public bool IsCorrectRed => CorrectColor == GradingMarkColor.Red;
    public bool IsCorrectCoral => CorrectColor == GradingMarkColor.Coral;
    public bool IsCorrectGreen => CorrectColor == GradingMarkColor.Green;
    public bool IsCorrectBlue => CorrectColor == GradingMarkColor.Blue;

    public bool IsPartialCheckSlash => PartialStroke == PartialMarkStroke.CheckSlash;
    public bool IsPartialSlashOnly => PartialStroke == PartialMarkStroke.SlashOnly;
    public bool IsPartialHalfCheck => PartialStroke == PartialMarkStroke.HalfCheck;
    public bool IsPartialRed => PartialColor == GradingMarkColor.Red;
    public bool IsPartialCoral => PartialColor == GradingMarkColor.Coral;
    public bool IsPartialGreen => PartialColor == GradingMarkColor.Green;
    public bool IsPartialBlue => PartialColor == GradingMarkColor.Blue;

    public bool IsIncorrectCross => IncorrectStroke == IncorrectMarkStroke.Cross;
    public bool IsIncorrectCircle => IncorrectStroke == IncorrectMarkStroke.Circle;
    public bool IsIncorrectBackslash => IncorrectStroke == IncorrectMarkStroke.Backslash;
    public bool IsIncorrectRed => IncorrectColor == GradingMarkColor.Red;
    public bool IsIncorrectCoral => IncorrectColor == GradingMarkColor.Coral;
    public bool IsIncorrectGreen => IncorrectColor == GradingMarkColor.Green;
    public bool IsIncorrectBlue => IncorrectColor == GradingMarkColor.Blue;

    public void SetCorrectStroke(CorrectMarkStroke stroke) { _markStyle = _markStyle with { CorrectStroke = stroke }; RaiseAllAndRefresh(); }
    public void SetCorrectColor(GradingMarkColor color) { _markStyle = _markStyle with { CorrectColor = color }; RaiseAllAndRefresh(); }
    public void SetPartialStroke(PartialMarkStroke stroke) { _markStyle = _markStyle with { PartialStroke = stroke }; RaiseAllAndRefresh(); }
    public void SetPartialColor(GradingMarkColor color) { _markStyle = _markStyle with { PartialColor = color }; RaiseAllAndRefresh(); }
    public void SetIncorrectStroke(IncorrectMarkStroke stroke) { _markStyle = _markStyle with { IncorrectStroke = stroke }; RaiseAllAndRefresh(); }
    public void SetIncorrectColor(GradingMarkColor color) { _markStyle = _markStyle with { IncorrectColor = color }; RaiseAllAndRefresh(); }

    public GradingChoiceMarkMode ChoiceMarkMode => _markStyle.ChoiceMarkMode;
    public bool IsChoiceColorBox => ChoiceMarkMode == GradingChoiceMarkMode.ColorBox;
    public bool IsChoicePenStroke => ChoiceMarkMode == GradingChoiceMarkMode.PenStroke;
    public void SetChoiceMarkMode(GradingChoiceMarkMode mode)
    {
        if (_markStyle.ChoiceMarkMode == mode) return;
        _markStyle = _markStyle with { ChoiceMarkMode = mode };
        RaiseAllAndRefresh();
    }

    public void ApplyClassicRedPreset()
    {
        _markStyle = GradingMarkStyle.ClassicRed with
        {
            SummaryAnchorX = _markStyle.SummaryAnchorX,
            SummaryAnchorY = _markStyle.SummaryAnchorY,
            SummaryScale = _markStyle.SummaryScale,
            StudentInfoAnchorX = _markStyle.StudentInfoAnchorX,
            StudentInfoAnchorY = _markStyle.StudentInfoAnchorY,
            StudentInfoScale = _markStyle.StudentInfoScale,
            GradeThresholds = _markStyle.GradeThresholds,
        };
        _policy = new GradingPolicy(
            GradingSubjectiveStrategy.ByStep,
            GradingObjectiveWrongMark.ShowCorrectAnswer,
            GradingSubjectiveWrongMark.ShowErrorReason,
            GradingScoreCalloutMode.DeductedPoints);
        RaiseAllAndRefresh();
    }

    public void ResetToDefault()
    {
        _policy = GradingPolicy.Default;
        _markStyle = GradingMarkStyle.Default;
        RaiseAllAndRefresh();
    }

    public void SetSummaryAnchor(double? anchorX, double? anchorY)
    {
        var next = _markStyle.WithSummaryAnchor(anchorX, anchorY);
        if (Nullable.Equals(next.SummaryAnchorX, _markStyle.SummaryAnchorX) &&
            Nullable.Equals(next.SummaryAnchorY, _markStyle.SummaryAnchorY))
            return;
        _markStyle = next;
        RaiseAllAndRefresh();
    }

    public void SetSummaryPlacement(double? anchorX, double? anchorY, double? scale)
    {
        var next = _markStyle.WithSummaryPlacement(anchorX, anchorY, scale);
        if (Nullable.Equals(next.SummaryAnchorX, _markStyle.SummaryAnchorX) &&
            Nullable.Equals(next.SummaryAnchorY, _markStyle.SummaryAnchorY) &&
            Nullable.Equals(next.SummaryScale, _markStyle.SummaryScale))
            return;
        _markStyle = next;
        RaiseAllAndRefresh();
    }

    public void ResetSummaryAnchor() => SetSummaryPlacement(null, null, null);

    public void SetStudentInfoAnchor(double? anchorX, double? anchorY)
    {
        var next = _markStyle.WithStudentInfoAnchor(anchorX, anchorY);
        if (Nullable.Equals(next.StudentInfoAnchorX, _markStyle.StudentInfoAnchorX) &&
            Nullable.Equals(next.StudentInfoAnchorY, _markStyle.StudentInfoAnchorY))
            return;
        _markStyle = next;
        RaiseAllAndRefresh();
    }

    public void SetStudentInfoPlacement(double? anchorX, double? anchorY, double? scale)
    {
        var next = _markStyle.WithStudentInfoPlacement(anchorX, anchorY, scale);
        if (Nullable.Equals(next.StudentInfoAnchorX, _markStyle.StudentInfoAnchorX) &&
            Nullable.Equals(next.StudentInfoAnchorY, _markStyle.StudentInfoAnchorY) &&
            Nullable.Equals(next.StudentInfoScale, _markStyle.StudentInfoScale))
            return;
        _markStyle = next;
        RaiseAllAndRefresh();
    }

    public void ResetStudentInfoAnchor() => SetStudentInfoPlacement(null, null, null);

    // ---------------- 留痕信息开关 ----------------

    public bool ShowObjectiveCorrectAnswer
    {
        get => _markStyle.ShowObjectiveCorrectAnswer;
        set
        {
            if (_syncing || _markStyle.ShowObjectiveCorrectAnswer == value) return;
            _syncing = true;
            try
            {
                _markStyle = _markStyle with { ShowObjectiveCorrectAnswer = value };
                _policy = _policy with
                {
                    ObjectiveWrongMark = value
                        ? GradingObjectiveWrongMark.ShowCorrectAnswer
                        : GradingObjectiveWrongMark.VerdictOnly,
                };
                RaiseAllAndRefresh();
            }
            finally { _syncing = false; }
        }
    }

    public bool ShowSubjectiveErrorReason
    {
        get => _markStyle.ShowSubjectiveErrorReason;
        set
        {
            if (_syncing || _markStyle.ShowSubjectiveErrorReason == value) return;
            _syncing = true;
            try
            {
                _markStyle = _markStyle with { ShowSubjectiveErrorReason = value };
                if (value)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.ShowErrorReason };
                else if (_policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowErrorReason)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.VerdictOnly };
                RaiseAllAndRefresh();
            }
            finally { _syncing = false; }
        }
    }

    public bool ShowStepScores
    {
        get => _markStyle.ShowStepScores;
        set
        {
            if (_syncing || _markStyle.ShowStepScores == value) return;
            _syncing = true;
            try
            {
                _markStyle = _markStyle with { ShowStepScores = value };
                if (value)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.ShowStepScoreBreakdown };
                else if (_policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowStepScoreBreakdown)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.VerdictOnly };
                RaiseAllAndRefresh();
            }
            finally { _syncing = false; }
        }
    }

    public bool ShowSubjectiveCorrectAnswer
    {
        get => _markStyle.ShowSubjectiveCorrectAnswer;
        set
        {
            if (_syncing || _markStyle.ShowSubjectiveCorrectAnswer == value) return;
            _syncing = true;
            try
            {
                _markStyle = _markStyle with { ShowSubjectiveCorrectAnswer = value };
                if (value)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.ShowCorrectAnswer };
                else if (_policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowCorrectAnswer)
                    _policy = _policy with { SubjectiveWrongMark = GradingSubjectiveWrongMark.VerdictOnly };
                RaiseAllAndRefresh();
            }
            finally { _syncing = false; }
        }
    }

    public bool ShowGradedDate
    {
        get => _markStyle.ShowGradedDate;
        set
        {
            if (_markStyle.ShowGradedDate == value) return;
            _markStyle = _markStyle with { ShowGradedDate = value };
            RaiseAllAndRefresh();
        }
    }

    // ---------------- 批改配置单选组 ----------------

    public bool IsStrategyByStep => _policy.SubjectiveStrategy == GradingSubjectiveStrategy.ByStep;
    public bool IsStrategyByAnswer => _policy.SubjectiveStrategy == GradingSubjectiveStrategy.ByAnswer;

    public bool IsObjectiveVerdictOnly => _policy.ObjectiveWrongMark == GradingObjectiveWrongMark.VerdictOnly;
    public bool IsObjectiveShowAnswer => _policy.ObjectiveWrongMark == GradingObjectiveWrongMark.ShowCorrectAnswer;

    public bool IsSubjectiveVerdictOnly => _policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.VerdictOnly;
    public bool IsSubjectiveShowReason => _policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowErrorReason;
    public bool IsSubjectiveShowSteps => _policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowStepScoreBreakdown;
    public bool IsSubjectiveShowAnswer => _policy.SubjectiveWrongMark == GradingSubjectiveWrongMark.ShowCorrectAnswer;

    public bool IsCalloutNone => _policy.ScoreCalloutMode == GradingScoreCalloutMode.None;
    public bool IsCalloutEarned => _policy.ScoreCalloutMode == GradingScoreCalloutMode.EarnedPoints;
    public bool IsCalloutDeducted => _policy.ScoreCalloutMode == GradingScoreCalloutMode.DeductedPoints;

    public void SetSubjectiveStrategy(GradingSubjectiveStrategy strategy)
    {
        if (_policy.SubjectiveStrategy == strategy) return;
        _policy = _policy with { SubjectiveStrategy = strategy };
        RaiseAllAndRefresh();
    }

    public void SetObjectiveWrongMark(GradingObjectiveWrongMark mode)
    {
        if (_policy.ObjectiveWrongMark == mode) return;
        _policy = _policy with { ObjectiveWrongMark = mode };
        _markStyle = _markStyle with
        {
            ShowObjectiveCorrectAnswer = mode == GradingObjectiveWrongMark.ShowCorrectAnswer,
        };
        RaiseAllAndRefresh();
    }

    public void SetSubjectiveWrongMark(GradingSubjectiveWrongMark mode)
    {
        if (_policy.SubjectiveWrongMark == mode) return;
        _policy = _policy with { SubjectiveWrongMark = mode };
        _markStyle = _markStyle with
        {
            ShowSubjectiveErrorReason = mode == GradingSubjectiveWrongMark.ShowErrorReason,
            ShowStepScores = mode == GradingSubjectiveWrongMark.ShowStepScoreBreakdown,
            ShowSubjectiveCorrectAnswer = mode == GradingSubjectiveWrongMark.ShowCorrectAnswer,
        };
        RaiseAllAndRefresh();
    }

    public void SetScoreCalloutMode(GradingScoreCalloutMode mode)
    {
        if (_policy.ScoreCalloutMode == mode) return;
        _policy = _policy with { ScoreCalloutMode = mode };
        _markStyle = _markStyle with { ScoreCalloutMode = mode };
        RaiseAllAndRefresh();
    }

    public GradingMarkSettingsResult BuildResult() =>
        new(_policy, _markStyle, SaveAsDefault, _essayEditor?.Settings);

    public void Dispose()
    {
        var old = _demoPreview;
        _demoPreview = null;
        old?.Dispose();
        _essayEditor?.Dispose();
    }

    private void RaiseAllAndRefresh()
    {
        OnPropertyChanged(string.Empty);
        RebuildPreview();
    }

    public const int DemoWidth = 840;
    public const int DemoHeight = 1080;

    /// <summary>拖动或缩放演示卷角标期间临时隐藏底图对应印章，由浮层位图实时跟随光标移动与缩放。</summary>
    public void SetDemoBadgeDragHide(bool hideSummary, bool hideStudentInfo)
    {
        if (_hideSummaryInDemo == hideSummary && _hideStudentInfoInDemo == hideStudentInfo) return;
        _hideSummaryInDemo = hideSummary;
        _hideStudentInfoInDemo = hideStudentInfo;
        RebuildPreview();
    }

    private void RebuildPreview()
    {
        if (!_renderPreviewBitmap) return;
        using var sk = GradingMarkDemoRenderer.RenderDemoSheet(
            _markStyle, DateTimeOffset.Now, width: DemoWidth, height: DemoHeight,
            showSummaryBadge: !_hideSummaryInDemo, showStudentInfo: !_hideStudentInfoInDemo);
        DemoPreview = GradingPreviewBitmap.ToBitmap(sk);
    }
}
