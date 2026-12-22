using Avalonia.Media;
using Homework.Core.Grading;
using Homework.Core.Recognition;

namespace Homework.App.Grading;

/// <summary>
/// 辑册批改可视化共用的纸墨语义色板：直接继承知微 / 分晓的设计令牌，
/// 避免各控件和卡片各写一套散色值。
/// </summary>
internal static class GradingPalette
{
    public static readonly Color MossColor = Color.Parse("#5A7A4B");
    public static readonly Color MossWashColor = Color.Parse("#EFF4EC");
    public static readonly Color MossLineColor = Color.Parse("#B8CCA9");
    public static readonly Color MossDeepColor = Color.Parse("#446038");

    public static readonly Color AccentColor = Color.Parse("#D97757");
    public static readonly Color AccentDeepColor = Color.Parse("#A34A36");
    public static readonly Color AccentWashColor = Color.Parse("#FBE4D7");
    public static readonly Color AccentLineColor = Color.Parse("#E3A991");

    public static readonly Color CrimsonColor = Color.Parse("#C83C32");
    public static readonly Color CrimsonWashColor = Color.Parse("#FDF1EC");
    public static readonly Color CrimsonLineColor = Color.Parse("#E7B5AE");

    public static readonly Color StoneColor = Color.Parse("#85806F");
    public static readonly Color StoneWashColor = Color.Parse("#F4F2EC");
    public static readonly Color StoneLineColor = Color.Parse("#D6D1C4");

    public static readonly Color InkColor = Color.Parse("#141413");
    public static readonly Color InkSoftColor = Color.Parse("#3D3B36");
    public static readonly Color PaperColor = Color.Parse("#FAF9F5");
    public static readonly Color PaperDeepColor = Color.Parse("#EAE6DA");
    public static readonly Color CardColor = Color.Parse("#FFFFFF");
    public static readonly Color LineColor = Color.Parse("#E7E3D8");

    public static readonly IBrush MossBrush = new SolidColorBrush(MossColor);
    public static readonly IBrush MossWashBrush = new SolidColorBrush(MossWashColor);
    public static readonly IBrush MossLineBrush = new SolidColorBrush(MossLineColor);
    public static readonly IBrush MossDeepBrush = new SolidColorBrush(MossDeepColor);

    public static readonly IBrush AccentBrush = new SolidColorBrush(AccentColor);
    public static readonly IBrush AccentDeepBrush = new SolidColorBrush(AccentDeepColor);
    public static readonly IBrush AccentWashBrush = new SolidColorBrush(AccentWashColor);
    public static readonly IBrush AccentLineBrush = new SolidColorBrush(AccentLineColor);

    public static readonly IBrush CrimsonBrush = new SolidColorBrush(CrimsonColor);
    public static readonly IBrush CrimsonWashBrush = new SolidColorBrush(CrimsonWashColor);
    public static readonly IBrush CrimsonLineBrush = new SolidColorBrush(CrimsonLineColor);

    public static readonly IBrush StoneBrush = new SolidColorBrush(StoneColor);
    public static readonly IBrush StoneWashBrush = new SolidColorBrush(StoneWashColor);
    public static readonly IBrush StoneLineBrush = new SolidColorBrush(StoneLineColor);

    public static readonly IBrush InkBrush = new SolidColorBrush(InkColor);
    public static readonly IBrush InkSoftBrush = new SolidColorBrush(InkSoftColor);
    public static readonly IBrush PaperBrush = new SolidColorBrush(PaperColor);
    public static readonly IBrush PaperDeepBrush = new SolidColorBrush(PaperDeepColor);
    public static readonly IBrush CardBrush = new SolidColorBrush(CardColor);
    public static readonly IBrush LineBrush = new SolidColorBrush(LineColor);
    public static readonly IBrush SelectedCardBrush = new SolidColorBrush(Color.Parse("#FFF8F2"));

    public static Color VerdictColor(GradingVerdict verdict, bool needsManualReview, bool unstable = false)
    {
        if (needsManualReview || verdict == GradingVerdict.Unreadable) return AccentColor;
        if (unstable) return StoneColor;
        return verdict switch
        {
            GradingVerdict.Correct => MossColor,
            GradingVerdict.Incorrect => CrimsonColor,
            GradingVerdict.Partial => AccentColor,
            _ => StoneColor,
        };
    }

    public static IBrush VerdictSolidBrush(GradingVerdict verdict, bool needsManualReview, bool unstable = false)
    {
        if (needsManualReview || verdict == GradingVerdict.Unreadable) return AccentBrush;
        if (unstable) return StoneBrush;
        return verdict switch
        {
            GradingVerdict.Correct => MossBrush,
            GradingVerdict.Incorrect => CrimsonBrush,
            GradingVerdict.Partial => AccentBrush,
            _ => StoneBrush,
        };
    }

