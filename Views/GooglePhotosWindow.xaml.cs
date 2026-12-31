using System.IO;
using System.Windows;
using System.Windows.Documents;
using VrcPhotoManager.Services.GooglePhotos;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>Getting photos out of Google Photos: the client file, the login and picking.</summary>
public partial class GooglePhotosWindow : Window
{
    private readonly MainViewModel _vm;

    public GooglePhotosWindow(MainViewModel vm)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        DataContext = _vm = vm;
        if (!vm.GoogleBusy) vm.RefreshGoogle();
        Help.IsExpanded = !vm.CanForgetGoogle && !vm.GoogleBusy;
    }

    private void File_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose Google's client file", Filter = "Client file (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _vm.SaveGoogleClientFile(dialog.FileName);
            Help.IsExpanded = false;
        }
        catch (InvalidDataException ex) { _vm.RefreshGoogle(ex.Message); }
    }

    private async void LogIn_Click(object sender, RoutedEventArgs e) { await _vm.LogInToGoogleAsync(); Activate(); }
    private async void Pick_Click(object sender, RoutedEventArgs e) => await _vm.PickGooglePhotosAsync();
    private void Stop_Click(object sender, RoutedEventArgs e) => _vm.StopGoogle();
    private void Show_Click(object sender, RoutedEventArgs e) => _vm.ShowGooglePhotos();

    private async void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Log out of Google and remove the client file's data from this app?\n\nDownloaded photos stay. To use Google Photos again you need the client file.",
                "Google Photos", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK) await _vm.ForgetGoogleAsync();
    }

    private void Link_Click(object sender, RoutedEventArgs e) => GoogleLogin.OpenBrowser((string)((Hyperlink)sender).Tag);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
