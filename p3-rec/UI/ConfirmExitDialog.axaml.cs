using Avalonia.Controls;
using Avalonia.Interactivity;

namespace p3_rec;

/// <summary>Modal "really exit?" dialog; <c>ShowDialog&lt;bool&gt;</c> returns true only when the student chose to exit.</summary>
public partial class ConfirmExitDialog : Window
{
    // Kept for the Avalonia XAML previewer.
    public ConfirmExitDialog()
        : this(ExitConfirmationCatalog.GetExitPrompt(ExitConfirmationKind.StopRecording)!)
    {
    }

    public ConfirmExitDialog(ExitPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        DataContext = prompt;
        InitializeComponent();
        Opened += (_, _) => KeepButton.Focus();
    }

    private void OnKeepClick(object? sender, RoutedEventArgs e) => Close(false);

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close(true);
}
