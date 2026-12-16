using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace TeachCraft.Roster.App;

/// <summary>统一选择器窗口：返回所选名单的具体版本（<see cref="RosterSnapshot"/>）。</summary>
public partial class RosterPickerWindow : Window
{
    private readonly RosterPickerViewModel _viewModel;

    public RosterPickerWindow(IRosterLibraryStore? store = null, string? title = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = new RosterPickerViewModel(store, title);
        DataContext = _viewModel;
    }

    /// <summary>只给 XAML 运行时加载器用；实际使用请走带参数的构造。</summary>
    public RosterPickerWindow() : this(null, null)
    {
    }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Accept()) Close(_viewModel.Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
