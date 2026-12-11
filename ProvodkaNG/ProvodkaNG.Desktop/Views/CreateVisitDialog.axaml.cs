using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Views;

public partial class CreateVisitDialog : Window
{
    private readonly CreateVisitDialogViewModel _viewModel;

    public CreateVisitDialog() : this(new CreateVisitDialogViewModel())
    {
    }

    public CreateVisitDialog(CreateVisitDialogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void CreateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.TryBuildResult(out CreateVisitDialogResult? result) || result is null)
            return;

        Close(result);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }

    private async void BrowseFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Выберите корневую папку для размещения заездов",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                _viewModel.AddWorkDir(path);
        }
    }

    private void RemoveWorkDirButton_Click(object? sender, RoutedEventArgs e)
    {
        _viewModel.RemoveSelectedWorkDir();
    }
}
