using Avalonia.Controls;
using Avalonia.Layout;
using OrchardScreen.Desktop.Resources;

namespace OrchardScreen.Linux;

/// <summary>A small modal question with Cancel, which is the default, and a primary action on the right as in the
/// sign-in dialog.</summary>
internal static class ConfirmDialog
{
    public static Task<bool> Show(Window owner, string title, string message, string action)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var confirm = new Button { Content = action, MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = Strings.CommonCancel, MinWidth = 96, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new(24),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = title, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 18, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm },
                },
            },
        };
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<bool>(owner);
    }
}
