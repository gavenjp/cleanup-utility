using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;

namespace CleanupUtility.App;

/// <summary>
/// The app's own message box: same calls and results as MessageBox, but drawn in the app's
/// theme instead of a stock white Windows box. Ctrl+C copies the message, like MessageBox.
/// </summary>
public sealed class Dialog : Window
{
    private MessageBoxResult _result;

    public static MessageBoxResult Show(Window? owner, string text, string caption = "",
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
    {
        var d = new Dialog(owner, text, caption, buttons, image);
        d.ShowDialog();
        return d._result;
    }

    /// <summary>
    /// For erasing a drive: the red button stays off until the drive letter is typed, so a stray
    /// Enter or a click on the wrong drive can't start it. Enter does nothing; Esc cancels.
    /// </summary>
    public static bool ConfirmTyped(Window? owner, string text, string caption, string mustType, string action)
    {
        var d = new Dialog(owner, text, caption, MessageBoxButton.OKCancel, MessageBoxImage.Warning, mustType, action);
        d.ShowDialog();
        return d._result == MessageBoxResult.OK;
    }

    private Dialog(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image,
        string? mustType = null, string? action = null)
    {
        Title = string.IsNullOrEmpty(caption) ? AppPathsName : caption;
        if (owner is { IsLoaded: true, IsVisible: true } && owner.WindowState != WindowState.Minimized)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;

        ResizeMode = ResizeMode.NoResize;
        MinWidth = 380;
        MaxWidth = 600;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, "Panel");
        // No Windows title bar here either; the title strip drags the dialog.
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 44, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0, 0, 0, 1), CornerRadius = default, UseAeroCaptionButtons = false,
        });
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);

        // What closing (X, Alt+F4) means: the safe answer.
        _result = buttons switch
        {
            MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Title row: icon, title, close button
        var head = new DockPanel { Margin = new Thickness(20, 0, 0, 0), Height = 44 };
        var close = new Button { Content = "\uE8BB", ToolTip = "Close" };
        close.SetResourceReference(StyleProperty, "CloseCaptionButton");
        System.Windows.Automation.AutomationProperties.SetName(close, "Close");
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var (glyph, brush) = image switch
        {
            MessageBoxImage.Warning => ("\uE7BA", "Warn"),
            MessageBoxImage.Error => ("\uEA39", "Bad"),
            MessageBoxImage.Question => ("\uE9CE", "Accent"),
            MessageBoxImage.Information => ("\uE946", "Accent"),
            _ => ((string?)null, "Accent"),
        };
        if (glyph != null)
        {
            var icon = new TextBlock
            {
                Text = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
                FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
            head.Children.Add(icon);
        }
        head.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        root.Children.Add(head);

        // Message
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
        TextBox? typed = null;
        UIElement content = message;
        if (mustType != null)
        {
            typed = new TextBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 3, 4, 3) };
            System.Windows.Automation.AutomationProperties.SetName(typed, $"Type {mustType} to confirm");
            var prompt = new TextBlock { Text = $"Type {mustType} to confirm:", Margin = new Thickness(0, 14, 0, 6), FontWeight = FontWeights.SemiBold };
            var stack = new StackPanel();
            stack.Children.Add(message);
            stack.Children.Add(prompt);
            stack.Children.Add(typed);
            content = stack;
        }
        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 440,
            Margin = new Thickness(20, 4, 20, 20), Focusable = false, Content = content,
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // Buttons, on a footer strip like Windows 11 dialogs
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string label, MessageBoxResult result, bool primary, bool isDefault, bool isCancel)
        {
            var b = new Button
            {
                Content = label, MinWidth = 96, Margin = new Thickness(row.Children.Count == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = isDefault, IsCancel = isCancel,
            };
            if (primary) b.SetResourceReference(StyleProperty, "PrimaryButton");
            b.Click += (_, _) => { _result = result; Close(); };
            row.Children.Add(b);
        }
        if (typed != null)
        {
            Add(action ?? "OK", MessageBoxResult.OK, false, false, false);
            Add("Cancel", MessageBoxResult.Cancel, false, false, true);
            var go = (Button)row.Children[0];
            go.SetResourceReference(StyleProperty, "DangerButton");
            go.IsEnabled = false;
            // "E", "e" or "E:" all count; anything else keeps the button off.
            typed.TextChanged += (_, _) =>
                go.IsEnabled = typed.Text.Trim().TrimEnd(':').Equals(mustType!.TrimEnd(':'), StringComparison.OrdinalIgnoreCase);
        }
        else switch (buttons)
        {
            case MessageBoxButton.OKCancel:
                Add("OK", MessageBoxResult.OK, true, true, false);
                Add("Cancel", MessageBoxResult.Cancel, false, false, true);
                break;
            case MessageBoxButton.YesNo:
                Add("Yes", MessageBoxResult.Yes, true, true, false);
                Add("No", MessageBoxResult.No, false, false, true);
                break;
            case MessageBoxButton.YesNoCancel:
                Add("Yes", MessageBoxResult.Yes, true, true, false);
                Add("No", MessageBoxResult.No, false, false, false);
                Add("Cancel", MessageBoxResult.Cancel, false, false, true);
                break;
            default:
                Add("OK", MessageBoxResult.OK, true, true, true);
                break;
        }
        var foot = new Border { Padding = new Thickness(20, 14, 20, 14), BorderThickness = new Thickness(0, 1, 0, 0), Child = row };
        foot.SetResourceReference(Border.BackgroundProperty, "Bg");
        foot.SetResourceReference(Border.BorderBrushProperty, "Line");
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);

        var frame = new Border { BorderThickness = new Thickness(1), Child = root };
        frame.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content = frame;

        // Size to the content ourselves: SizeToContent with WindowChrome counts the hidden frame
        // and leaves a black strip along the right and bottom.
        frame.Measure(new Size(MaxWidth, 1200));
        Width = Math.Max(MinWidth, Math.Ceiling(frame.DesiredSize.Width));
        Height = Math.Ceiling(frame.DesiredSize.Height);

        Loaded += (_, _) => { if (typed != null) typed.Focus(); else ((Button)row.Children[0]).Focus(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                try { Clipboard.SetText(Title + "\n\n" + text); } catch (COMException) { }
                e.Handled = true;
            }
        };
    }

    private static string AppPathsName => Core.AppPaths.AppName;
}
