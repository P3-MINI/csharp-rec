using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace p3_rec;

public partial class MainWindow : Window
{
    private readonly RecorderService _recorder;
    private readonly Func<Task> _requestExitAsync;
    private readonly DispatcherTimer _timer;

    public bool AllowClose { get; set; }

    public MainWindow() : this(new RecorderService(), static () => Task.CompletedTask)
    {
    }

    public MainWindow(RecorderService recorder, Func<Task> requestExitAsync)
    {
        _recorder = recorder;
        _requestExitAsync = requestExitAsync;

        InitializeComponent();

        UserText.Text = _recorder.Username;
        HostText.Text = _recorder.Hostname;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => ElapsedText.Text = _recorder.Elapsed.ToString(@"hh\:mm\:ss");
        _timer.Start();

        _recorder.StateChanged += () => Dispatcher.UIThread.Post(RefreshState);
        RefreshState();
    }

    public void RefreshState()
    {
        HostText.Text = _recorder.Hostname;
        ElapsedText.Text = _recorder.Elapsed.ToString(@"hh\:mm\:ss");

        switch (_recorder.State)
        {
            case RecorderState.Initializing:
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#F59E0B"));
                StatusText.Text = "Initializing...";
                ErrorText.IsVisible = false;
                HideButton.IsEnabled = true;
                StopButton.IsEnabled = true;
                break;

            case RecorderState.Recording:
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#22C55E"));
                StatusText.Text = "Recording in progress";
                ErrorText.IsVisible = false;
                HideButton.IsEnabled = true;
                StopButton.IsEnabled = true;
                break;

            case RecorderState.Stopping:
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#F59E0B"));
                StatusText.Text = "Stopping...";
                HideButton.IsEnabled = false;
                StopButton.IsEnabled = false;
                break;

            case RecorderState.Stopped:
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#6B7280"));
                StatusText.Text = "Recording stopped";
                HideButton.IsEnabled = false;
                StopButton.IsEnabled = true;
                StopButton.Content = "Exit";
                break;

            case RecorderState.Error:
                StatusDot.Fill = new SolidColorBrush(Color.Parse("#EF4444"));
                StatusText.Text = "Recording error";
                ErrorText.Text = _recorder.ErrorMessage ?? "Unknown error";
                ErrorText.IsVisible = true;
                HideButton.IsVisible = false;
                HintText.Text = string.Empty;
                StopButton.IsEnabled = true;
                StopButton.Content = "Exit";
                Show();
                Activate();
                break;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose && _recorder.State is RecorderState.Initializing or RecorderState.Recording)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _timer.Stop();
        base.OnClosing(e);
    }

    private void OnHideClick(object? sender, RoutedEventArgs e)
    {
        Hide();
    }

    private async void OnStopClick(object? sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        HideButton.IsEnabled = false;
        await _requestExitAsync();
    }
}
