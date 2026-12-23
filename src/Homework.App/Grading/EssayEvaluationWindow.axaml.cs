using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace Homework.App.Grading;

public sealed partial class EssayEvaluationWindow : Window
{
    private readonly EssayEvaluationEditorViewModel _viewModel;

    public EssayEvaluationWindow() : this(new EssayEvaluationEditorViewModel(null, null, renderPreviewBitmap: false))
    {
    }

    public EssayEvaluationWindow(EssayEvaluationEditorViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closed += (_, _) => _viewModel.Dispose();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnSaveOnly(object? sender, RoutedEventArgs e) => Close(_viewModel.BuildResult(insertPagesNow: false));

    private void OnConfirmInsert(object? sender, RoutedEventArgs e) => Close(_viewModel.BuildResult(insertPagesNow: true));
}
