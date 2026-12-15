using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PackagesUI.ViewModels;

namespace PackagesUI.Views;

public partial class MainWindow : Window
{
    private bool _initialized;

    public MainWindow()
    {
        InitializeComponent();
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_initialized || ViewModel is not { } vm)
        {
            return;
        }

        _initialized = true;
        vm.Confirm = ConfirmAsync;
        await vm.InitializeAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string confirm) =>
        await ChoiceDialog.AskAsync(this, title, message, [confirm, "Cancel"], defaultIndex: 0, accentIndex: 0) == 0;

    private async void BrowseRoot_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var options = new FolderPickerOpenOptions { Title = "Pick the folder with your projects", AllowMultiple = false };
        if (!string.IsNullOrWhiteSpace(vm.ProjectRoot) && Directory.Exists(vm.ProjectRoot))
        {
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(vm.ProjectRoot);
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            vm.ProjectRoot = path;
            await vm.ScanCommand.ExecuteAsync(null);
        }
    }

    private async void OpenRoot_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { ProjectRoot: { } root } vm && Directory.Exists(root)
            && !await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(root)))
        {
            vm.StatusMessage = $"Couldn't open {root}.";
        }
    }

    private async void OpenFile_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SlotViewModel slot } || ViewModel is not { } vm)
        {
            return;
        }

        var path = slot.Slot.Location?.FilePath ?? slot.Slot.DeclaredIn;
        if (!await Launcher.LaunchFileInfoAsync(new FileInfo(path)))
        {
            vm.StatusMessage = $"Couldn't open {path}.";
        }
    }

    private async void OpenNuGet_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { SelectedPackageUrl: { } url } vm && !await Launcher.LaunchUriAsync(url))
        {
            vm.StatusMessage = $"Couldn't open {url}.";
        }
    }

    private void Exit_OnClick(object? sender, RoutedEventArgs e) => Close();
}
