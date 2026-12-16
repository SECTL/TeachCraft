using Avalonia.Controls;
using Avalonia.Interactivity;
using TeachCraft.Shared;

namespace FormLedger.App;

/// <summary>
/// 粘贴名单的输入框。返回的是原始文本，解析由 <c>FormRosterImporter.ParseText</c> 负责，
/// 这样解析失败时主窗口还能把原因显示出来，而不是把输入丢掉。
/// </summary>
public partial class RosterPasteWindow : Window
{
    public RosterPasteWindow()
    {
        InitializeComponent();
        WindowMotion.Attach(this);
        Opened += (_, _) => PasteBox.Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirm(object? sender, RoutedEventArgs e) =>
        Close(PasteBox.Text ?? string.Empty);
}
