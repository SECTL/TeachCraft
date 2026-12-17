using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TeachCraft.Shared;

namespace TeachCraft.Roster.App;

/// <summary>
/// 名单库窗口：搜索、预览、版本历史、差异确认与删除保护。
/// 只读写名单库自己的文件夹；不扫描任何应用的数据，也不联网。
/// </summary>
public partial class RosterLibraryWindow : Window
{
    private static readonly FilePickerFileType RosterFilter = new("名单文件")
    {
        Patterns = new[] { "*.xlsx", "*.xls", "*.csv" },
    };

    private readonly IRosterLibraryStore _store;
    private readonly RosterLibraryViewModel _viewModel;
    private readonly EventHandler<RosterLibraryChangedEventArgs> _onStoreChanged;

    public RosterLibraryWindow(IRosterLibraryStore? store = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);

        _store = store ?? RosterLibrary.Current;
        _viewModel = new RosterLibraryViewModel(_store);
        DataContext = _viewModel;

        // 其他窗口往名单库存名单时，这里跟着刷新；只在本进程内通知，不轮询、不联网。
        _onStoreChanged = (_, _) => Dispatcher.UIThread.Post(_viewModel.Refresh);
        _store.Changed += _onStoreChanged;
        Closed += (_, _) => _store.Changed -= _onStoreChanged;
    }

    /// <summary>只给 XAML 运行时加载器用；实际使用请走带参数的构造。</summary>
    public RosterLibraryWindow() : this(null)
    {
    }

    /// <summary>知微 Agent 只读摘要：只返回名单数量，绝不读名单名称或学生内容。</summary>
    public IReadOnlyDictionary<string, object?> ReadAgentCounts() => new Dictionary<string, object?>
    {
        ["rosterCount"] = _viewModel.Rosters.Count,
    };

    /// <summary>走查取证用的一行状态（含窗口尺寸）。</summary>
    public string DescribeState() =>
        $"rosters={_viewModel.Rosters.Count}; revisions={_viewModel.Revisions.Count}; "
        + $"entries={_viewModel.Entries.Count}; diffRows={_viewModel.DiffRows.Count}; "
        + $"window={Width:0},{Height:0}";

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

    private async void OnCreateFromFile(object? sender, RoutedEventArgs e)
    {
        var path = await PickRosterFileAsync("选择要存入名单库的名单文件");
        if (path is null) return;

        _viewModel.CreateFromFile(path);
    }

    private async void OnCreateFromText(object? sender, RoutedEventArgs e)
    {
        var text = await RosterTextWindow.PromptAsync(this, "粘贴新建名单", "每行一位学生；首行写「学号 姓名」等列名会自动识别。");
        if (text is null) return;

        _viewModel.CreateFromText(text);
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => _viewModel.Refresh();

    private void OnCompareWithPrevious(object? sender, RoutedEventArgs e) => _viewModel.CompareSelectedWithPrevious();

    private async void OnUpdateFromFile(object? sender, RoutedEventArgs e)
    {
        var path = await PickRosterFileAsync("选择用来更新这份名单的文件");
        if (path is null) return;

        _viewModel.PrepareUpdateFromFile(path);
    }

    private async void OnUpdateFromText(object? sender, RoutedEventArgs e)
    {
        var text = await RosterTextWindow.PromptAsync(this, "粘贴更新名单", "粘贴的新名单会与当前版本逐条比较，确认后才会写成新版本。");
        if (text is null) return;

        _viewModel.PrepareUpdateFromText(text);
    }

    private void OnDiscardUpdate(object? sender, RoutedEventArgs e) => _viewModel.DiscardPendingUpdate();

    private async void OnCommitUpdate(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasPendingUpdate)
        {
            _viewModel.DiscardPendingUpdate();
            return;
        }

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "确认写入新版本",
            $"{_viewModel.DiffTitle}\n\n写入后名单库会多出一个新版本；旧版本与已经引用它的工程都不会变。",
            "写入新版本");

        if (!confirmed) return;

        _viewModel.CommitPendingUpdate();
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedRoster is null) return;

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "删除这份名单",
            _viewModel.DescribeDeleteImpact(),
            "删除",
            "保留",
            danger: true);

        if (!confirmed) return;

        _viewModel.DeleteSelected();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private async Task<string?> PickRosterFileAsync(string title)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = new[] { RosterFilter },
            });

            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
