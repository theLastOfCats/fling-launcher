using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FlingLauncher.Services;

namespace FlingLauncher.Views;

/// <summary>Small modal confirmation showing exact details before an action with external effects.</summary>
public sealed class ConfirmDialog : Window
{
    ConfirmDialog(string title, string message, string confirmLabel)
    {
        Title = title;
        Width = 560;
        MinWidth = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(20, 14) };
        BindResource(header, Border.BackgroundProperty, "ThemeTopBarBrush");
        BindResource(header, Border.BorderBrushProperty, "ThemeBorderBrush");
        header.Child = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
        };

        var body = new SelectableTextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            LineHeight = 20,
            Margin = new Thickness(20, 16),
        };

        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12) };
        BindResource(footer, Border.BackgroundProperty, "ThemeTopBarBrush");
        BindResource(footer, Border.BorderBrushProperty, "ThemeBorderBrush");
        var cancel = new Button { Content = Localization.T("confirm.cancel"), IsCancel = true };
        var confirm = new Button { Content = confirmLabel, IsDefault = true, Classes = { "primary" } };
        cancel.Click += (_, _) => Close(false);
        confirm.Click += (_, _) => Close(true);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        footer.Child = buttons;

        var root = new StackPanel();
        root.Children.Add(header);
        root.Children.Add(body);
        root.Children.Add(footer);
        Content = root;
    }

    void BindResource(AvaloniaObject target, AvaloniaProperty property, string key) =>
        target.Bind(property, this.GetResourceObservable(key));

    public static async Task<bool> AskAsync(Window owner, string title, string message,
        string? confirmLabel = null)
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel ?? Localization.T("confirm.continue"));
        return await dialog.ShowDialog<bool>(owner);
    }
}
