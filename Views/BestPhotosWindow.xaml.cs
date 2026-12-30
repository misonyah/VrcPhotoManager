using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.BestPhotos;
using VrcPhotoManager.ViewModels;

namespace VrcPhotoManager.Views;

/// <summary>A photo in one of the Best Photos lists; clicking it switches Included.</summary>
public sealed class PickItem(PhotoViewModel photo, bool included, string caption, PhotoViewModel? keptInstead = null, string? tip = null) : INotifyPropertyChanged
{
    private bool _included = included;
    private BitmapSource? _picture;

    public PhotoViewModel Photo { get; } = photo;
    public PhotoViewModel? KeptInstead { get; } = keptInstead;
    public bool HasKept => KeptInstead is not null;
    public string Caption { get; } = caption;
    public double CaptionWidth => HasKept ? 566 : 280;
    public string Tip { get; } = tip ?? caption;
    public bool Included { get => _included; set { _included = value; Changed(); } }

    /// <summary>The large version, only loaded in Choose.</summary>
    public BitmapSource? Picture { get => _picture; set { _picture = value; Changed(); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Finds the best photo of each moment. The user settles close calls in Choose; the other two
/// tabs list what to upload and which repeats can leave VRCDN, and only select those photos in the app.</summary>
public partial class BestPhotosWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly IReadOnlyDictionary<long, PhotoViewModel> _photos;
    private readonly CancellationTokenSource _closing = new();
    private readonly HashSet<string> _leftOut;

    private IReadOnlyList<PhotoViewModel> _toMeasure = [];
    private bool _measuring;
    private BestPhotosState? _state;

    /// <summary>The close calls as they were when the lists were last worked out; choices don't reshuffle it.</summary>
    private IReadOnlyList<RankedMoment> _queue = [];
    private int _index;
    private IReadOnlyList<PickItem> _choice = [];
    private readonly Stack<(IReadOnlyCollection<long> Ids, IReadOnlyCollection<MomentChoice>? Earlier)> _history = new();
    private bool _choicesChanged;
    private List<PickItem> _uploads = [];
    private List<PickItem> _repeats = [];

    public BestPhotosWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _photos = vm.PhotosById();
        _leftOut = vm.GetBestPhotosLeftOut();
        Loaded += async (_, _) => { await RefreshMeasurePanelAsync(); await RefreshAsync(); };
        Closed += (_, _) => _closing.Cancel();
    }

    // ---- measuring ----

    private async Task RefreshMeasurePanelAsync()
    {
        (_toMeasure, int noFaceScan) = await _vm.GetUnmeasuredPhotosAsync();
        string faceNote = noFaceScan > 0 ? $" {noFaceScan} more need Detect Faces first." : "";
        MeasureText.Text = (_toMeasure.Count > 0
            ? $"{_toMeasure.Count} photos haven't been measured yet (smiles, eyes, sharpness), so they aren't in the lists below."
            : "") + faceNote;
        MeasureButton.Content = "Measure photos";
        MeasureButton.Visibility = _toMeasure.Count > 0 && _vm.CanMeasurePhotos ? Visibility.Visible : Visibility.Collapsed;
        MeasurePanel.Visibility = MeasureText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MeasureProgress.Visibility = Visibility.Hidden;
    }

    private CancellationTokenSource? _measureStop;

    private async void Measure_Click(object sender, RoutedEventArgs e)
    {
        if (_measuring) { _measureStop?.Cancel(); return; }
        _measuring = true;
        _measureStop = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        MeasureButton.Content = "Stop";
        MeasureProgress.Visibility = Visibility.Visible;
        MeasureProgress.Maximum = _toMeasure.Count;
        MeasureProgress.Value = 0;
        var clock = Stopwatch.StartNew();
        int total = _toMeasure.Count, failed = 0;
        string? problem = null;
        var progress = new Progress<int>(done =>
        {
            if (!_measuring) return;
            MeasureProgress.Value = done;
            var left = TimeSpan.FromSeconds(clock.Elapsed.TotalSeconds / done * (total - done));
            MeasureText.Text = $"Measuring {done} of {total}, about {Math.Ceiling(left.TotalMinutes):0} min left. You can stop and go on later.";
        });
        try { failed = await _vm.MeasurePhotosAsync(_toMeasure, progress, _measureStop.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { problem = ex.Message; }
        finally { _measuring = false; }
        if (_closing.IsCancellationRequested) return;
        await RefreshMeasurePanelAsync();
        if (problem is not null) MeasureText.Text = $"Measuring stopped: {problem}";
        else if (failed > 0) MeasureText.Text = $"{failed} photos couldn't be opened, so they were left out.";
        await RefreshAsync();
    }

    // ---- lists ----

    private async Task RefreshAsync()
    {
        SummaryText.Text = "Working out the best photos...";
        try { _state = await _vm.GetBestPhotosAsync(); }
        catch (Exception ex) { SummaryText.Text = $"Couldn't work out the best photos: {ex.Message}"; return; }
        if (_closing.IsCancellationRequested) return;
        _choicesChanged = false;

        var s = _state;
        SummaryText.Text = $"{s.Photos} photos show {s.Moments} different moments. " +
            $"{s.Plan.Uploads.Count} best photos aren't on VRCDN yet, and {s.Plan.Repeats.Count} photos there are repeats.";
        var t = s.Training;
        LearningText.Text = t.UseLearned
            ? $"Using your taste: it agrees with {t.LearnedAccuracy:P0} of your {t.Moments} choices, the standard rules with {t.StandardAccuracy:P0}."
            : t.Moments < PickTrainer.MinMoments
                ? $"Using the standard rules. After {PickTrainer.MinMoments} choices it checks whether it can learn your taste ({t.Moments} so far)."
                : $"Using the standard rules: they agree with {t.StandardAccuracy:P0} of your {t.Moments} choices, and learning from them isn't clearly better yet.";

        _queue = s.CloseCalls;
        _index = 0;
        _history.Clear();

        bool showLeftOut = ShowLeftOutBox.IsChecked == true;
        _uploads = [.. s.Plan.Uploads.Where(u => _photos.ContainsKey(u.Photo.Id) && (showLeftOut || !_leftOut.Contains("u" + u.Photo.Id))).Select(u => new PickItem(_photos[u.Photo.Id],
            !_leftOut.Contains("u" + u.Photo.Id), u.From.Reasons.Count > 0 ? string.Join(", ", u.From.Reasons) : u.Photo.Time.ToString("d MMM yyyy"),
            tip: $"{_photos[u.Photo.Id].FileName}\n{_photos[u.Photo.Id].WorldName}\nClick to leave it out or put it back, right-click to see it large."))];
        _repeats = [.. s.Plan.Repeats.Where(r => _photos.ContainsKey(r.Photo.Id) && (showLeftOut || !_leftOut.Contains("r" + r.Photo.Id))).Select(r => new PickItem(_photos[r.Photo.Id],
            !_leftOut.Contains("r" + r.Photo.Id),
            r.KeptInstead is null ? "You kept none of this moment."
                : r.KeptInstead.Uploaded ? "Remove the left one, keep the right one."
                : "Later: the right one is better but isn't on VRCDN yet. Upload it first.",
            r.KeptInstead is null ? null : _photos.GetValueOrDefault(r.KeptInstead.Id),
            $"{_photos[r.Photo.Id].FileName}\nClick to leave it on VRCDN, right-click to see it large."))];
        UploadText.Text = $"Most worthwhile first. About {s.Plan.UploadsThatFit} fit in the space you have now. Click a photo to leave it out, right-click to see it large.";
        UploadCountBox.Text = s.Plan.UploadsThatFit.ToString();
        ShowUploads();
        RepeatsList.ItemsSource = _repeats.Chunk(2).ToList();
        RepeatsText.Text = _repeats.Count == 0 ? "No repeats on VRCDN."
            : "The left photo goes, the right one stays. Click a photo to leave it on VRCDN, right-click to see it large. The gallery follows with its next update.";
        int leftOut = s.Plan.Uploads.Count(u => _leftOut.Contains("u" + u.Photo.Id)) + s.Plan.Repeats.Count(r => _leftOut.Contains("r" + r.Photo.Id));
        ShowLeftOutBox.Content = $"Show the {leftOut} photos you left out before";
        ShowLeftOutBox.Visibility = leftOut > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCounts();
        // Last: it waits for the large pictures to load.
        await ShowChoiceAsync();
    }

    private void ShowUploads()
    {
        int count = int.TryParse(UploadCountBox.Text, out int n) ? Math.Clamp(n, 0, _uploads.Count) : 0;
        // Photos already left out don't use up a place.
        int taken = 0;
        UploadList.ItemsSource = _uploads.TakeWhile(u => (u.Included ? taken++ : taken) < count).Chunk(4).ToList();
        UpdateCounts();
    }

    private IEnumerable<PickItem> ShownUploads => (UploadList.ItemsSource as List<PickItem[]> ?? []).SelectMany(r => r).Where(i => i.Included);

    private void UpdateCounts()
    {
        int uploads = ShownUploads.Count(), repeats = RepeatsToRemove.Count(), later = _repeats.Count(r => r.Included) - repeats;
        RepeatsLater.Text = later > 0 ? $"{later} more can go once the better photo of that moment is uploaded." : "";
        ChooseTab.Header = $"Choose ({Math.Max(0, _queue.Count - _index)})";
        UploadTab.Header = $"Upload ({uploads})";
        RepeatsTab.Header = $"Repeats on VRCDN ({repeats})";
        UploadNowButton.Content = $"Upload these {uploads}";
        UploadNowButton.IsEnabled = uploads > 0 && _vm.CanUseVrcdn;
        SelectUploadsButton.IsEnabled = uploads > 0;
        RemoveNowButton.Content = $"Remove these {repeats} from VRCDN…";
        RemoveNowButton.IsEnabled = repeats > 0 && _vm.CanUseVrcdn;
        SelectRepeatsButton.IsEnabled = repeats > 0;
    }

    private void PickItem_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PickItem item) Toggle(item);
    }

    private void Toggle(PickItem item)
    {
        item.Included = !item.Included;
        string key = (_repeats.Contains(item) ? "r" : "u") + item.Photo.Model.Id;
        if (item.Included) _leftOut.Remove(key);
        else _leftOut.Add(key);
        _vm.SaveBestPhotosLeftOut(_leftOut);
        UpdateCounts();
    }

    private async void ShowLeftOut_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void Enlarge_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PickItem item) return;
        // In a repeats pair, whichever of the two was clicked.
        OpenLargeView(item, second: e.OriginalSource is Image { Name: "KeptImage" });
    }

    private void EnlargeButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PickItem item) OpenLargeView(item);
    }

    private void LargeButton_Click(object sender, RoutedEventArgs e) => OpenLargeViewOfChoice();

    // ---- large view: flips through the photos of the current tab ----

    private List<(PickItem Item, PhotoViewModel Photo)> _slides = [];
    private int _slide;
    private readonly Dictionary<long, Task<BitmapImage?>> _largePictures = [];

    private bool Choosing => Tabs.SelectedItem == ChooseTab;

    private void OpenLargeViewOfChoice()
    {
        if (_choice.Count > 0) OpenLargeView(_choice.FirstOrDefault(c => c.Included) ?? _choice[0]);
    }

    private void OpenLargeView(PickItem item, bool second = false)
    {
        IEnumerable<PickItem> items = Choosing ? _choice : Tabs.SelectedItem == RepeatsTab ? _repeats
            : (UploadList.ItemsSource as List<PickItem[]> ?? []).SelectMany(r => r);
        _slides = [.. items.SelectMany(i => i.KeptInstead is null ? [(i, i.Photo)] : new[] { (i, i.Photo), (i, i.KeptInstead) })];
        _slide = _slides.FindIndex(s => s.Item == item) + (second ? 1 : 0);
        LargeView.Visibility = Visibility.Visible;
        ShowSlide();
    }

    private async void ShowSlide()
    {
        int shown = _slide;
        var (item, photo) = _slides[shown];
        // The neighbours too, so flipping back and forth is instant.
        var near = Enumerable.Range(shown - 2, 5).Where(i => i >= 0 && i < _slides.Count).Select(i => _slides[i].Photo).ToList();
        foreach (long id in _largePictures.Keys.Except(near.Select(p => p.Model.Id)).ToList()) _largePictures.Remove(id);
        foreach (var p in near.Prepend(photo))
        {
            if (!_largePictures.ContainsKey(p.Model.Id)) _largePictures[p.Model.Id] = LoadLargeAsync(p.Model.LocalPath);
        }

        UpdateLargeCaption();
        var picture = _largePictures[photo.Model.Id];
        if (!picture.IsCompleted) LargeImage.Source = photo.Thumbnail;
        var large = await picture;
        if (shown == _slide && LargeView.Visibility == Visibility.Visible && _slides.Count > shown && _slides[shown].Photo == photo)
            LargeImage.Source = large ?? photo.Thumbnail;
    }

    private static Task<BitmapImage?> LoadLargeAsync(string? path) => Task.Run(() =>
    {
        try { return path is null ? null : LoadPicture(path, 2560); }
        catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or UnauthorizedAccessException or System.IO.FileFormatException)
        {
            return null; // the thumbnail stays
        }
    });

    private void UpdateLargeCaption()
    {
        var (item, photo) = _slides[_slide];
        bool second = photo == item.KeptInstead;
        string state = Choosing ? (item.Included ? "MARKED TO KEEP" : "not marked")
            : second ? "the better one, stays"
            : item.HasKept || Tabs.SelectedItem == RepeatsTab ? (item.Included ? "to remove from VRCDN" : "stays on VRCDN")
            : item.Included ? "to upload" : "left out";
        LargeState.Text = $"{_slide + 1} of {_slides.Count}   {state}";
        LargeState.Foreground = item.Included && !second ? System.Windows.Media.Brushes.Gold : System.Windows.Media.Brushes.White;
        LargeCaption.Text = $"{photo.FileName}   {photo.WorldName}\n" + (Choosing
            ? "Left/Right or number: other shots    Space: mark or unmark    Enter: keep the marked ones and go on    N: keep none    Backspace: undo    Esc or click: close"
            : "Left/Right: other photos    Space: leave out or put back    Esc or click: close");
    }

    private async Task LargeViewKeyAsync(Key key)
    {
        int number = NumberOf(key);
        if (key is Key.Left or Key.Right)
        {
            _slide = Math.Clamp(_slide + (key == Key.Left ? -1 : 1), 0, _slides.Count - 1);
            ShowSlide();
        }
        else if (Choosing && number >= 0 && number < _slides.Count) { _slide = number; ShowSlide(); }
        else if (key == Key.Space)
        {
            if (Choosing) _slides[_slide].Item.Included = !_slides[_slide].Item.Included;
            else Toggle(_slides[_slide].Item);
            UpdateLargeCaption();
        }
        else if (key == Key.Escape) CloseLargeView();
        else if (Choosing && key is Key.Enter or Key.N or Key.Back)
        {
            // Stays large for the next moment; with nothing marked, Enter does nothing.
            int before = _index;
            var next = key == Key.Back ? BackAsync() : DecideAsync(none: key == Key.N);
            if (_index != before)
            {
                if (_choice.Count > 0) OpenLargeViewOfChoice();
                else CloseLargeView();
            }
            await next;
        }
    }

    private void LargeView_Click(object sender, MouseButtonEventArgs e) => CloseLargeView();

    private void CloseLargeView()
    {
        LargeView.Visibility = Visibility.Collapsed;
        LargeImage.Source = null;
        _largePictures.Clear();
    }

    private void UploadCount_Changed(object sender, TextChangedEventArgs e) { if (_state is not null) ShowUploads(); }

    /// <summary>Without those whose better photo isn't online yet: the moment would be gone from VRCDN in the meantime.</summary>
    private IEnumerable<PickItem> RepeatsToRemove => _repeats.Where(r => r.Included && (r.KeptInstead is null || r.KeptInstead.RemoteStatus == RemoteStatus.Uploaded));

    private void SelectUploads_Click(object sender, RoutedEventArgs e) => SelectAndClose(ShownUploads);
    private void SelectRepeats_Click(object sender, RoutedEventArgs e) => SelectAndClose(RepeatsToRemove);

    private void UploadNow_Click(object sender, RoutedEventArgs e)
    {
        SelectAndClose(ShownUploads);
        _vm.UploadSelectedCommand.Execute(null);
    }

    private void RemoveNow_Click(object sender, RoutedEventArgs e)
    {
        SelectAndClose(RepeatsToRemove);
        _vm.RemoveFromVrcdnCommand.Execute(null);
    }

    private void SelectAndClose(IEnumerable<PickItem> items)
    {
        _vm.SelectOnly([.. items.Select(i => i.Photo.Model.Id)]);
        Close();
    }

    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Choices change the other lists; working those out after every single one would be wasteful.
        if (e.OriginalSource == Tabs && _choicesChanged && Tabs.SelectedItem != ChooseTab) await RefreshAsync();
    }

    // ---- choosing ----

    private async Task ShowChoiceAsync()
    {
        int shown = _index;
        bool any = _index < _queue.Count;
        KeepButton.IsEnabled = LargeButton.IsEnabled = NoneButton.IsEnabled = SkipButton.IsEnabled = any;
        BackButton.IsEnabled = _index > 0;
        ChooseDoneText.Text = any ? "" : _queue.Count == 0 ? "Nothing to choose." : "All done, your choices are saved.\nNext: the Upload tab, then Repeats on VRCDN.";
        UpdateCounts();
        if (!any)
        {
            ChooseText.Text = "";
            ChoicePhotos.ItemsSource = _choice = [];
            return;
        }

        var moment = _queue[_index].Moment;
        var keep = moment.Keep.Select(k => k.Id).ToHashSet();
        var first = _photos.GetValueOrDefault(moment.Photos[0].Photo.Id);
        ChooseText.Text = $"{_index + 1} of {_queue.Count}: which of these should be kept? Click photos or press their number to mark them, more than one if you like. Right-click or L shows them large. " +
            $"The marked one is the automatic pick.\n{moment.Photos[0].Photo.Time:d MMMM yyyy, HH:mm}   {first?.WorldName}";
        _choice = [.. moment.Photos.Select(s => s.Photo).OrderBy(p => p.Time).ThenBy(p => p.Id).Where(p => _photos.ContainsKey(p.Id))
            .Select((p, i) => new PickItem(_photos[p.Id], keep.Contains(p.Id), $"{i + 1}{(p.Uploaded ? "   on VRCDN" : "")}"))];
        ChoicePhotos.ItemsSource = _choice;
        foreach (var item in _choice)
        {
            string? path = item.Photo.Model.LocalPath;
            try { item.Picture = path is null ? item.Photo.Thumbnail : await Task.Run(() => LoadPicture(path)); }
            catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or UnauthorizedAccessException or System.IO.FileFormatException)
            {
                item.Picture = item.Photo.Thumbnail;
            }
            if (shown != _index || _closing.IsCancellationRequested) return;
        }
    }

    private static BitmapImage LoadPicture(string path, int width = 1600)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.DecodePixelWidth = width;
        b.UriSource = new Uri(path);
        b.EndInit();
        b.Freeze();
        return b;
    }

    /// <summary>How long a new moment takes no answer: a second press of N or Enter would decide about photos not seen yet.</summary>
    private const int AnswerPauseMs = 700;
    private long _answerFrom;

    private async Task DecideAsync(bool none)
    {
        if (_index >= _queue.Count || _choice.Count == 0 || Environment.TickCount64 < _answerFrom) return;
        long[] kept = none ? [] : [.. _choice.Where(c => c.Included).Select(c => c.Photo.Model.Id)];
        // Marking nothing could be a slip; "none" has its own button.
        if (!none && kept.Length == 0) return;
        long[] ids = [.. _queue[_index].Moment.Photos.Select(s => s.Photo.Id)];
        _history.Push((ids, _vm.SaveMomentChoice(ids, kept)));
        _choicesChanged = true;
        _index++;
        _answerFrom = Environment.TickCount64 + AnswerPauseMs;
        await ShowChoiceAsync();
    }

    private async Task SkipAsync()
    {
        if (_index >= _queue.Count) return;
        _history.Push(([], null));
        _index++;
        _answerFrom = Environment.TickCount64 + AnswerPauseMs;
        await ShowChoiceAsync();
    }

    private async Task BackAsync()
    {
        if (_history.Count == 0) return;
        var (ids, earlier) = _history.Pop();
        if (earlier is not null) _vm.UndoMomentChoice(ids, earlier);
        _index--;
        await ShowChoiceAsync();
    }

    private void ChoicePhoto_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PickItem item) item.Included = !item.Included;
    }

    private async void Keep_Click(object sender, RoutedEventArgs e) => await DecideAsync(none: false);
    private async void None_Click(object sender, RoutedEventArgs e) => await DecideAsync(none: true);
    private async void Skip_Click(object sender, RoutedEventArgs e) => await SkipAsync();
    private async void Back_Click(object sender, RoutedEventArgs e) => await BackAsync();

    /// <summary>0 for the 1 key, and so on; -1 for any other key.</summary>
    private static int NumberOf(Key key) =>
        key is >= Key.D1 and <= Key.D9 ? key - Key.D1 : key is >= Key.NumPad1 and <= Key.NumPad9 ? key - Key.NumPad1 : -1;

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LargeView.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            if (!e.IsRepeat || e.Key is Key.Left or Key.Right) await LargeViewKeyAsync(e.Key);
            return;
        }
        if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
        if (Tabs.SelectedItem != ChooseTab) return;
        int number = NumberOf(e.Key);
        if (number < 0 && e.Key is not (Key.L or Key.Enter or Key.N or Key.Space or Key.Back)) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (number >= 0) { if (number < _choice.Count) _choice[number].Included = !_choice[number].Included; }
        else if (e.Key == Key.L) OpenLargeViewOfChoice();
        else if (e.Key == Key.Enter) await DecideAsync(none: false);
        else if (e.Key == Key.N) await DecideAsync(none: true);
        else if (e.Key == Key.Space) await SkipAsync();
        else await BackAsync();
    }
}
