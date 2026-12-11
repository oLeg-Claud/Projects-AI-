using Avalonia.Controls;
using Avalonia.Interactivity;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Views;

public partial class CreateRunDialog : Window
{
    private readonly CreateRunDialogViewModel _viewModel;

    public CreateRunDialog() : this(new CreateRunDialogViewModel(
        "Заезд",
        AppContext.BaseDirectory,
        1,
        "КНБК ЗТС + НДМ",
        215.9,
        0.0,
        new ProvodkaNG.Core.Witsml.SensorOffsets()))
    {
    }

    public CreateRunDialog(CreateRunDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void CreateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.TryBuildResult(out CreateRunDialogResult? result) || result is null)
            return;

        Close(result);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
