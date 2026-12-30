using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>Goes through the photos whose sharing is worth a decision, one at a time (see
/// SharePolicy.ReviewOrder). Every choice is saved and applies at once.</summary>
public partial class RatingReviewWindow : Window
{
    private readonly IReadOnlyList<PhotoViewModel> _queue;
    private readonly PhotoSourceResolver _resolver;
    private int _index;

    public RatingReviewWindow(IReadOnlyList<PhotoViewModel> queue, PhotoSourceResolver resolver)
    {
        InitializeComponent();
        _queue = queue;
        _resolver = resolver;
        Loaded += async (_, _) => await ShowCurrentAsync();
    }

    private PhotoViewModel? Current => _index < _queue.Count ? _queue[_index] : null;

    private async Task ShowCurrentAsync()
    {
        int shown = _index;
        var photo = Current;
        PhotoImage.Source = null;
        MessageText.Text = "";
        UndoButton.IsEnabled = _index > 0;
        OkButton.IsEnabled = NeverButton.IsEnabled = SkipButton.IsEnabled = photo is not null;
        if (photo is null)
        {
            int blockedOnline = _queue.Count(p => p.RemoteStatus == RemoteStatus.Uploaded && p.ShareDecision == SharePolicy.Never);
            ProgressText.Text = ReasonText.Text = "";
            MessageText.Text = _queue.Count == 0 ? "Nothing to review." : "All done.";
            if (blockedOnline > 0)
                MessageText.Text += $"\n\n{blockedOnline} of the photos you marked Never share are still on VRCDN.\n" +
                    "Set the Status filter to \"Blocked, on VRCDN\" to select and remove them.";
            return;
        }

        ProgressText.Text = $"{_index + 1} of {_queue.Count}   {photo.FileName}";
        string score = photo.Model.UnsafeScore is double s ? $" (NSFW score {s:0.00})" : "";
        ReasonText.Text = (photo.RemoteStatus == RemoteStatus.Uploaded ? "ON VRCDN NOW. " : "") +
            $"Rated {photo.Rating ?? "nothing yet"}{score}. " +
            (photo.BlockReason is null ? "Can be shared unless you say no." : "Blocked unless you say it's OK.");
        try
        {
            string path = await _resolver.ResolveLocalPathAsync(photo.Model);
            var bitmap = await Task.Run(() =>
            {
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.DecodePixelWidth = 1600;
                b.UriSource = new Uri(path);
                b.EndInit();
                b.Freeze();
                return b;
            });
            if (shown == _index) PhotoImage.Source = bitmap;
        }
        catch (Exception ex)
        {
            if (shown == _index) MessageText.Text = $"Couldn't open this photo: {ex.Message}";
        }
    }

    private async Task DecideAsync(string? decision)
    {
        // Without the picture on screen a key press would be a decision about a photo not yet seen.
        if (Current is not { } photo || (decision is not null && PhotoImage.Source is null)) return;
        if (decision is not null) photo.SetShareDecision(decision);
        _index++;
        await ShowCurrentAsync();
    }

    private async Task UndoAsync()
    {
        if (_index == 0) return;
        _index--;
        _queue[_index].SetShareDecision(null);
        await ShowCurrentAsync();
    }

    private async void Ok_Click(object sender, RoutedEventArgs e) => await DecideAsync(SharePolicy.Ok);
    private async void Never_Click(object sender, RoutedEventArgs e) => await DecideAsync(SharePolicy.Never);
    private async void Skip_Click(object sender, RoutedEventArgs e) => await DecideAsync(null);
    private async void Undo_Click(object sender, RoutedEventArgs e) => await UndoAsync();

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.IsRepeat) { e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.O: e.Handled = true; await DecideAsync(SharePolicy.Ok); break;
            case Key.N: e.Handled = true; await DecideAsync(SharePolicy.Never); break;
            case Key.Space: e.Handled = true; await DecideAsync(null); break;
            case Key.Back: e.Handled = true; await UndoAsync(); break;
            case Key.Escape: e.Handled = true; Close(); break;
        }
    }
}
