using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TeachCraft.App.ViewModels;
using TeachCraft.Core.Classroom;
using TeachCraft.Shared;

namespace TeachCraft.App.Views;

public partial class ClassroomLinkWindow : Window
{
    public ClassroomLinkWindow()
    {
        InitializeComponent();
    }

    private ClassroomLinkViewModel? Vm => DataContext as ClassroomLinkViewModel;

    private void OnSelectCloudTab(object? sender, RoutedEventArgs e) => Vm?.SelectCloudTab();
    private void OnSelectLanTab(object? sender, RoutedEventArgs e) => Vm?.SelectLanTab();

    private void OnRefreshCloudList(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.RefreshCloudListAsync();
    }

    private void OnPullHomeworkFromCloud(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.PullLatestHomeworkFromCloudAsync();
    }

    private void OnPublishSeatGrid(object? sender, RoutedEventArgs e) => _ = PickAndPublishAsync("seatgrid", "选择座位表快照 JSON");
    private void OnPublishClassBlock(object? sender, RoutedEventArgs e) => _ = PickAndPublishAsync("classblock", "选择课程表快照 JSON");
    private void OnPublishGradeWeave(object? sender, RoutedEventArgs e) => _ = PickAndPublishAsync("gradeweave", "选择年级课表总览快照 JSON");
    private void OnPublishHomework(object? sender, RoutedEventArgs e) => _ = PickAndPublishAsync("homework", "选择作业登记快照 JSON");

    private async Task PickAndPublishAsync(string kind, string title)
    {
        if (Vm is null || TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("JSON 快照") { Patterns = new[] { "*.json" } },
            },
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            await Vm.PublishSnapshotFileToCloudAsync(kind, path);
    }

    private void OnDiscoverLan(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.DiscoverLanAsync();
    }

    private void OnPairLan(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.PairAndFetchSubjectsAsync();
    }

    private void OnFetchLanBoard(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.FetchLanBoardAsync();
    }

    private async void OnExportBoard(object? sender, RoutedEventArgs e)
    {
        if (Vm?.CurrentBoard is not { } board || TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;
        var file = await sp.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出作业提交名单",
            SuggestedFileName = HomeworkBoardWorkbookExporter.SuggestedFileName(board.ClassName, board.Date),
            DefaultExtension = "xlsx",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Excel 工作簿") { Patterns = new[] { "*.xlsx" } },
            },
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            HomeworkBoardWorkbookExporter.Export(board, path);
            Vm.StatusText = $"已导出：{Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            Vm.ErrorText = ErrorText.Describe(ex, "导出提交名单");
        }
    }
}
