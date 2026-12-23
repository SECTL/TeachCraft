using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Homework.Core.Grading;
using Homework.Core.Recognition;
using TeachCraft.Shared;

namespace Homework.App.Grading;

/// <summary>
/// 批改模板编辑器窗口。所有状态与校验都在 <see cref="GradingTemplateViewModel"/>，
/// 本类只做按钮路由、模板选择与删除确认；不写任何局部样式，也不构造导入器。
/// </summary>
public sealed partial class GradingTemplateWindow : Window
{
    private bool _wasTypeStage;

    public GradingTemplateWindow()
        : this(new GradingTemplateViewModel(new NoopGradingTemplateStore()))
    {
    }

    public GradingTemplateWindow(GradingTemplateViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = ViewModel;
        _wasTypeStage = ViewModel.IsTypeStage;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            ViewModel.LoadTemplates();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(GradingTemplateViewModel.IsTypeStage) or nameof(GradingTemplateViewModel.IsConfigStage)))
            return;

        var isType = ViewModel.IsTypeStage;
        if (isType == _wasTypeStage) return;
        _wasTypeStage = isType;
        if (!IsLoaded) return;

        PaperEntrance.CancelCascade(isType ? ConfigStageHost : TypeStageHost);
        PaperEntrance.RunStaggeredCascade(isType ? TypeStageHost : ConfigStageHost, fromX: -20, fromY: 0, staggerMs: 40, durationMs: 500, maxStaggerItems: 12);
    }

    public GradingTemplateViewModel ViewModel { get; }

    private void OnStep1(object? sender, RoutedEventArgs e) => ViewModel.SetStep(1);
    private void OnStep2(object? sender, RoutedEventArgs e) => ViewModel.SetStep(2);
    private void OnStep3(object? sender, RoutedEventArgs e) => ViewModel.SetStep(3);

    private void OnPickPaperType(object? sender, RoutedEventArgs e) =>
        ViewModel.SelectWorkModeAndEnterSettings(GradingWorkMode.Paper);

    private void OnPickAnswerCardType(object? sender, RoutedEventArgs e) =>
        ViewModel.SelectWorkModeAndEnterSettings(GradingWorkMode.AnswerCard);

    private void OnPickEssayType(object? sender, RoutedEventArgs e) =>
        ViewModel.SelectWorkModeAndEnterSettings(GradingWorkMode.Essay);

    private void OnPickDictationType(object? sender, RoutedEventArgs e) =>
        ViewModel.SelectWorkModeAndEnterSettings(GradingWorkMode.Dictation);

    private void OnContinueToSettings(object? sender, RoutedEventArgs e) => ViewModel.SetStep(2);

    private void OnBackToTypeStage(object? sender, RoutedEventArgs e) => ViewModel.SetStep(1);

    private void OnChineseEssay(object? sender, RoutedEventArgs e) =>
        ViewModel.EssaySubject = EssaySubject.Chinese;

    private void OnEnglishEssay(object? sender, RoutedEventArgs e) =>
        ViewModel.EssaySubject = EssaySubject.English;

    private void OnEssayLenient(object? sender, RoutedEventArgs e) =>
        ViewModel.EssayStrictness = EssayGradingStrictness.Lenient;

    private void OnEssayStrict(object? sender, RoutedEventArgs e) =>
        ViewModel.EssayStrictness = EssayGradingStrictness.Strict;

    private void OnEnsureEssayRegion(object? sender, RoutedEventArgs e) =>
        ViewModel.EnsureWholePageEssayRegion();

    private void OnChineseDictation(object? sender, RoutedEventArgs e) =>
        ViewModel.DictationSubject = DictationSubject.Chinese;

    private void OnEnglishDictation(object? sender, RoutedEventArgs e) =>
        ViewModel.DictationSubject = DictationSubject.English;

    private void OnDictationExact(object? sender, RoutedEventArgs e) =>
        ViewModel.DictationStrictness = DictationStrictness.ExactCharacter;

    private void OnDictationRelaxed(object? sender, RoutedEventArgs e) =>
        ViewModel.DictationStrictness = DictationStrictness.IgnoreCaseAndPunctuation;

    private void OnParseDictationLines(object? sender, RoutedEventArgs e) =>
        ViewModel.ParseDictationInputLines();

    private void OnAddDictationItem(object? sender, RoutedEventArgs e) =>
        ViewModel.AddBlankDictationItem();

    private void OnRemoveDictationItem(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is DictationItemRow row)
            ViewModel.RemoveDictationItem(row);
    }

    private async void OnGenerateDictationList(object? sender, RoutedEventArgs e) =>
        await ViewModel.RunGenerateDictationAsync();

    private async void OnImportBlankCard(object? sender, RoutedEventArgs e) =>
        await ViewModel.RunImportBlankCardAsync();

    private void OnPickSamplePage(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is SamplePageSlotItem slot)
            ViewModel.CurrentSamplePageNumber = slot.PageNumber;
    }

    private async void OnAutoDetectRegions(object? sender, RoutedEventArgs e) =>
        await ViewModel.RunAutoDetectRegionsAsync();

    private void OnSplitSubQuestions(object? sender, RoutedEventArgs e) =>
        ViewModel.RegionGranularity = GradingRegionGranularity.SplitSubQuestions;

    private void OnWholeQuestions(object? sender, RoutedEventArgs e) =>
        ViewModel.RegionGranularity = GradingRegionGranularity.WholeQuestions;

    private void OnShowReferencePreview(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ReferencePreviewItem item)
            ViewModel.ShowReferencePreview(item);
    }

    private void OnShowAnswerSheetPreview(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ReferencePreviewItem item)
            ViewModel.ShowAnswerSheetPreview(item);
    }

    private void OnShowSampleCanvas(object? sender, RoutedEventArgs e) =>
        ViewModel.ShowSampleCanvas();

    private void OnRegionCommitted(GradingQuestionRow row, NormalizedRect rect) =>
        ViewModel.CommitRegionRect(row, rect);

    private void OnStartSelection(object? sender, RoutedEventArgs e) => ViewModel.StartRegionSelection();
    private void OnApplyRegion(object? sender, RoutedEventArgs e) => ViewModel.ApplyDraftRegion();
    private void OnFinishSelection(object? sender, RoutedEventArgs e) => ViewModel.FinishRegionSelection();
    private void OnCancelSelection(object? sender, RoutedEventArgs e) => ViewModel.CancelRegionSelection();
    private void OnAddSubQuestion(object? sender, RoutedEventArgs e) => ViewModel.AddSubQuestion();

    private void OnCorrectnessMode(object? sender, RoutedEventArgs e) =>
        ViewModel.ScoreMode = GradingScoreMode.Correctness;

    private void OnPointsMode(object? sender, RoutedEventArgs e) =>
        ViewModel.ScoreMode = GradingScoreMode.Points;

    private void OnPaperMode(object? sender, RoutedEventArgs e) =>
        ViewModel.WorkMode = GradingWorkMode.Paper;

    private void OnAnswerCardMode(object? sender, RoutedEventArgs e) =>
        ViewModel.WorkMode = GradingWorkMode.AnswerCard;

    private async void OnImportReferencePaper(object? sender, RoutedEventArgs e) =>
        await ViewModel.RunImportReferencePaperAsync();

    private void OnPickReferenceQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ExtractedReferenceQuestion q)
            ViewModel.BeginBoxReferenceQuestion(q);
    }

    private void OnDismissReferenceQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is ExtractedReferenceQuestion q)
            ViewModel.DismissUnboxedReferenceQuestion(q);
    }

    private void OnQuestionIdLostFocus(object? sender, RoutedEventArgs e) =>
        ViewModel.NormalizeQuestionIdChange(ViewModel.SelectedQuestion);

    private void OnQuestionEssayAuto(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.IsEssay = null;
    }

    private void OnQuestionEssayExplicit(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.IsEssay = true;
    }

    private void OnQuestionEssayDisabled(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.IsEssay = false;
    }

    private void OnQuestionEssayChinese(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.EssaySubject = EssaySubject.Chinese;
    }

    private void OnQuestionEssayEnglish(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.EssaySubject = EssaySubject.English;
    }

    private void OnQuestionEssayLenient(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.EssayStrictness = EssayGradingStrictness.Lenient;
    }

    private void OnQuestionEssayStrict(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedQuestion is { } row) row.EssayStrictness = EssayGradingStrictness.Strict;
    }

    private void OnQuestionScoreLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box && box.DataContext is GradingQuestionRow row)
        {
            row.ScoreText = box.Text ?? string.Empty;
            box.SetCurrentValue(TextBox.TextProperty, row.ScoreText);
        }
    }

    private void OnSameLayoutForm(object? sender, RoutedEventArgs e) =>
        ViewModel.AnswerSheetForm = GradingAnswerSheetForm.SameLayoutAsPaper;

    private void OnSeparateForm(object? sender, RoutedEventArgs e) =>
        ViewModel.AnswerSheetForm = GradingAnswerSheetForm.SeparateDocument;

    private void OnSelectQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is GradingQuestionRow row)
            ViewModel.SelectRegion(row);
    }

    private void OnRemoveQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is GradingQuestionRow row)
            ViewModel.RemoveRegion(row);
    }

    private void OnSetAllScores(object? sender, RoutedEventArgs e)
    {
        var raw = this.FindControl<TextBox>("BulkScore")?.Text;
        var text = raw?.Trim().TrimEnd('分', ' ').Trim();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
            || !double.IsFinite(score) || score < 0d)
        {
            ViewModel.StatusText = "请输入有效的分值（数字，例如 3 或 2.5）。";
            return;
        }
        ViewModel.SetAllScores(Math.Min(score, 300d));
    }

    private void OnSetAllAnswerSources(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.BulkAnswerSourceOption is not { } option)
        {
            ViewModel.StatusText = "请先选择要批量设置的答案来源。";
            return;
        }
        ViewModel.SetAllAnswerSources(option.Value);
    }

    private async void OnImportAnswerSheet(object? sender, RoutedEventArgs e) =>
        await ViewModel.RunImportAnswerSheetAsync();

    private void OnConfirmImport(object? sender, RoutedEventArgs e) => ViewModel.ConfirmImport();

    private void OnCancelImport(object? sender, RoutedEventArgs e) => ViewModel.CancelImport();

    private void OnNew(object? sender, RoutedEventArgs e) => ViewModel.NewTemplate();

    private void OnOpen(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTemplate is not { } template)
        {
            ViewModel.StatusText = "请先选择要打开的作业。";
            return;
        }
        ViewModel.OpenTemplate(template.Id);
    }

    /// <summary>当用户在弹窗中勾选「存为常用设置」并确认时触发，由宿主写入本机默认批改设置。</summary>
    public event Action<GradingPolicy, GradingMarkStyle>? DefaultAnnotationSettingsSaved;

    public GradingPolicy? DefaultPolicy { get; set; }

    public GradingMarkStyle? DefaultMarkStyle { get; set; }

    private async void OnOpenMarkSettings(object? sender, RoutedEventArgs e)
    {
        var vm = new GradingMarkSettingsViewModel(
            ViewModel.Policy ?? DefaultPolicy,
            ViewModel.MarkStyle ?? DefaultMarkStyle);
        var dialog = new GradingMarkSettingsWindow(vm);
        var result = await dialog.ShowDialog<GradingMarkSettingsResult?>(this);
        if (result is null) return;

        ViewModel.SetAnnotationSettings(result.Policy, result.MarkStyle);
        if (result.SaveAsDefault)
        {
            DefaultPolicy = result.Policy;
            DefaultMarkStyle = result.MarkStyle;
            DefaultAnnotationSettingsSaved?.Invoke(result.Policy, result.MarkStyle);
        }
    }

    private static readonly FilePickerFileType PackageOpenFilter = new("布置作业共享包")
    {
        Patterns = ["*.tcwork.zip", "*.zip", "*.json"],
    };

    private static readonly FilePickerFileType PackageSaveFilter = new("布置作业共享包 (.tcwork.zip)")
    {
        Patterns = ["*.tcwork.zip"],
    };

    private async void OnImportPackage(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入布置作业共享包",
            AllowMultiple = false,
            FileTypeFilter = [PackageOpenFilter],
        });
        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        ViewModel.ImportTemplatePackage(path);
    }

    private async void OnExportPackage(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出布置作业共享包",
            SuggestedFileName = ViewModel.SuggestedExportFileName,
            DefaultExtension = "tcwork.zip",
            FileTypeChoices = [PackageSaveFilter],
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        ViewModel.ExportTemplatePackage(path);
    }

    private void OnSave(object? sender, RoutedEventArgs e) => ViewModel.SaveTemplate();

    /// <summary>完成即以 true 关闭对话框，宿主收到结果后刷新工作区已布置作业下拉。</summary>
    private void OnFinish(object? sender, RoutedEventArgs e) => Close(true);

    private void OnSaveAs(object? sender, RoutedEventArgs e) =>
        ViewModel.SaveAsTemplate(ViewModel.Name);

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTemplate is not { } template)
        {
            ViewModel.StatusText = "请先选择要删除的作业。";
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除作业信息",
            $"确定删除「{template.Name}」？删除后无法恢复，当前编辑内容不会自动保存。",
            "删除",
            danger: true);
        if (confirmed) ViewModel.DeleteTemplate(template.Id);
    }
}
