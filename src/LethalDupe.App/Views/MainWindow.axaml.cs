using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LethalDupe.Services;
using LethalDupe.ViewModels;

namespace LethalDupe.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ShellViewModel shell)
                shell.Dialogs = new WindowDialogs(this);
        };
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.IsBusy)
        {
            e.Cancel = true;
            shell.CloseWarning = "A disk operation is still running. Cancel it before closing lethaldupe.";
        }

        base.OnClosing(e);
    }

    private sealed class WindowDialogs(Window window) : IUserDialogs
    {
        public async Task<string?> SaveImageAsync(string suggestedName)
        {
            var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save lethaldupe image",
                SuggestedFileName = suggestedName,
                DefaultExtension = "ldimg",
                FileTypeChoices =
                [
                    new FilePickerFileType("lethaldupe image") { Patterns = ["*.ldimg"] },
                ],
            });
            return file?.TryGetLocalPath();
        }

        public async Task<string?> OpenImageAsync()
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a lethaldupe image",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("lethaldupe image") { Patterns = ["*.ldimg"] },
                    new FilePickerFileType("All files") { Patterns = ["*"] },
                ],
            });
            return files.Count == 0 ? null : files[0].TryGetLocalPath();
        }
    }
}
