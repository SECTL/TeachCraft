using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Homework.App.Grading;
using Homework.Core.Grading;
using RetryBook.Core.Roster;
using TeachCraft.Roster;
using TeachCraft.Roster.App;
using TeachCraft.Shared;

namespace RetryBook.App;

/// <summary>
/// 预览 PNG（字节）→ 位图。同一份字节只解码一次；旧位图不显式释放——
/// Image 控件可能仍握着它，交给 GC 回收。
/// </summary>
public sealed class PngBytesToBitmapConverter : IValueConverter
{
    private byte[]? _source;
    private Bitmap? _bitmap;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0)
        {
            _source = null;
            _bitmap = null;
            return null;
        }

        if (ReferenceEquals(bytes, _source) && _bitmap is not null) return _bitmap;

        Bitmap bitmap;
        try
        {
            using var stream = new MemoryStream(bytes);
            bitmap = new Bitmap(stream);
        }
        catch (Exception)
        {
            _source = null;
            _bitmap = null;
            return null;
        }

        _source = bytes;
        _bitmap = bitmap;
        return bitmap;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>状态栏圆点：出错用印泥红，正常用苔绿。</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    private static readonly IBrush Error = new SolidColorBrush(Color.Parse("#C6613F"));
    private static readonly IBrush Normal = new SolidColorBrush(Color.Parse("#5A7A4B"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Error : Normal;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>「温题 · RetryBook」独立窗口，由知微主窗口同进程单实例复用。</summary>
public partial class RetryBookWindow : Window
{
    private static readonly FilePickerFileType SourceFilter = new("图片或 PDF")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.pdf"],
    };

    private static readonly FilePickerFileType PdfFilter = new("PDF 文档")
    {
        Patterns = ["*.pdf"],
    };

    private static readonly FilePickerFileType XlsxFilter = new("Excel 工作簿")
    {
        Patterns = ["*.xlsx"],
    };

    private readonly RetryBookViewModel _viewModel;
    private readonly IRosterLibraryStore? _library;
    private readonly IHomeworkGradingSettingsStore _gradingSettingsStore;
    private readonly bool _isWalkthrough;
    private RetryBook.App.Agent.RetryBookAgentWindow? _agentWindow;
    private DispatcherTimer? _previewTimer;
    private bool _pendingPreviewSoftFade;

    public RetryBookWindow()
        : this(new RetryBookViewModel())
    {
    }

    public RetryBookWindow(RetryBookViewModel viewModel)
        : this(viewModel, null, isWalkthrough: false)
    {
    }

    /// <summary>
    /// <paramref name="gradingSettingsStore"/> 为 null 时走本机加密设置；走查传
    /// <see cref="NoopHomeworkGradingSettingsStore"/> 并把 <paramref name="isWalkthrough"/> 置 true，
    /// 窗口内 Agent 就绝不装配联网客户端。
    /// </summary>
    public RetryBookWindow(
        RetryBookViewModel viewModel,
        IHomeworkGradingSettingsStore? gradingSettingsStore,
        bool isWalkthrough)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _library = _viewModel.Library;
        _gradingSettingsStore = gradingSettingsStore ?? new FileHomeworkGradingSettingsStore();
        _isWalkthrough = isWalkthrough;
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = _viewModel;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.SheetPreviewInvalidated += OnSheetPreviewInvalidated;
        _viewModel.SourcePageChanged += OnSourcePageChanged;
        if (_library is not null) _library.Changed += OnLibraryChanged;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            _viewModel.RefreshRosterLinkState();
            _viewModel.RefreshSheetPreview();
        };
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.SheetPreviewInvalidated -= OnSheetPreviewInvalidated;
            _viewModel.SourcePageChanged -= OnSourcePageChanged;
            if (_library is not null) _library.Changed -= OnLibraryChanged;
            _previewTimer?.Stop();
        };
    }

    public RetryBookViewModel ViewModel => _viewModel;

    /// <summary>知微 Agent 只读摘要：只返回计数与布尔，不含姓名 / 学号 / 知识点文字 / 路径。</summary>
    public IReadOnlyDictionary<string, object?> ReadAgentCounts() => BuildAgentCounts(_viewModel);

    /// <summary>只读摘要的纯函数版本（测试与窗口共用；不依赖窗口实例）。</summary>
    public static IReadOnlyDictionary<string, object?> BuildAgentCounts(RetryBookViewModel viewModel) => new Dictionary<string, object?>
    {
        ["hasBook"] = viewModel.HasBook,
        ["itemCount"] = viewModel.ItemCount,
        ["masteredCount"] = viewModel.MasteredCount,
        ["readyCount"] = viewModel.ReadyCount,
        ["knowledgePointCount"] = viewModel.KnowledgePointCount,
        ["linkedStudentCount"] = viewModel.LinkedStudentCount,
        ["sourcePageCount"] = viewModel.SourcePageCount,
        ["retrySheetCount"] = viewModel.RetrySheetCount,
    };

    /// <summary>走查取证用的一行状态（含窗口尺寸）。</summary>
    public string DescribeState() => $"{_viewModel.DescribeState()}; window={Width:0},{Height:0}";

    /// <summary>把窗口渲染成 PNG，供设计走查使用。</summary>
    public void CaptureTo(string path, double scale = 1)
    {
        var pixelSize = new PixelSize(
            (int)Math.Max(1, Bounds.Width * scale),
            (int)Math.Max(1, Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scale, 96 * scale));
        bitmap.Render(this);
        using var stream = File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
    }

    // ----------------------------- 窗口内 Agent -----------------------------

    private void OnOpenRetryBookAgent(object? sender, RoutedEventArgs e) => OpenAgentWindow();

    /// <summary>打开或激活温题 Agent 对话台（非模态，便于边说边看错题本与卷面预览）。</summary>
    public RetryBook.App.Agent.RetryBookAgentWindow OpenAgentWindow()
    {
        if (_agentWindow is { IsVisible: true } existing)
        {
            existing.ViewModel.RefreshSettingsStatus();
            existing.Activate();
            return existing;
        }

        var agentVm = new RetryBook.App.Agent.RetryBookAgentViewModel(
            _viewModel,
            settingsStore: _gradingSettingsStore,
            isWalkthrough: _isWalkthrough);
        _agentWindow = new RetryBook.App.Agent.RetryBookAgentWindow(agentVm);
        _agentWindow.Closed += (_, _) => _agentWindow = null;
        _agentWindow.Show(this);
        return _agentWindow;
    }

    // ----------------------------- 视图切换 -----------------------------

    private void OnShowCollect(object? sender, RoutedEventArgs e) => _viewModel.SetView("collect");

    private void OnShowBook(object? sender, RoutedEventArgs e) => _viewModel.SetView("book");

    private void OnShowSheet(object? sender, RoutedEventArgs e) => _viewModel.SetView("sheet");

    // ----------------------------- 采集页 -----------------------------

    private void OnSourcePageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: RetrySourcePage page })
            _viewModel.SelectedSourcePage = page;
    }

    private async void OnSourcePageChanged()
    {
        await _viewModel.LoadSelectedPagePreviewAsync();
    }

    private void OnImportLocal(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;
        _ = ImportLocalAsync();
    }

    private async Task ImportLocalAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择图片或 PDF",
                AllowMultiple = true,
                FileTypeFilter = [SourceFilter],
            });
            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
            if (paths.Count == 0) return;

            var (added, warnings) = await Task.Run(() =>
            {
                var count = _viewModel.ImportLocalFiles(paths, out var warns);
                return (count, warns);
            });

            if (added == 0)
            {
                _viewModel.SetStatus(warnings.Count > 0 ? warnings[0] : "没有可导入的页。", error: warnings.Count > 0);
                return;
            }
            _viewModel.SetStatus(warnings.Count == 0
                ? $"已加入 {added} 页来源；在左侧选一页开始圈选。"
                : $"已加入 {added} 页来源，有 {warnings.Count} 条提醒。");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "导入本机文件"), error: true);
        }
    }

    private void OnZoomIn(object? sender, RoutedEventArgs e) => _viewModel.PreviewZoom += 25;

    private void OnZoomOut(object? sender, RoutedEventArgs e) => _viewModel.PreviewZoom -= 25;

    private void OnZoomFit(object? sender, RoutedEventArgs e) =>
        _viewModel.PreviewZoom = PreviewZoomMath.Fit(
            _viewModel.PagePreviewWidth, _viewModel.PagePreviewHeight, 820, 560);

    private void OnAddItem(object? sender, RoutedEventArgs e) => _viewModel.AddSelectionToBook();

    // ----------------------------- 错题本页 -----------------------------

    private void OnGroupAll(object? sender, RoutedEventArgs e)
    {
        _viewModel.FilterKnowledge = null;
        _viewModel.FilterStudentId = null;
        _viewModel.SetGroupMode("all");
    }

    private void OnGroupKnowledge(object? sender, RoutedEventArgs e)
    {
        _viewModel.FilterStudentId = null;
        _viewModel.SetGroupMode("knowledge");
    }

    private void OnGroupStudent(object? sender, RoutedEventArgs e)
    {
        _viewModel.FilterKnowledge = null;
        _viewModel.SetGroupMode("student");
    }

    private void OnFilterKnowledge(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is string name)
            _viewModel.FilterKnowledge = string.Equals(_viewModel.FilterKnowledge, name, StringComparison.Ordinal) ? null : name;
    }

    private void OnFilterStudent(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is Guid id)
            _viewModel.FilterStudentId = _viewModel.FilterStudentId == id ? null : id;
    }

    private void OnClearFilters(object? sender, RoutedEventArgs e)
    {
        _viewModel.FilterKnowledge = null;
        _viewModel.FilterStudentId = null;
        _viewModel.SetGroupMode("all");
    }

    private void OnSelectAllForSheet(object? sender, RoutedEventArgs e) => _viewModel.SelectAllVisibleForSheet();

    private void OnClearSheetSelection(object? sender, RoutedEventArgs e) => _viewModel.ClearSheetSelection();

    private void OnSheetCheckClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not WrongItemRowViewModel row) return;
        if (sender is CheckBox checkBox)
            _viewModel.SetSheetSelection(row.Id, checkBox.IsChecked == true);
    }

    private void OnSelectItem(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is WrongItemRowViewModel row)
            _viewModel.SelectedItem = row;
    }

    private void OnDeleteItem(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not WrongItemRowViewModel row) return;
        _viewModel.SelectedItem = row;
        _viewModel.DeleteSelectedItem();
    }

    private void OnUndo(object? sender, RoutedEventArgs e) => _viewModel.Undo();

    private void OnRedo(object? sender, RoutedEventArgs e) => _viewModel.Redo();

    // ----------------------------- 重练卷页 -----------------------------

    private void OnPrevSheetPage(object? sender, RoutedEventArgs e) => _viewModel.SheetPreviewPageIndex--;

    private void OnNextSheetPage(object? sender, RoutedEventArgs e) => _viewModel.SheetPreviewPageIndex++;

    private void OnSheetPreviewInvalidated()
    {
        if (_previewTimer is null)
        {
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _previewTimer.Tick += OnPreviewTimerTick;
        }
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private async void OnPreviewTimerTick(object? sender, EventArgs e)
    {
        _previewTimer?.Stop();
        var fade = _pendingPreviewSoftFade;
        _pendingPreviewSoftFade = false;
        await _viewModel.RenderSheetPreviewAsync();
        if (fade && IsLoaded && _viewModel.HasSheetPreview)
            PaperEntrance.RunSoftFade(SheetPreviewImage, fromOpacity: 0.88, responseSeconds: 0.13);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsLoaded && e.PropertyName is nameof(RetryBookViewModel.SheetPreviewPageIndex))
            _pendingPreviewSoftFade = true;
    }

    // ----------------------------- 导出 -----------------------------

    private async void OnExportSheet(object? sender, RoutedEventArgs e) =>
        await ExportAsync("重练卷 PDF", ".pdf", PdfFilter,
            _viewModel.SuggestedSheetFileName(), path => _viewModel.ExportSheetPdf(path));

    private async void OnExportAnswerCard(object? sender, RoutedEventArgs e) =>
        await ExportAsync("答题卡 PDF", ".pdf", PdfFilter,
            _viewModel.SuggestedAnswerCardFileName(), path => _viewModel.ExportAnswerCardPdf(path));

    private async void OnExportWorkbook(object? sender, RoutedEventArgs e) =>
        await ExportAsync("错题清单", ".xlsx", XlsxFilter,
            _viewModel.SuggestedWorkbookFileName(), path => _viewModel.ExportWorkbook(path));

    private async Task ExportAsync(
        string format,
        string extension,
        FilePickerFileType fileType,
        string suggestedFileName,
        Func<string, string> export)
    {
        if (_viewModel.IsBusy) return;

        string? path;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"导出 {format}",
                SuggestedFileName = suggestedFileName,
                DefaultExtension = extension.TrimStart('.'),
                FileTypeChoices = [fileType],
                ShowOverwritePrompt = true,
            });
            path = file?.TryGetLocalPath();
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, $"导出 {format}"), error: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(path)) return;

        _viewModel.IsBusy = true;
        _viewModel.SetStatus($"正在导出 {format}…");
        try
        {
            var full = await Task.Run(() => export(path));
            _viewModel.SetStatus($"已导出 {format}：{full}");
        }
        catch (Exception ex)
        {
            var message = ErrorText.Describe(ex, $"导出 {format}");
            _viewModel.SetStatus(message, error: true);
            await ConfirmDialog.ShowAsync(this, $"{format} 导出失败", message, "知道了", "关闭");
        }
        finally
        {
            _viewModel.IsBusy = false;
        }
    }

    // ----------------------------- 名单库 -----------------------------

    private void OnLibraryChanged(object? sender, RosterLibraryChangedEventArgs e) =>
        Dispatcher.UIThread.Post(_viewModel.RefreshRosterLinkState);
}
