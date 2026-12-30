using System.Windows;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>Asked before a filter change deselects selected photos it would hide - see
/// MainViewModel.ConfirmDeselectHidden. A small window of its own rather than a MessageBox, so
/// the buttons can say what they do ("Apply and deselect" / "Cancel") instead of Yes/No.</summary>
public partial class ConfirmDeselectWindow : Window
{
    private ConfirmDeselectWindow(DeselectWarning warning)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        MessageText.Text =
            $"{warning.Cause} hides {warning.Hidden} of your {warning.Selected} selected photos. They'll be deselected.";
    }

    /// <summary>True = apply the change. Owner may be null when no app window is active (e.g.
    /// the change came from an MCP request while another program had focus).</summary>
    public static bool Ask(Window? owner, DeselectWarning warning)
    {
        var dialog = new ConfirmDeselectWindow(warning);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        return dialog.ShowDialog() == true;
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
