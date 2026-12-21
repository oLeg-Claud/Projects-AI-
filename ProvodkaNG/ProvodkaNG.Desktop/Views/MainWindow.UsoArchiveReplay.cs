using Avalonia.Interactivity;

namespace ProvodkaNG.Desktop.Views;

public partial class MainWindow
{
    private UsoArchiveReplayWindow? _usoArchiveReplayWindow;

    private void OpenUsoArchiveReplay_Click(object? sender, RoutedEventArgs e)
    {
        if (_usoArchiveReplayWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new UsoArchiveReplayWindow();
        _usoArchiveReplayWindow = window;
        window.Closed += (_, _) => _usoArchiveReplayWindow = null;
        window.Show(this);
    }
}
