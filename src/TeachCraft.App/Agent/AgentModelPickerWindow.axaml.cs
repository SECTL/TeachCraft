using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using TeachCraft.Core.Agent;
using TeachCraft.Shared;

namespace TeachCraft.App.Agent;

/// <summary>
/// 「选择模型」弹窗：展示 GET /models 返回的可用模型，勾选的加入列表、取消勾选的从列表移除。
/// 勾选只在弹窗内暂存，点「应用」后返回选中的模型 ID 列表；「重新获取」按同一接口地址与密钥再请求一次。
/// 只在老师于设置页显式点击「获取模型列表」后出现，不联网于后台。
/// </summary>
public partial class AgentModelPickerWindow : Window
{
    private readonly AgentModelPickerViewModel _viewModel;
    private readonly Func<CancellationToken, Task<AgentModelListResult>>? _refetchAsync;
    private CancellationTokenSource? _refetchCts;
    private bool _refetching;
    private bool _isClosed;

    public AgentModelPickerWindow()
        : this(new AgentModelPickerViewModel(Array.Empty<string>(), Array.Empty<string>()))
    {
    }

    public AgentModelPickerWindow(
        AgentModelPickerViewModel viewModel,
        Func<CancellationToken, Task<AgentModelListResult>>? refetchAsync = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _refetchAsync = refetchAsync;
        InitializeComponent();
        DataContext = _viewModel;
        WindowMotion.Attach(this);
        WindowFit.Clamp(this);
        Opened += (_, _) => SearchBox.Focus();
        Closed += (_, _) =>
        {
            _isClosed = true;
            _refetchCts?.Cancel();
            _refetchCts?.Dispose();
            _refetchCts = null;
        };
        RefreshButton.IsVisible = _refetchAsync is not null;
    }

    /// <summary>点「应用」后返回选中的模型 ID；取消 / 关闭返回 null。</summary>
    public IReadOnlyList<string>? SelectedIds { get; private set; }

    /// <summary>走查取证用的一行状态。</summary>
    public string DescribeState() =>
        $"picker-rows={_viewModel.VisibleRows.Count}; picker-total={_viewModel.TotalCount}; " +
        $"picker-selected={_viewModel.SelectedCount}; picker-empty={_viewModel.IsEmpty}";

    /// <summary>把弹窗渲染成 PNG，供设计走查使用。</summary>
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

    private void OnSelectAll(object? sender, RoutedEventArgs e) => _viewModel.SelectAll();

    private void OnClearSelection(object? sender, RoutedEventArgs e) => _viewModel.ClearVisibleSelection();

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        SelectedIds = null;
        Close(null);
    }

    private void OnApply(object? sender, RoutedEventArgs e)
    {
        SelectedIds = _viewModel.SelectedIds;
        Close(SelectedIds);
    }

    private async void OnRefresh(object? sender, RoutedEventArgs e)
    {
        if (_refetchAsync is null || _refetching) return;

        _refetchCts?.Cancel();
        _refetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refetchCts = cts;
        _refetching = true;
        RefreshButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        RefreshStatusText.Text = "正在重新获取模型列表…";

        try
        {
            var result = await _refetchAsync(cts.Token);
            if (_isClosed || cts.IsCancellationRequested) return;

            if (result.Success)
            {
                _viewModel.ReplaceAvailable(result.ModelIds);
                // 显式「重新获取」成功后列表整片换掉，轻柔落一次（0.72→1，0.13s，不碰 RenderTransform）；
                // 搜索 / 只看已选 / 勾选变化走 VisibleRows 过滤，不经过这里。
                // 服务端返回 {"data":[]} 时 Ok 但列表为空：空列表不播（计划要求「失败与空列表不调用」）。
                if (result.ModelIds.Count > 0)
                    PaperEntrance.RunSoftFade(ModelListScroll, fromOpacity: 0.72, responseSeconds: 0.13);
                RefreshStatusText.Text = $"已获取 {result.ModelIds.Count} 个模型";
            }
            else
            {
                RefreshStatusText.Text = result.Error ?? "获取模型列表失败。";
            }
        }
        catch (OperationCanceledException)
        {
            // 弹窗关闭时已取消，无需回写界面
        }
        finally
        {
            if (!_isClosed)
            {
                _refetching = false;
                RefreshButton.IsEnabled = true;
                ApplyButton.IsEnabled = true;
            }
        }
    }
}
