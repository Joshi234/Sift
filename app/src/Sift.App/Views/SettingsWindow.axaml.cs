using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Sift.App.ViewModels;

namespace Sift.App.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Close(true);
        CancelButton.Click += (_, _) => Close(false);
        ResetDirButton.Click += (_, _) => (DataContext as SettingsViewModel)?.ResetCacheDir();
        BrowseDirButton.Click += async (_, _) => await BrowseAsync();
        ClearButton.Click += async (_, _) => await ClearAsync();
    }

    private async Task BrowseAsync()
    {
        if (DataContext is not SettingsViewModel vm) return;
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Cache folder", AllowMultiple = false });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) vm.CacheDir = Path.GetFullPath(path);
    }

    private async Task ClearAsync()
    {
        if (DataContext is not SettingsViewModel vm) return;
        var confirm = new ConfirmWindow("Clear disk cache",
            "Delete all saved caches from disk?\nThey are rebuilt the next time you open a folder.");
        if (await confirm.ShowDialog<bool>(this)) await vm.ClearDiskCacheAsync();
    }
}

/// <summary>A small Yes / No dialog in the app's style.</summary>
public sealed class ConfirmWindow : Window
{
    public ConfirmWindow(string title, string message)
    {
        Title = title;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var yes = new Button { Content = "Yes", MinWidth = 80, IsDefault = true };
        var no = new Button { Content = "No", MinWidth = 80, IsCancel = true };
        yes.Click += (_, _) => Close(true);
        no.Click += (_, _) => Close(false);
        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18, 16), Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8, Children = { yes, no },
                },
            },
        };
    }
}
