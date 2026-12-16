using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace TeachCraft.Roster.App;

/// <summary>升级确认页：确认后返回目标版本与要套用的方案；取消则工程保持原样。</summary>
public partial class RosterUpgradeWindow : Window
{
    private readonly RosterUpgradeViewModel _viewModel;

    public RosterUpgradeWindow(RosterSnapshot current, RosterSnapshot target)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = new RosterUpgradeViewModel(current, target);
        DataContext = _viewModel;
    }

    /// <summary>只给 XAML 运行时加载器用；实际使用请走带参数的构造。</summary>
    public RosterUpgradeWindow() : this(RosterUpgradeWindow.EmptySnapshot, RosterUpgradeWindow.EmptySnapshot)
    {
    }

    private static RosterSnapshot EmptySnapshot { get; } = new(
        "r00000000000000000000000000000000",
        1,
        "空名单",
        string.Empty,
        DateTimeOffset.UtcNow,
        Array.Empty<RosterEntry>());

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.Accept() || _viewModel.Plan is null) return;
        Close(new RosterUpgradeDecision(_viewModel.Target, _viewModel.Plan));
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
