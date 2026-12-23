using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Homework.Core;
using Homework.Core.Models;
using Homework.Core.Reporting;
using TeachCraft.Shared;

namespace Homework.App.Reporting;

public sealed partial class BatchReportWindow : Window
{
    private readonly BatchReportViewModel _viewModel;
    private CancellationTokenSource? _jobCts;

    public BatchReportWindow() : this(new BatchReportViewModel(
        HomeworkBatch.Create("空批次"), renderPreviewBitmap: false))
    {
    }

    public BatchReportWindow(BatchReportViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        Opened += (_, _) => WindowFit.Clamp(this);
        Closing += (_, e) =>
        {
            if (_viewModel.IsBusy)
                e.Cancel = true;
        };
        Closed += (_, _) =>
        {
            _jobCts?.Cancel();
            _jobCts?.Dispose();
            _jobCts = null;
            _viewModel.Dispose();
        };
    }

    private void OnSelectHandoutTab(object? sender, RoutedEventArgs e) =>
        _viewModel.ActiveTab = HomeworkReportTab.Handout;

    private void OnSelectScoreSheetTab(object? sender, RoutedEventArgs e) =>
        _viewModel.ActiveTab = HomeworkReportTab.ScoreSheet;

    private void OnSelectPaperKind(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectedHandoutKind = HomeworkReportHandoutKind.Paper;

    private void OnSelectEssayKind(object? sender, RoutedEventArgs e) =>
        _viewModel.SelectedHandoutKind = HomeworkReportHandoutKind.Essay;

    private void OnResetQuestionSelection(object? sender, RoutedEventArgs e) =>
        _viewModel.ResetQuestionSelectionToPreset();

    private void OnRefreshPrinters(object? sender, RoutedEventArgs e) =>
        _viewModel.RefreshPrinters();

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
        if (!_viewModel.CanExport) return;
        var suggested = _viewModel.SuggestPdfFileName();
        var title = _viewModel.IsScoreSheetTab ? "导出小分表 PDF" : "导出讲义报告 PDF";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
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
        _viewModel.StatusText = "正在生成 PDF…";
        try
        {
            var progress = new Progress<int>(p => _viewModel.ProgressPercent = p);
            var pages = await Task.Run(() => _viewModel.ExportCurrentPdf(path, progress, cts.Token), cts.Token);
            _viewModel.StatusText = $"已导出 {Path.GetFileName(path)}（共 {pages} 页）。";
        }
        catch (OperationCanceledException)
        {
            _viewModel.StatusText = "已取消导出 PDF。";
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, title);
            _viewModel.StatusText = msg;
            await ConfirmDialog.ShowAsync(this, "导出失败", msg, "知道了", "关闭", danger: false);
        }
        finally
        {
            _jobCts = null;
            _viewModel.IsBusy = false;
        }
    }

    private async void OnExportExcel(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExport) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出小分表 Excel",
            SuggestedFileName = _viewModel.SuggestExcelFileName(),
            DefaultExtension = "xlsx",
            FileTypeChoices = [new FilePickerFileType("Excel 工作簿") { Patterns = ["*.xlsx"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        using var cts = new CancellationTokenSource();
        _jobCts = cts;
        _viewModel.IsBusy = true;
        _viewModel.ProgressPercent = 0;
        _viewModel.StatusText = "正在生成小分表 Excel…";
        try
        {
            var progress = new Progress<int>(p => _viewModel.ProgressPercent = p);
            await Task.Run(() => _viewModel.ExportScoreSheetExcel(path, progress, cts.Token), cts.Token);
            _viewModel.StatusText = $"已导出 Excel：{Path.GetFileName(path)}（含「小分表」与「题目讲评汇总」两张工作表）。";
        }
        catch (OperationCanceledException)
        {
            _viewModel.StatusText = "已取消导出 Excel。";
        }
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "导出小分表 Excel");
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
        var docName = _viewModel.IsScoreSheetTab ? "小分表" : "讲义报告";
        var ok = await ConfirmDialog.ShowAsync(
            this,
            "确认发送到打印机？",
            $"将把当前「{docName}」（共 {_viewModel.CurrentPageCount} 页 · {(int)_viewModel.Copies} 份 · {_viewModel.SelectedDuplex.Label}）发送到「{printerName}」。",
            "开始打印",
            "取消",
            danger: false);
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
        catch (Exception ex)
        {
            var msg = ErrorText.Describe(ex, "打印报告");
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
