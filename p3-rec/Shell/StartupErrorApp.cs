using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;

namespace p3_rec;

/// <summary>
/// Minimal app that only shows one message and exits. Used when FairPlay cannot start (e.g. another instance
/// is stuck), so a launch from the desktop icon never fails silently: stderr is invisible there.
/// </summary>
internal sealed class StartupErrorApp(string title, string message) : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var ok = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true, IsCancel = true };
            var window = new Window
            {
                Title = title,
                Width = 420,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 14,
                    Children =
                    {
                        new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                        ok
                    }
                }
            };
            ok.Click += (_, _) => window.Close();
            window.Opened += (_, _) => ok.Focus();
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static void Show(string title, string message, string[] args)
    {
        try
        {
            AppBuilder.Configure(() => new StartupErrorApp(title, message))
                .UsePlatformDetect()
                .WithInterFont()
                .StartWithClassicDesktopLifetime(args);
        }
        catch
        {
            // No display available: the caller has already written the message to stderr and the log.
        }
    }
}
