using System.Windows;
using System.Windows.Controls;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.Views;

/// <summary>Corrects what the gallery says about one or more photos. An empty field means "as detected";
/// a field whose photos differ stays as it is unless something is entered or it is reset.</summary>
public partial class EditInfoWindow : Window
{
    private readonly PhotoInfoField _photographer, _world, _caption, _date;

    /// <summary>What to save, after the dialog returned true.</summary>
    public PhotoInfoChange Result { get; private set; } = new();

    public EditInfoWindow(IReadOnlyList<Photo> photos, PhotoInfo info)
    {
        InitializeComponent();
        DialogWindowBehavior.HideMinimizeAndMaximizeButtons(this);
        DialogWindowBehavior.OpenNearCursor(this);
        IntroText.Text = (photos.Count == 1 ? photos[0].FileName ?? "1 photo" : $"{photos.Count} selected photos")
            + "\nWhat the gallery shows. Your photo files don't change.";

        _photographer = new(photos.Select(p => p.PhotographerOverride));
        _world = new(photos.Select(p => p.WorldOverride));
        _caption = new(photos.Select(p => p.Caption));
        _date = new(photos.Select(p => PhotoDate.TryParse(p.CapturedOverride, out var d) ? PhotoDate.Display(d) : null));

        // Read up front: photos that differ in what was detected say so instead of naming one of them.
        string Detected(Func<Photo, string> get) => photos.Select(get).Distinct().Take(2).ToList() is [var only] ? only : "(as detected, differs per photo)";
        Bind(_photographer, PhotographerBox, PhotographerHint, PhotographerReset, Detected(p => info.DefaultPhotographer(p) ?? "(no credit)"), NoCreditCheck);
        Bind(_world, WorldBox, WorldHint, WorldReset, Detected(p => p.WorldName ?? "(unknown)"));
        Bind(_caption, CaptionBox, CaptionHint, CaptionReset, "(none)");
        Bind(_date, DateBox, DateHint, DateReset, Detected(p => PhotoDate.Display(CaptureTime.Resolve(p.LocalPath, p.Mtime))));
        Loaded += (_, _) => PhotographerBox.Focus();
    }

    private void Bind(PhotoInfoField field, TextBox box, TextBlock hint, Button reset, string detected, CheckBox? noCredit = null)
    {
        void Refresh()
        {
            hint.Text = field.KeepsMixed ? "(mixed: stays as it is)" : detected;
            hint.Visibility = box.Text.Length == 0 && !field.NoCredit ? Visibility.Visible : Visibility.Collapsed;
            box.IsEnabled = !field.NoCredit;
            ErrorText.Text = "";
        }
        box.Text = field.Text;
        box.TextChanged += (_, _) => { field.Text = box.Text; Refresh(); };
        if (noCredit is not null)
        {
            noCredit.IsChecked = field.NoCredit;
            noCredit.Click += (_, _) => { field.NoCredit = noCredit.IsChecked == true; Refresh(); };
        }
        reset.Click += (_, _) =>
        {
            field.Reset();
            box.Text = "";
            if (noCredit is not null) noCredit.IsChecked = false;
            Refresh();
        };
        Refresh();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var date = _date.Change;
        if (date?.Value is { } typed)
        {
            if (!PhotoDate.TryParse(typed, out var local))
            {
                ErrorText.Text = "Enter the date as 2024-03-01 or 2024-03-01 21:15.";
                DateBox.Focus();
                return;
            }
            date = new InfoValue(PhotoDate.Store(local));
        }
        Result = new PhotoInfoChange(_photographer.Change, _world.Change, _caption.Change, date);
        DialogResult = true;
    }
}
