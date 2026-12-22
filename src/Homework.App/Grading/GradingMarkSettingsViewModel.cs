using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Homework.Core.Grading;

namespace Homework.App.Grading;

/// <summary>「留痕与批改设置」弹窗结果。</summary>
public sealed record GradingMarkSettingsResult(
    GradingPolicy Policy,
    GradingMarkStyle MarkStyle,
    bool SaveAsDefault);

/// <summary>
/// 「留痕与批改设置」弹窗的视图模型：维护批改配置（解答题批改/错题标记/留痕给分）与
/// 卷面留痕样式（展示制式/对错笔迹与配色/批改日期），任一改动实时重渲染演示卷。
/// </summary>
public sealed class GradingMarkSettingsViewModel : ObservableObject, IDisposable
{
    private readonly bool _renderPreviewBitmap;
    private GradingPolicy _policy;
    private GradingMarkStyle _markStyle;
    private bool _saveAsDefault;
    private Bitmap? _demoPreview;
    private bool _syncing;

    public GradingMarkSettingsViewModel(
        GradingPolicy? initialPolicy = null,
        GradingMarkStyle? initialStyle = null,
        bool saveAsDefault = false,
        bool renderPreviewBitmap = true)
    {
        _policy = initialPolicy ?? GradingPolicy.Default;
        _markStyle = initialStyle ?? GradingMarkStyle.Default;
        _saveAsDefault = saveAsDefault;
        _renderPreviewBitmap = renderPreviewBitmap;
        RebuildPreview();
    }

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
        if (_markStyle.SummaryDisplayMode == mode) return;
        _markStyle = _markStyle with { SummaryDisplayMode = mode };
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

    public void ApplyClassicRedPreset()
    {
        _markStyle = GradingMarkStyle.ClassicRed;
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

    public GradingMarkSettingsResult BuildResult() => new(_policy, _markStyle, SaveAsDefault);

    public void Dispose()
    {
        var old = _demoPreview;
        _demoPreview = null;
        old?.Dispose();
    }

    private void RaiseAllAndRefresh()
    {
        OnPropertyChanged(string.Empty);
        RebuildPreview();
    }

    private void RebuildPreview()
    {
        if (!_renderPreviewBitmap) return;
        using var sk = GradingMarkDemoRenderer.RenderDemoSheet(_markStyle, DateTimeOffset.Now, width: 840, height: 1080);
        DemoPreview = GradingPreviewBitmap.ToBitmap(sk);
    }
}
