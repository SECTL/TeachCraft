using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Homework.Core.Grading;

namespace Homework.App.Grading;

public sealed partial class EssayEvaluationEditorPanel : UserControl
{
    public EssayEvaluationEditorPanel()
    {
        InitializeComponent();
    }

    private EssayEvaluationEditorViewModel? Vm => DataContext as EssayEvaluationEditorViewModel;

    private void OnSelectBackPrintMode(object? sender, RoutedEventArgs e) => Vm?.SetPrintMode(EssayPrintMode.OriginalPaperBack);
    private void OnSelectBlankPaperMode(object? sender, RoutedEventArgs e) => Vm?.SetPrintMode(EssayPrintMode.BlankPaper);

    private void OnPaperMatchOriginal(object? sender, RoutedEventArgs e) => Vm?.SetBlankPaperSize(EssayBlankPaperSize.MatchOriginal);
    private void OnPaperA3(object? sender, RoutedEventArgs e) => Vm?.SetBlankPaperSize(EssayBlankPaperSize.A3);
    private void OnPaperA4(object? sender, RoutedEventArgs e) => Vm?.SetBlankPaperSize(EssayBlankPaperSize.A4);
    private void OnPaperK8(object? sender, RoutedEventArgs e) => Vm?.SetBlankPaperSize(EssayBlankPaperSize.K8);
    private void OnPaperK16(object? sender, RoutedEventArgs e) => Vm?.SetBlankPaperSize(EssayBlankPaperSize.K16);

    private void OnScoreGrade(object? sender, RoutedEventArgs e) => Vm?.SetScoreDisplayMode(EssayScoreDisplayMode.Grade);
    private void OnScorePoints(object? sender, RoutedEventArgs e) => Vm?.SetScoreDisplayMode(EssayScoreDisplayMode.Score);
    private void OnScoreBoth(object? sender, RoutedEventArgs e) => Vm?.SetScoreDisplayMode(EssayScoreDisplayMode.ScoreAndGrade);

    private void OnDensityStandard(object? sender, RoutedEventArgs e) => Vm?.SetDensity(EssayLayoutDensity.Standard);
    private void OnDensityCompact(object? sender, RoutedEventArgs e) => Vm?.SetDensity(EssayLayoutDensity.Compact);

    private void OnToggleOverallComment(object? sender, RoutedEventArgs e) => Vm?.ToggleOverallComment();
    private void OnToggleDimensions(object? sender, RoutedEventArgs e) => Vm?.ToggleDimensions();
    private void OnToggleStrengths(object? sender, RoutedEventArgs e) => Vm?.ToggleStrengths();
    private void OnToggleRevisionSuggestions(object? sender, RoutedEventArgs e) => Vm?.ToggleRevisionSuggestions();
    private void OnToggleWordCorrections(object? sender, RoutedEventArgs e) => Vm?.ToggleWordCorrections();
    private void OnToggleGoodSentences(object? sender, RoutedEventArgs e) => Vm?.ToggleGoodSentences();
    private void OnToggleUpgradeSuggestions(object? sender, RoutedEventArgs e) => Vm?.ToggleUpgradeSuggestions();
    private void OnToggleSentenceFixes(object? sender, RoutedEventArgs e) => Vm?.ToggleSentenceFixes();
    private void OnTogglePolishedEssay(object? sender, RoutedEventArgs e) => Vm?.TogglePolishedEssay();
    private void OnToggleWordCountAndGenre(object? sender, RoutedEventArgs e) => Vm?.ToggleWordCountAndGenre();
    private void OnTogglePrintDate(object? sender, RoutedEventArgs e) => Vm?.TogglePrintDate();
    private void OnToggleCustomRequirements(object? sender, RoutedEventArgs e) => Vm?.ToggleCustomRequirements();
    private void OnToggleTeacherNote(object? sender, RoutedEventArgs e) => Vm?.ToggleTeacherNote();

    private void OnPrevStudent(object? sender, RoutedEventArgs e) => Vm?.PrevStudent();
    private void OnNextStudent(object? sender, RoutedEventArgs e) => Vm?.NextStudent();
    private void OnJumpOverflowStudent(object? sender, RoutedEventArgs e) => Vm?.JumpNextOverflowStudent();
    private void OnQuickTrim(object? sender, RoutedEventArgs e) => Vm?.QuickTrimForSingleBackPage();
    private void OnSwitchToBlankPaper(object? sender, RoutedEventArgs e) => Vm?.SwitchToBlankPaperMode();

    private void OnSelectThumb(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: EssayPreviewThumbItem thumb })
            Vm?.SelectPreviewThumb(thumb);
    }
}
