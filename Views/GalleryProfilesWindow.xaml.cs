using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>The galleries of the world: names, order, which one an instance starts with, hidden or not.</summary>
public partial class GalleryProfilesWindow : Window
{
    private readonly MainViewModel _vm;

    public GalleryProfilesWindow(MainViewModel vm)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        DataContext = _vm = vm;
        vm.RefreshGalleryProfiles();
    }

    private static GalleryProfileRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as GalleryProfileRow;

    private async void Do(Func<Task> work)
    {
        ProblemText.Text = "";
        try { await work(); }
        catch (Exception ex)
        {
            _vm.RefreshGalleryProfiles();
            ProblemText.Text = ex.Message;
        }
    }

    private void Up_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) Do(() => _vm.MoveProfileAsync(r.Slot, -1)); }
    private void Down_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) Do(() => _vm.MoveProfileAsync(r.Slot, 1)); }
    private void Default_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { IsDefault: false } r) Do(() => _vm.MakeDefaultProfileAsync(r.Slot)); }
    private void Hidden_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) Do(() => _vm.HideProfileAsync(r.Slot, !r.Hidden)); }
    private void Show_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is { } r) _vm.ShowProfilePhotos(r.Slot); }

    private void Name_LostFocus(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } r || sender is not TextBox box || box.Text.Trim() == r.Name) return;
        string name = box.Text;
        Do(() => _vm.RenameProfileAsync(r.Slot, name));
    }

    private void Name_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Name_LostFocus(sender, e);
    }

    private void Add_Click(object sender, RoutedEventArgs e) => Do(async () =>
    {
        if (await _vm.AddProfileAsync(NewNameBox.Text) is not null) NewNameBox.Clear();
    });

    private void NewNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Add_Click(sender, e);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } r) return;
        var (photos, only) = _vm.ProfileUse(r.Slot);
        if (MessageBox.Show(this, $"Delete the gallery \u201c{r.Name}\u201d?\n\nIt has {photos} photos. They stay on this PC and on VRCDN; {only} of them are in no other gallery and won't be in the world any more.",
                "Delete gallery", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Do(() => _vm.DeleteProfileAsync(r.Slot));
    }

    private void MakeRoom_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, $"Make room for {Services.Gallery.Dynamic.GalleryProfiles.Slots} galleries?\n\nThis creates {_vm.MissingForProfiles} more secret gists on your GitHub account, which takes about 15 minutes. "
                + "The photos that are online stay as they are.\n\nAfterwards, build and upload the world once more with the file this saves.",
                "Make room for more galleries", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Do(_vm.MakeRoomForProfilesAsync);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
