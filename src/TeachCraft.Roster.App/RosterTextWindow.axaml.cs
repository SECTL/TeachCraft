using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace TeachCraft.Roster.App;

/// <summary>粘贴名单文本的输入框。返回原始文本，解析由 <see cref="RosterSourceReader"/> 负责。</summary>
public partial class RosterTextWindow : Window
{
    public RosterTextWindow()
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        Opened += (_, _) => PasteBox.Focus();
    }

    public static async Task<string?> PromptAsync(Window owner, string title, string hint)
    {
        var window = new RosterTextWindow
        {
            Title = title,
        };

        window.TitleBlock.Text = title;
        window.HintBlock.Text = hint;
        return await window.ShowDialog<string?>(owner);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(PasteBox.Text ?? string.Empty);
}
