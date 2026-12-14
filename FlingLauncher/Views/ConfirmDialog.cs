using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace FlingLauncher.Views;

/// <summary>Small modal confirmation showing exact details before an action with external effects.</summary>
public sealed class ConfirmDialog : Window
{
    ConfirmDialog(string title, string message, string confirmLabel)
    {
        Title = title;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var text = new SelectableTextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16),
        };
        var confirm = new Button { Content = confirmLabel, IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        confirm.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(16, 0, 16, 16),
        };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var root = new StackPanel();
        root.Children.Add(text);
        root.Children.Add(buttons);
        Content = root;
    }

    public static async Task<bool> AskAsync(Window owner, string title, string message,
        string confirmLabel = "Continue")
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel);
        return await dialog.ShowDialog<bool>(owner);
    }
}
