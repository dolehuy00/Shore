using Avalonia.Controls;
using Avalonia.Interactivity;
using Shore.Android.ViewModels;
using Shore.Core.Localization;

namespace Shore.Android.Views.Pages;

public partial class SettingsPage : UserControl
{
    public SettingsPage() => InitializeComponent();

    /// <summary>"Khôi phục…": the file first, then its password.</summary>
    private async void OnPickBackup(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel main && await Pickers.PickAsync(this, L.T("Chọn bản sao lưu Shore"), allowMultiple: false) is [var file])
        {
            main.Settings.StartRestore(file);
        }
    }
}
