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
using FormLedger.Core.Export;
using FormLedger.Core.Roster;
using TeachCraft.Roster;
using TeachCraft.Roster.App;
using TeachCraft.Shared;

namespace FormLedger.App;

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

/// <summary>「制式 · FormLedger」独立窗口，由知微主窗口同进程单实例复用。</summary>
public partial class FormLedgerWindow : Window
{
    private static readonly FilePickerFileType RosterFilter = new("名单文件（Excel / CSV）")
    {
        Patterns = ["*.xlsx", "*.xls", "*.csv"],
    };

    private static readonly FilePickerFileType XlsxFilter = new("Excel 工作簿")
    {
        Patterns = ["*.xlsx"],
    };

    private static readonly FilePickerFileType PdfFilter = new("PDF 文档")
    {
        Patterns = ["*.pdf"],
    };

    private readonly FormLedgerViewModel _viewModel;
    private readonly IRosterLibraryStore? _library;
    private DispatcherTimer? _previewTimer;
    private bool _pendingPreviewSoftFade;

    public FormLedgerWindow()
        : this(new FormLedgerViewModel())
    {
    }

    public FormLedgerWindow(FormLedgerViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _library = _viewModel.Library;
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = _viewModel;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.PreviewInvalidated += OnPreviewInvalidated;
        if (_library is not null) _library.Changed += OnLibraryChanged;
        Opened += (_, _) =>
        {
            WindowFit.Clamp(this);
            _viewModel.RefreshRosterLinkState();
            RequestPreview();
        };
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PreviewInvalidated -= OnPreviewInvalidated;
            if (_library is not null) _library.Changed -= OnLibraryChanged;
            _previewTimer?.Stop();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsLoaded && e.PropertyName is nameof(FormLedgerViewModel.SelectedTemplate)
            or nameof(FormLedgerViewModel.PreviewPageIndex))
        {
            _pendingPreviewSoftFade = true;
        }
    }

    public FormLedgerViewModel ViewModel => _viewModel;

    /// <summary>知微 Agent 只读摘要：只返回名单与表格数量、模板 ID（来自模板目录，不是用户数据）。</summary>
    public IReadOnlyDictionary<string, object?> ReadAgentCounts() => new Dictionary<string, object?>
    {
        ["hasRoster"] = _viewModel.HasRoster,
        ["studentCount"] = _viewModel.StudentCount,
        ["hasSheet"] = _viewModel.HasSheet,
        ["rowCount"] = _viewModel.Sheet?.RowCount ?? 0,
        ["columnCount"] = _viewModel.Sheet?.ColumnCount ?? 0,
        ["pageCount"] = _viewModel.Plan?.PageCount ?? 0,
        ["templateId"] = _viewModel.SelectedTemplate.Id,
    };

    /// <summary>
    /// 名单库对话框要用的存储：视图模型接了名单库就用它接的那一个（走查 / 测试传内存库），
    /// 没接才用本机名单库。制式自己从不主动读写名单库文件，只有老师点了按钮才会。
    /// </summary>
    private IRosterLibraryStore LibraryStore => _library ?? RosterLibrary.Current;

    /// <summary>名单库在本进程里变了（新建 / 更新 / 删除）：回到界面线程重新看一眼有没有新版。</summary>
    private void OnLibraryChanged(object? sender, RosterLibraryChangedEventArgs e) =>
        Dispatcher.UIThread.Post(_viewModel.RefreshRosterLinkState);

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

    // ----------------------------- 预览 -----------------------------

    /// <summary>连续改动（打字、拖滑块）合并成一次渲染，120ms 内不再有新改动才真正画。</summary>
    private void OnPreviewInvalidated()
    {
        if (_previewTimer is null)
        {
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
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
        await _viewModel.RenderPreviewAsync();
        if (fade && IsLoaded && _viewModel.HasPreview)
            PaperEntrance.RunSoftFade(PreviewImage, fromOpacity: 0.88, responseSeconds: 0.13);
    }

    private void RequestPreview() => OnPreviewInvalidated();

    private void OnPreviewSizeChanged(object? sender, SizeChangedEventArgs e) =>
        _viewModel.SetViewport(e.NewSize.Width, e.NewSize.Height);

    private void OnPrevPage(object? sender, RoutedEventArgs e) => _viewModel.PreviewPageIndex--;

    private void OnNextPage(object? sender, RoutedEventArgs e) => _viewModel.PreviewPageIndex++;

    private void OnZoomIn(object? sender, RoutedEventArgs e) => _viewModel.ZoomIn();

    private void OnZoomOut(object? sender, RoutedEventArgs e) => _viewModel.ZoomOut();

    private void OnZoomFit(object? sender, RoutedEventArgs e) => _viewModel.ZoomFit();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers != KeyModifiers.Control || _viewModel.IsBusy) return;

        switch (e.Key)
        {
            case Key.OemPlus or Key.Add:
                _viewModel.ZoomIn();
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                _viewModel.ZoomOut();
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                _viewModel.ZoomFit();
                e.Handled = true;
                break;
        }
    }

    // ----------------------------- 名单 -----------------------------

    private async void OnImportRoster(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择名单文件",
                AllowMultiple = false,
                FileTypeFilter = [RosterFilter],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;

            var className = _viewModel.ClassName;
            var result = await Task.Run(() => FormRosterImporter.ImportFile(path, className));
            _viewModel.ApplyRoster(result);
            ReportRosterWarnings(result.Warnings.Count);
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "导入名单"), error: true);
        }
    }

    private async void OnPasteRoster(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;

        var text = await new RosterPasteWindow().ShowDialog<string?>(this);
        if (text is null) return;

        // 粘贴框是空的：不改动现有名单，也不报「已导入 0 名学生」。
        if (string.IsNullOrWhiteSpace(text))
        {
            _viewModel.SetStatus("没有粘贴内容，名单未改动。");
            return;
        }

        try
        {
            var result = FormRosterImporter.ParseText(text, _viewModel.ClassName);
            _viewModel.ApplyRoster(result);
            ReportRosterWarnings(result.Warnings.Count);
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "粘贴名单"), error: true);
        }
    }

    private async void OnClearRoster(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasRoster) return;

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "清空名单",
            $"将移除当前 {_viewModel.StudentCount} 名学生，按名单排行的表格会暂时排不出来。班级名与各张表的设置保留。",
            "清空",
            "取消",
            danger: true);
        if (!confirmed) return;

        _viewModel.ClearRoster();
        _viewModel.SetStatus("已清空名单。");
    }

    private void ReportRosterWarnings(int count)
    {
        if (count == 0)
        {
            _viewModel.SetStatus($"已导入 {_viewModel.StudentCount} 名学生。");
            return;
        }

        _viewModel.SetStatus($"已导入 {_viewModel.StudentCount} 名学生，有 {count} 条提醒见左下角。");
    }

    // ----------------------------- 名单库 -----------------------------

    private async void OnPickLibraryRoster(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;

        try
        {
            var snapshot = await RosterWindows.PickAsync(this, LibraryStore, "从名单库选择名单");
            if (snapshot is null) return;

            // 保存失败时视图模型已整次回滚并给出原因：界面不得再报成功。
            if (!_viewModel.ApplyLibraryRoster(snapshot)) return;

            _viewModel.SetStatus(
                $"已套用名单库「{snapshot.Name}」第 {snapshot.Revision} 版（{_viewModel.StudentCount} 名学生）。");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "从名单库选择名单"), error: true);
        }
    }

    private async void OnSaveRosterToLibrary(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy || !_viewModel.HasRoster) return;

        try
        {
            var entries = FormRosterLibrary.ToEntries(_viewModel.Students);
            var defaultName = string.IsNullOrWhiteSpace(_viewModel.ClassName)
                ? "制式名单"
                : _viewModel.ClassName.Trim();

            var snapshot = await RosterWindows.SaveAsync(
                this, entries, FormRosterLibrary.AppLabel, defaultName, _viewModel.ClassName, LibraryStore);
            if (snapshot is null) return;

            if (!_viewModel.LinkLibraryRoster(snapshot)) return;

            _viewModel.SetStatus($"已存入名单库：「{snapshot.Name}」第 {snapshot.Revision} 版。");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "存入名单库"), error: true);
        }
    }

    private async void OnUpgradeRoster(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsBusy) return;

        var link = _viewModel.RosterLink;
        if (link is null) return;

        try
        {
            var store = LibraryStore;
            if (store.IsMissing(link))
            {
                _viewModel.RefreshRosterLinkState();
                _viewModel.SetStatus("名单库里已经没有这份名单，当前名单保持不变。");
                return;
            }

            if (!store.HasNewerRevision(link))
            {
                _viewModel.RefreshRosterLinkState();
                _viewModel.SetStatus("名单库里没有比当前更新的版本。");
                return;
            }

            var latest = store.GetLatest(link.RosterId);
            if (!latest.Ok || latest.Snapshot is null)
            {
                _viewModel.SetStatus(latest.Error ?? "读取名单库失败。", error: true);
                return;
            }

            // 「当前版本」用制式里的实际名单拼出来：差异是按索引套用的，顺序必须一致。
            var current = FormRosterLibrary.ToCurrentSnapshot(link, _viewModel.Students);
            var decision = await RosterWindows.ConfirmUpgradeAsync(this, current, latest.Snapshot);
            if (decision is null)
            {
                _viewModel.SetStatus("已取消升级，当前名单保持不变。");
                return;
            }

            if (!_viewModel.ApplyRosterUpgrade(decision.Target, decision.Plan)) return;

            _viewModel.SetStatus($"已升级到第 {decision.Target.Revision} 版：{decision.Plan.Describe()}");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus(ErrorText.Describe(ex, "升级名单"), error: true);
        }
    }

    // ----------------------------- 列 -----------------------------

    private void OnAddBlankColumn(object? sender, RoutedEventArgs e) => _viewModel.AddBlankColumn();

    private void OnAddGroupColumn(object? sender, RoutedEventArgs e) => _viewModel.AddGroupColumn();

    private void OnResetColumns(object? sender, RoutedEventArgs e) => _viewModel.ResetColumns();

    private void OnRemoveColumn(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is FormColumnViewModel column) _viewModel.RemoveColumn(column);
    }

    // ----------------------------- 导出 -----------------------------

    private async void OnExportXlsx(object? sender, RoutedEventArgs e) =>
        await ExportAsync("Excel", ".xlsx", XlsxFilter, _viewModel.ExportXlsx);

    private async void OnExportPdf(object? sender, RoutedEventArgs e) =>
        await ExportAsync("PDF", ".pdf", PdfFilter, _viewModel.ExportPdf);

    private async Task ExportAsync(
        string format,
        string extension,
        FilePickerFileType fileType,
        Func<string, string> export)
    {
        if (_viewModel.IsBusy || !_viewModel.CanExport) return;

        string? path;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"导出 {format}",
                SuggestedFileName = _viewModel.SuggestedFileName(extension),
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
}
