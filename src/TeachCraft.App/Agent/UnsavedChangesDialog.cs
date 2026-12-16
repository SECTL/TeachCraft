using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TeachCraft.Shared;

namespace TeachCraft.App.Agent;

internal enum UnsavedChangesChoice
{
    Save,
    Discard,
    Cancel,
}

/// <summary>
/// 三态未保存更改确认窗（保存 / 放弃 / 取消），沿用知微纸墨外观与安全默认行为。
/// </summary>
internal static class UnsavedChangesDialog
{
    private static readonly IBrush Paper = new SolidColorBrush(Color.Parse("#FAF9F5"));
    private static readonly IBrush InkSoft = new SolidColorBrush(Color.Parse("#3D3B36"));
    private static readonly IBrush Seal = new SolidColorBrush(Color.Parse("#A34A36"));

    public static async Task<UnsavedChangesChoice> ShowAsync(
        Window owner,
        string title,
        string message,
        string saveText = "保存并离开",
        string discardText = "放弃改动",
        string cancelText = "继续编辑")
    {
        var dialog = new Window
        {
            Title = title,
            Width = 428,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Paper,
        };
        WindowMotion.Attach(dialog);

        var saveBtn = new Button
        {
            Content = saveText,
            IsDefault = true,
            Padding = new Thickness(14, 7),
            FontSize = 11.5,
        };
        saveBtn.Classes.Add("primary");

        var discardBtn = new Button
        {
            Content = discardText,
            Padding = new Thickness(12, 7),
            FontSize = 11.5,
            Foreground = Seal,
        };
        discardBtn.Classes.Add("ghost");

        var cancelBtn = new Button
        {
            Content = cancelText,
            IsCancel = true,
            Padding = new Thickness(12, 7),
            FontSize = 11.5,
        };
        cancelBtn.Classes.Add("ghost");

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 17,
            TextWrapping = TextWrapping.Wrap,
        };
        heading.Classes.Add("section-title");

        var body = new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = InkSoft,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        buttons.Children.Add(discardBtn);
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(saveBtn);

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20), Spacing = 10 };
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        var choice = UnsavedChangesChoice.Cancel;
        saveBtn.Click += (_, _) =>
        {
            choice = UnsavedChangesChoice.Save;
            dialog.Close();
        };
        discardBtn.Click += (_, _) =>
        {
            choice = UnsavedChangesChoice.Discard;
            dialog.Close();
        };
        cancelBtn.Click += (_, _) =>
        {
            choice = UnsavedChangesChoice.Cancel;
            dialog.Close();
        };

        await dialog.ShowDialog(owner);
        return choice;
    }
}
