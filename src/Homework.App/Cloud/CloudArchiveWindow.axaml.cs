using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Homework.Core.Grading;
using TeachCraft.Shared;

namespace Homework.App.Cloud;

/// <summary>
/// 云存档窗口。探查结论为「没有对象存储端点」，窗口只提供「导出到本机…」一个动作；
/// 二次确认明说「含学生姓名与笔迹」，选目录后逐字节复制，全程零网络。
/// </summary>
public partial class CloudArchiveWindow : Window
{
    private readonly CloudArchiveViewModel _viewModel;

    /// <summary>Avalonia 运行时加载 XAML 需要公开无参构造；走查 / 设计器用它，不联网、不读真实设置。</summary>
    public CloudArchiveWindow() : this(CreateStandaloneViewModel())
    {
    }

    public CloudArchiveWindow(CloudArchiveViewModel viewModel)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        Opened += OnOpened;
    }

    public CloudArchiveViewModel ViewModel => _viewModel;

    private static CloudArchiveViewModel CreateStandaloneViewModel() =>
        new(new NoopHomeworkGradingSettingsStore(),
            new FileCloudArchiveExporter(),
            new ZeroCloudRequestCounter(),
            () => Array.Empty<CloudArchivePaper>(),
            _ => Task.FromResult(false),
            () => Task.FromResult<string?>(null));

    /// <summary>生产接线：真实确认弹窗 + 真实目录选择器；测试直接构造 ViewModel 注入假件。</summary>
    public static CloudArchiveWindow Create(
        IHomeworkGradingSettingsStore settingsStore,
        ICloudArchiveExporter exporter,
        Func<IReadOnlyList<CloudArchivePaper>> papersProvider)
    {
        CloudArchiveWindow? owner = null;
        var viewModel = new CloudArchiveViewModel(
            settingsStore,
            exporter,
            new ZeroCloudRequestCounter(),
            papersProvider,
            message => ConfirmDialog.ShowAsync(
                owner!, "导出到本机", message, "继续导出", "取消", danger: true),
            async () =>
            {
                var folders = await owner!.StorageProvider.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions { Title = "选择导出文件夹", AllowMultiple = false });
                return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            });
        owner = new CloudArchiveWindow(viewModel);
        return owner;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        WindowFit.Clamp(this);
        _viewModel.Refresh();
    }

    private async void OnExport(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExport) return;
        await _viewModel.ExportAsync();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
