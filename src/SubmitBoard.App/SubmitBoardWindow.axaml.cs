using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TeachCraft.Core.Classroom;

namespace SubmitBoard.App;

public partial class SubmitBoardWindow : Window
{
    public SubmitBoardWindow() : this(new SubmitBoardViewModel())
    {
    }

    public SubmitBoardWindow(SubmitBoardViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private SubmitBoardViewModel? Vm => DataContext as SubmitBoardViewModel;

    private void OnSourceTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab }) Vm?.SetSourceTab(tab);
    }

    private void OnFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string filter }) Vm?.SetStateFilter(filter);
    }

    private void OnSortClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string sort }) Vm?.SetSortMode(sort);
    }

    private void OnSubjectPillClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string subj }) Vm?.SwitchSubject(subj);
    }

    private void OnCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SubmissionCardViewModel card })
            Vm?.ToggleCard(card);
    }

    private void OnLoadDemoClick(object? sender, RoutedEventArgs e) => Vm?.LoadDemoData();
    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e) => Vm?.OpenLinkSettings();

    private void OnPullCloudClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.PullFromCloudAsync();
    }

    private void OnPublishCloudClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.PublishToCloudAsync();
    }

    private void OnDiscoverLanClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.DiscoverLanAsync();
    }

    private void OnPairLanClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.PairAndFetchSubjectsAsync();
    }

    private void OnFetchLanClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) _ = vm.FetchLanBoardAsync();
    }

    private async void OnImportJsonClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null || TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;
        var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入作业提交快照 JSON",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("JSON 快照") { Patterns = new[] { "*.json" } },
            },
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) Vm.LoadJsonFile(path);
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (Vm?.BuildCurrentBoardResult() is not { } board || TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp)
            return;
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
            Vm.ErrorText = string.Empty;
        }
        catch (Exception ex)
        {
            Vm.ErrorText = TeachCraft.Shared.ErrorText.Describe(ex, "导出作业提交名单");
        }
    }
}
