using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace TeachCraft.App.GlobalSummon;

/// <summary>
/// 「启用全局唤起」的设置窗口。默认关闭；注册失败、被占用或平台不支持时如实显示原因。
/// </summary>
public partial class GlobalSummonSettingsWindow : Window
{
    private readonly GlobalSummonSettingsViewModel _viewModel;

    /// <summary>
    /// 设计器与走查用的隔离实例：不注册系统热键、不读写本机设置。
    /// </summary>
    public GlobalSummonSettingsWindow() : this(new GlobalSummonSettingsViewModel(
        new GlobalSummonController(
            new UnsupportedGlobalShortcutService(),
            new InMemoryGlobalSummonSettingsStore(),
            new AlwaysOpenGlobalSummonGuardSource())))
    {
    }

    public GlobalSummonSettingsWindow(GlobalSummonSettingsViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        WindowMotion.Attach(this);
        DataContext = _viewModel;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
        e.Handled = true;
    }
}
