using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace PaperCraft.App;

public sealed class PngBytesToBitmapConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0) return null;
        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>「成卷 · PaperCraft」独立窗口，由知微主窗口同进程单实例复用。</summary>
public sealed partial class PaperCraftWindow : Window
{
    private static readonly FilePickerFileType PaperFilter = new("试卷文件（Word / PDF）")
    {
        Patterns = ["*.docx", "*.pdf"],
    };

    private readonly Action<Guid>? _openHomeworkRequested;

    public PaperCraftWindow()
        : this(new PaperCraftViewModel())
    {
    }

    public PaperCraftWindow(PaperCraftViewModel viewModel, Action<Guid>? openHomeworkRequested = null)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openHomeworkRequested = openHomeworkRequested;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.DownloadedPaperArrived += OnDownloadedPaperArrived;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closed += (_, _) =>
        {
            ViewModel.DownloadedPaperArrived -= OnDownloadedPaperArrived;
            ViewModel.Dispose();
        };
    }

    public PaperCraftViewModel ViewModel { get; }

    private void OnDownloadedPaperArrived(string path)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                ViewModel.ImportPaperFile(path);
                Activate();
            }
            catch (Exception ex)
            {
                ViewModel.StatusText = ErrorText.Describe(ex, "自动导入刚下载的试卷");
            }
        });
    }

    private void OnOpenZxxkZujuan(object? sender, RoutedEventArgs e) => ViewModel.OpenZxxkInBrowser(zujuan: true);
    private void OnOpenZxxkHome(object? sender, RoutedEventArgs e) => ViewModel.OpenZxxkInBrowser(zujuan: false);
    private void OnLoadDemo(object? sender, RoutedEventArgs e) => ViewModel.LoadDemoPaper();
    private void OnAddQuestion(object? sender, RoutedEventArgs e) => ViewModel.AddBlankQuestion();
    private void OnRefreshPreview(object? sender, RoutedEventArgs e) => ViewModel.RefreshPreview();

    private void OnRemoveQuestion(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is PaperQuestionRow row)
            ViewModel.RemoveQuestion(row);
    }

    private void OnPreviewStudent(object? sender, RoutedEventArgs e) => ViewModel.PreviewKind = PaperPreviewKind.StudentPaper;
    private void OnPreviewTeacher(object? sender, RoutedEventArgs e) => ViewModel.PreviewKind = PaperPreviewKind.TeacherAnswers;
    private void OnPreviewAnswerCard(object? sender, RoutedEventArgs e) => ViewModel.PreviewKind = PaperPreviewKind.AnswerCard;
    private void OnAnswerCardByOrder(object? sender, RoutedEventArgs e) => ViewModel.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.ByPaperOrder;
    private void OnAnswerCardByType(object? sender, RoutedEventArgs e) => ViewModel.AnswerCardStyle = PaperCraft.Core.ExamAnswerCardStyle.ByQuestionType;
    private void OnPrevPage(object? sender, RoutedEventArgs e) => ViewModel.PrevPreviewPage();
    private void OnNextPage(object? sender, RoutedEventArgs e) => ViewModel.NextPreviewPage();

    private async void OnImportFile(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入学科网下载的 Word / PDF 试卷",
                AllowMultiple = false,
                FileTypeFilter = [PaperFilter],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            ViewModel.ImportPaperFile(path);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "导入试卷");
        }
    }

    private async void OnExportAll(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择排版成品输出文件夹",
                AllowMultiple = false,
            });
            var dir = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(dir)) return;
            ViewModel.ExportAll(dir);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "导出试卷成品");
        }
    }

    private void OnSyncToHomework(object? sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.SyncToHomework();
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "同步到辑册");
        }
    }

    private void OnSyncAndLaunchHomework(object? sender, RoutedEventArgs e)
    {
        try
        {
            var tpl = ViewModel.SyncToHomework();
            _openHomeworkRequested?.Invoke(tpl.Id);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ErrorText.Describe(ex, "同步并打开辑册");
        }
    }
}
