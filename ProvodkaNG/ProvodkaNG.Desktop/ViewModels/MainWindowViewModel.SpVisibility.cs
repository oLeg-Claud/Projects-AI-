using CommunityToolkit.Mvvm.ComponentModel;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    private bool _showSpThreshold = true;

    [ObservableProperty]
    private bool _showSpDiagnostics = true;
}
