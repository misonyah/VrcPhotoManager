using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery.CleanUp;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>A suggested photo; clicking it marks it for removal.</summary>
public sealed class CleanUpItem(PhotoViewModel photo) : INotifyPropertyChanged
{
    private bool _marked;
    public PhotoViewModel Photo { get; } = photo;
    public string Caption => $"{Photo.WorldName}";
    public string Tip => $"{Photo.FileName}\n{Photo.WorldName}\nClick to mark it for removal, right-click to see it large.";
    public bool Marked { get => _marked; set { _marked = value; PropertyChanged?.Invoke(this, new(nameof(Marked))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record CleanUpRow(string? Title, CleanUpReason Reason, IReadOnlyList<CleanUpItem> Items)
{
    public bool HasTitle => Title is not null;
    public string MarkText => Reason == CleanUpReason.Repeat ? "Mark all but the sharpest" : "Mark all";
}

/// <summary>Photos the gallery may be better without, grouped by reason. Nothing is marked until the user does it.</summary>
public partial class CleanUpWindow : Window
{
    private const int PerRow = 5;
    private readonly MainViewModel _vm;
    private readonly CancellationTokenSource _closing = new();
    private readonly List<(CleanUpReason Reason, List<CleanUpItem> Items)> _sets = [];

    public CleanUpWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Loaded += async (_, _) => await FindAsync();
        Closed += (_, _) => _closing.Cancel();
    }

    private static string TitleOf(CleanUpReason reason) => reason switch
    {
        CleanUpReason.Repeat => "The same shot more than once",
        CleanUpReason.QrCode => "QR codes",
        CleanUpReason.Print => "Prints",
        CleanUpReason.FlatBackground => "One plain background colour",
        CleanUpReason.BrokenAvatar => "Avatar errors (pink)",
        CleanUpReason.Dark => "Very dark",
        _ => "Blurry, or little to see",
    };

    private async Task FindAsync()
    {
        SummaryText.Text = "Looking at the gallery's photos…";
        try
        {
            var progress = new Progress<(int Done, int Total)>(p => { Progress.Maximum = p.Total; Progress.Value = p.Done; });
            var (found, looked, without) = await _vm.FindCleanUpAsync(progress, _closing.Token);
            var photos = _vm.PhotosById();
            foreach (var s in found)
                if (s.Photos.All(photos.ContainsKey)) _sets.Add((s.Reason, [.. s.Photos.Select(id => new CleanUpItem(photos[id]))]));
            Progress.Visibility = Visibility.Collapsed;
            SummaryText.Text = _sets.Count == 0 ? $"Nothing to suggest in {looked} photos."
                : $"{_sets.Sum(s => s.Items.Count)} of {looked} photos to look at. Click the ones to remove, right-click to see one large."
                    + (without > 0 ? $" {without} photos have no small picture yet and were skipped." : "");
            ShowRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SummaryText.Text = $"Couldn't look at the photos: {ex.Message}"; }
    }

    private void ShowRows()
    {
        var rows = new List<CleanUpRow>();
        foreach (var section in _sets.GroupBy(s => s.Reason))
        {
            string? title = $"{TitleOf(section.Key)} ({section.Sum(s => s.Items.Count)})";
            // Shots of the same thing get a row of their own, the rest is filled up.
            var chunks = section.Key == CleanUpReason.Repeat ? section.SelectMany(s => s.Items.Chunk(PerRow)) : section.SelectMany(s => s.Items).Chunk(PerRow);
            foreach (var chunk in chunks) { rows.Add(new CleanUpRow(title, section.Key, chunk)); title = null; }
        }
        Rows.ItemsSource = rows;
        ShowCounts();
    }

    private IEnumerable<CleanUpItem> Items => _sets.SelectMany(s => s.Items);

    private void ShowCounts()
    {
        int marked = Items.Count(i => i.Marked), others = Items.Count() - marked;
        RemoveButton.Content = $"Remove {marked} from gallery";
        RemoveButton.IsEnabled = marked > 0;
        KeepButton.Content = $"Keep the other {others}";
        KeepButton.IsEnabled = others > 0;
    }

    private void Item_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CleanUpItem item) return;
        item.Marked = !item.Marked;
        ShowCounts();
    }

    private void MarkSection_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CleanUpRow row) return;
        var items = _sets.Where(s => s.Reason == row.Reason).SelectMany(s => row.Reason == CleanUpReason.Repeat ? s.Items.Skip(1) : s.Items).ToList();
        bool mark = items.Any(i => !i.Marked);
        foreach (var i in items) i.Marked = mark;
        ShowCounts();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var marked = Items.Where(i => i.Marked).ToList();
        _vm.RemoveFromGallery([.. marked.Select(i => i.Photo)]);
        Forget(marked);
        SummaryText.Text = $"{marked.Count} photos removed from the gallery.";
    }

    private void Keep_Click(object sender, RoutedEventArgs e)
    {
        var others = Items.Where(i => !i.Marked).ToList();
        _vm.KeepInGallery(others.Select(i => i.Photo.Model.Id));
        Forget(others);
        SummaryText.Text = $"{others.Count} photos stay and won't be suggested again.";
    }

    private void Forget(IEnumerable<CleanUpItem> items)
    {
        var gone = items.ToHashSet();
        foreach (var s in _sets) s.Items.RemoveAll(gone.Contains);
        // Of a repeated shot that has one photo left there is nothing to choose any more.
        _sets.RemoveAll(s => s.Items.Count == 0 || s.Reason == CleanUpReason.Repeat && s.Items.Count == 1 && !s.Items[0].Marked);
        ShowRows();
    }

    private async void Enlarge_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // or the same click closes it again
        if ((sender as FrameworkElement)?.DataContext is not CleanUpItem item) return;
        LargeImage.Source = item.Photo.Thumbnail;
        LargeCaption.Text = $"{item.Photo.FileName}   {item.Photo.WorldName}";
        LargeView.Visibility = Visibility.Visible;
        string? path = item.Photo.Model.LocalPath;
        string caption = LargeCaption.Text;
        var large = await Task.Run(() =>
        {
            try
            {
                if (path is null || !File.Exists(path)) return null;
                var picture = new BitmapImage();
                picture.BeginInit();
                picture.UriSource = new Uri(path);
                picture.DecodePixelWidth = 2048;
                picture.CacheOption = BitmapCacheOption.OnLoad;
                picture.EndInit();
                picture.Freeze();
                return picture;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException) { return null; }
        });
        if (large is not null && LargeCaption.Text == caption) LargeImage.Source = large;
    }

    private void LargeView_Click(object sender, MouseButtonEventArgs e) => LargeView.Visibility = Visibility.Collapsed;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (LargeView.Visibility == Visibility.Visible) LargeView.Visibility = Visibility.Collapsed;
        else Close();
        e.Handled = true;
    }
}
