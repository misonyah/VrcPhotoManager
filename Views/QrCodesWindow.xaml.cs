using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>The QR codes found in photos, newest first. A link opens only on a click: anyone can hang up a code in a world.</summary>
public partial class QrCodesWindow : Window
{
    private readonly MainViewModel _vm;

    public QrCodesWindow(MainViewModel vm)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        DataContext = _vm = vm;
        vm.RefreshQrCodes();
    }

    private static QrCodeRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as QrCodeRow;

    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Address is { } address) Open(address.AbsoluteUri);
    }

    private void OpenPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.Photo.Model.LocalPath is not { } path) return;
        if (File.Exists(path)) Open(path);
        else _vm.ShowToast("This photo is no longer on the PC.");
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        try
        {
            Clipboard.SetText(row.Code);
            _vm.ShowToast("Copied.");
        }
        catch (COMException) { _vm.ShowToast("The clipboard is in use by another program. Try again."); }
    }

    private void Open(string what)
    {
        try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception ex) { _vm.ShowToast($"Couldn't open it: {ex.Message}"); }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
