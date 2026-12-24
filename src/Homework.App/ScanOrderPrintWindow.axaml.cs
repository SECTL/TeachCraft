using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Homework.Core;
using Homework.Core.Export;
using TeachCraft.Shared;

namespace Homework.App;

public sealed partial class ScanOrderPrintWindow : Window
{
    private readonly ScanOrderPrintViewModel _viewModel;
    private CancellationTokenSource? _jobCts;

    public ScanOrderPrintWindow() : this(new ScanOrderPrintViewModel(
        Core.Models.HomeworkBatch.Create("空批次"), renderPreviewBitmap: false))
    {
    }

    public ScanOrderPrintWindow(ScanOrderPrintViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _jobCts?.Cancel();
            _jobCts?.Dispose();
            _jobCts = null;
            _viewModel.Dispose();
        };
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_viewModel.IsBusy)
            e.Cancel = true;
    }

    private void OnSelectWithOriginal(object? sender, RoutedEventArgs e) =>
        _viewModel.ContentMode = ScanOrderContentMode.WithOriginalPage;

    private void OnSelectMarksOnly(object? sender, RoutedEventArgs e) =>
        _viewModel.ContentMode = ScanOrderContentMode.MarksOnlyOverlay;

    private void OnFilterAllPages(object? sender, RoutedEventArgs e) =>
        _viewModel.PageFilter = ScanOrderPageFilter.AllPages;

    private void OnFilterOriginalOnly(object? sender, RoutedEventArgs e) =>
        _viewModel.PageFilter = ScanOrderPageFilter.OriginalPagesOnly;

    private void OnFilterEssayOnly(object? sender, RoutedEventArgs e) =>
        _viewModel.PageFilter = ScanOrderPageFilter.EssayEvaluationOnly;

    private void OnRefreshPrinters(object? sender, RoutedEventArgs e) =>
        _viewModel.RefreshPrinters();

    private void OnResetOffsets(object? sender, RoutedEventArgs e) =>
        _viewModel.ResetOffsets();

    private void OnPrevPreview(object? sender, RoutedEventArgs e) =>
        _viewModel.PrevPreview();

    private void OnNextPreview(object? sender, RoutedEventArgs e) =>
        _viewModel.NextPreview();

    private void OnCancelJob(object? sender, RoutedEventArgs e) =>
        _jobCts?.Cancel();

    private void OnClose(object? sender, RoutedEventArgs e) =>
        Close();

    private async void OnExportPdf(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExportPdf) return;
        var suggested = HomeworkFileNamer.ScanOrderPdfFileName(
            _viewModel.Batch.Name, _viewModel.IsMarksOnlyOverlay);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出按扫描顺序整份 PDF",
            SuggestedFileName = suggested,
            DefaultExtension = "pdf",
            FileTypeChoices = [new FilePickerFileType("PDF 文档") { Patterns = ["*.pdf"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        using var cts = new CancellationTokenSource();
        _jobCts = cts;
        _viewModel.IsBusy = true;
        _viewModel.ProgressPercent = 0;
        _viewModel.StatusText = "正在按扫描顺序生成 PDF…";
        try
        {
            var progress = new Progress<int>(p => _viewModel.ProgressPercent = p);
            await Task.Run(() => _viewModel.ExportPdf(path, progress, cts.Token), cts.Token);
            _viewModel.StatusText = $"已导出整份 PDF：{Path.GetFileName(path)}（未匹配与未批改页均保留原页位）。";
        }
        catch (OperationCanceledException)
        {
            _viewModel.StatusText = "已取消导出 PDF。";
        }
        catch (HomeworkException ex)
        {
            var msg = ErrorText.Describe(ex, "导出扫描顺序 PDF");
            _viewModel.StatusText = msg;
            await ConfirmDialog.ShowAsync(this, "导出失败", msg, "知道了", "关闭", danger: false);
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "导出扫描顺序 PDF");
            _viewModel.StatusText = msg;
            await ConfirmDialog.ShowAsync(this, "导出失败", msg, "知道了", "关闭", danger: false);
        }
        finally
        {
            _jobCts = null;
            _viewModel.IsBusy = false;
        }
    }

    private async void OnPrint(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanPrint) return;

        var printerName = _viewModel.SelectedPrinter?.Name ?? "默认打印机";
        IReadOnlyList<int> pages;
        try
        {
            pages = _viewModel.ResolveSelectedPages();
        }
        catch (HomeworkException ex)
        {
            _viewModel.StatusText = ex.Message;
            return;
        }

        var modeText = _viewModel.IsMarksOnlyOverlay ? "仅留痕套打（白底）" : "含原卷打印";
        var hasRisk = _viewModel.HasSevereAlignmentRisk;
        var message = $"将按原始扫描顺序把 {pages.Count} 页（{modeText} · {(int)_viewModel.Copies} 份 · {_viewModel.SelectedDuplex.Label}）发送到「{printerName}」。未匹配与未批改页均保留原页位。";
        if (hasRisk)
            message += $"\n\n{_viewModel.OverlayParityWarningText}";
        var ok = await ConfirmDialog.ShowAsync(
            this,
            hasRisk ? "存在正反面对齐风险，仍要打印？" : "确认发送到打印机？",
            message,
            hasRisk ? "仍然打印" : "开始打印",
            "取消",
            danger: hasRisk);
        if (!ok) return;

        using var cts = new CancellationTokenSource();
        _jobCts = cts;
        _viewModel.IsBusy = true;
        _viewModel.ProgressPercent = 0;
        _viewModel.StatusText = $"正在发送到「{printerName}」…";
        try
        {
            var progress = new Progress<int>(p => _viewModel.ProgressPercent = p);
            var printed = await Task.Run(() => _viewModel.RunPrint(progress, cts.Token), cts.Token);
            _viewModel.StatusText = $"已提交 {printed} 页打印任务到「{printerName}」。";
        }
        catch (OperationCanceledException)
        {
            _viewModel.StatusText = "已取消打印任务。";
        }
        catch (HomeworkException ex)
        {
            var msg = ErrorText.Describe(ex, "打印留痕");
            _viewModel.StatusText = msg;
            await ConfirmDialog.ShowAsync(this, "打印失败", msg, "知道了", "关闭", danger: false);
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "打印留痕");
            _viewModel.StatusText = msg;
            await ConfirmDialog.ShowAsync(this, "打印失败", msg, "知道了", "关闭", danger: false);
        }
        finally
        {
            _jobCts = null;
            _viewModel.IsBusy = false;
        }
    }
}
