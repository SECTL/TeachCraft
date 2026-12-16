using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace TeachCraft.Roster.App;

/// <summary>把当前应用里的名单存入名单库：新建一份，或给已有名单追加一个新版本。</summary>
public partial class RosterSaveWindow : Window
{
    private readonly RosterSaveViewModel _viewModel;

    public RosterSaveWindow(
        IReadOnlyList<RosterEntry> entries,
        string appLabel,
        string? defaultName = null,
        string? defaultClassName = null,
        IRosterLibraryStore? store = null)
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        _viewModel = new RosterSaveViewModel(entries, appLabel, defaultName, defaultClassName, store);
        DataContext = _viewModel;
    }

    /// <summary>只给 XAML 运行时加载器用；实际使用请走带参数的构造。</summary>
    public RosterSaveWindow() : this(Array.Empty<RosterEntry>(), "当前应用")
    {
    }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Accept()) Close(_viewModel.Result);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