    public static IBrush VerdictPillBackground(GradingVerdict verdict, bool needsManualReview, bool unstable = false)
    {
        if (needsManualReview || verdict == GradingVerdict.Unreadable) return AccentWashBrush;
        if (unstable) return StoneWashBrush;
        return verdict switch
        {
            GradingVerdict.Correct => MossWashBrush,
            GradingVerdict.Incorrect => CrimsonWashBrush,
            GradingVerdict.Partial => AccentWashBrush,
            _ => StoneWashBrush,
        };
    }

    public static IBrush VerdictPillForeground(GradingVerdict verdict, bool needsManualReview, bool unstable = false)
    {
        if (needsManualReview || verdict == GradingVerdict.Unreadable) return AccentDeepBrush;
        if (unstable) return InkSoftBrush;
        return verdict switch
        {
            GradingVerdict.Correct => MossDeepBrush,
            GradingVerdict.Incorrect => CrimsonBrush,
            GradingVerdict.Partial => AccentDeepBrush,
            _ => StoneBrush,
        };
    }

    public static IBrush ConfidenceBrush(double confidence) =>
        confidence >= 0.8d ? MossBrush
        : confidence >= 0.6d ? AccentBrush
        : CrimsonBrush;
}

/// <summary>画布交互叠加层的一道已批题：题号、题面与对应判定结果。</summary>
public sealed record GradingCanvasItem(string QuestionId, string Label, GradingResult Result);

/// <summary>画布上正在接受 AI 实时批改的当前题：位置框、题号与序号。</summary>
public sealed record GradingCanvasActiveQuestion(
    string QuestionId,
    string Label,
    NormalizedRect Rect,
    int PageOrdinal,
    int PageCount,
    int QuestionOrdinal,
    int QuestionCount);

/// <summary>整批 AI 批改正常结束后的结果摘要，供完成横幅展示。</summary>
public sealed record GradingCompletionSummary(
    int PageCount,
    int QuestionCount,
    TimeSpan Elapsed,
    GradingVerdictBreakdown Breakdown,
    int TimeoutCount = 0,
    int ServiceErrorCount = 0)
{
    public string Headline => $"完成 {PageCount} 页 · {QuestionCount} 题";

    public string ElapsedText => Elapsed.TotalSeconds < 60
        ? $"用时 {Math.Max(0.1, Elapsed.TotalSeconds):0.0} 秒"
        : $"用时 {(int)Elapsed.TotalMinutes} 分 {Elapsed.Seconds:00} 秒";

    public string AccuracyText => $"正确率 {Breakdown.AccuracyText}";

    public bool HasManualReview => Breakdown.ManualReviewCount > 0;

    public string ReviewActionText => $"审查待复核 ({Breakdown.ManualReviewCount} 题)";

    public int TotalServiceErrorCount => Math.Max(ServiceErrorCount, TimeoutCount);

    public int OtherServiceErrorCount => Math.Max(0, TotalServiceErrorCount - TimeoutCount);

    public bool HasTimeoutErrors => TimeoutCount > 0;

    public bool HasServiceErrors => TotalServiceErrorCount > 0;

    public string TimeoutAgentActionText => TimeoutCount > 0
        ? $"总 Agent 解决超时 ({TimeoutCount} 题)"
        : $"总 Agent 处理异常 ({TotalServiceErrorCount} 题)";

    public string BreakdownText
    {
        get
        {
            var head = $"全对 {Breakdown.Correct} · 部分对 {Breakdown.Partial} · 有错 {Breakdown.Incorrect}";
            if (TotalServiceErrorCount == 0)
            {
                return Breakdown.Blank + Breakdown.Unreadable > 0
                    ? $"{head} · 空白/待审 {Breakdown.Blank + Breakdown.Unreadable}"
                    : head;
            }

            var parts = new List<string> { head };
            if (TimeoutCount > 0) parts.Add($"请求超时 {TimeoutCount}");
            if (OtherServiceErrorCount > 0) parts.Add($"服务异常 {OtherServiceErrorCount}");
            var remainingOther = Math.Max(0, Breakdown.Blank + Breakdown.Unreadable - TotalServiceErrorCount);
            if (remainingOther > 0) parts.Add($"空白/看不清 {remainingOther}");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>进度表顶部的高频错题 / 待审查芯片。</summary>
public sealed record BatchHotspotViewModel(
    string QuestionId,
    string Label,
    int GradedCount,
    int IncorrectCount,
    int PartialCount,
    int ManualReviewCount)
{
    public string Display
    {
        get
        {
            var parts = new List<string>();
            if (IncorrectCount > 0) parts.Add($"错 {IncorrectCount}");
            if (PartialCount > 0) parts.Add($"半对 {PartialCount}");
            if (ManualReviewCount > 0) parts.Add($"审 {ManualReviewCount}");
            return parts.Count == 0
                ? $"第 {QuestionId} 题"
                : $"第 {QuestionId} 题 · {string.Join(" / ", parts)}";
        }
    }

    public string ToolTipText =>
        $"点击进入按题批「第 {QuestionId} 题」（共 {GradedCount} 份已批：错 {IncorrectCount}、部分对 {PartialCount}、待人工审查 {ManualReviewCount}）";
}
