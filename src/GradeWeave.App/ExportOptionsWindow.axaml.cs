using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using GradeWeave.Core.Models;
using TeachCraft.Shared;

namespace GradeWeave.App;

public partial class ExportOptionsWindow : Window
{
    private readonly ExportOptionsViewModel _viewModel;

    public ExportOptionsWindow()
        : this(new WeaveProject(), null, null, false)
    {
    }

    public ExportOptionsWindow(
        WeaveProject project,
        SchoolClass? selectedClass,
        Teacher? selectedTeacher,
        bool teacherView)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = new ExportOptionsViewModel(project, selectedClass, selectedTeacher, teacherView);
        DataContext = _viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            _viewModel.RequestPreview();
        };
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.CancelPendingPreview();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExportOptionsViewModel.IsPreviewBusy))
        {
            if (_viewModel.IsPreviewBusy && _viewModel.PreviewImage is not null && !MotionPreference.ReduceMotion)
                PreviewImage.Opacity = 0.52;
            else if (!_viewModel.IsPreviewBusy && _viewModel.PreviewImage is not null)
                PaperEntrance.RunSoftFade(PreviewImage, fromOpacity: PreviewImage.Opacity, responseSeconds: 0.13);
        }
        else if (e.PropertyName == nameof(ExportOptionsViewModel.PreviewImage) && IsLoaded && _viewModel.PreviewImage is not null)
        {
            PaperEntrance.RunSoftFade(PreviewImage, fromOpacity: 0.62, responseSeconds: 0.13);
        }
    }

    private void OnExport(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.TryBuild(out var request, out var error))
            Close(request);
        else
            _viewModel.Error = error;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
