using System.IO;
using VrcPhotoManager.Data;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.ViewModels;

/// <summary>One code in one photo, as listed in the QR Codes window.</summary>
public record QrCodeRow(PhotoViewModel Photo, string Code, DateTime? Taken)
{
    public Uri? Address { get; } = QrCodeReader.WebAddress(Code);
    public bool CanOpen => Address is not null;
    public string OpenTooltip => CanOpen ? $"Open {Address} in your browser." : "This code is not a web address. Copy it instead.";
    public string Details => string.Join(" · ", new[] { Photo.Model.WorldName, Taken?.ToString("d MMMM yyyy, HH:mm") }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>QR codes in photos: new photos are checked by themselves, older ones when the user asks. No photo is read twice.</summary>
public partial class MainViewModel
{
    private QrCodeRepository _qrCodes = null!;
    private Dictionary<long, PhotoQr> _qrByPhoto = [];
    private readonly SemaphoreSlim _qrGate = new(1, 1);
    private CancellationTokenSource? _qrOlderCts;
    private int _qrDone, _qrTotal;

    /// <summary>Photos whose file is gone or can't be opened: left out until the next start, so the window doesn't offer them again.</summary>
    private HashSet<long> _qrUnreadable = [];

    public RelayCommand CheckOlderForQrCommand { get; private set; } = null!;
    public RelayCommand StopQrCheckCommand { get; private set; } = null!;

    public IReadOnlyList<QrCodeRow> QrCodeRows { get; private set; } = [];
    public bool QrChecking => _qrOlderCts is not null;
    public string QrSummary { get; private set; } = "";
    public string QrCheckButton { get; private set; } = "";
    public string QrCheckTooltip { get; private set; } = "";
    public string? QrEmptyText { get; private set; }

    private void SetUpQrCodes(string dbPath)
    {
        _qrCodes = new QrCodeRepository(dbPath);
        CheckOlderForQrCommand = new RelayCommand(CheckOlderForQrCodesAsync, () => !QrChecking && UncheckedForQr().Count > 0);
        StopQrCheckCommand = new RelayCommand(() => { _qrOlderCts?.Cancel(); return Task.CompletedTask; }, () => QrChecking);
    }

    private async Task LoadQrCodesAsync()
    {
        _qrByPhoto = await Task.Run(() => _qrCodes.GetAll().ToDictionary(q => q.PhotoId));
        var waiting = UncheckedForQr().Select(p => (p.Model.Id, Path: p.Model.LocalPath!)).ToList();
        _qrUnreadable = await Task.Run(() => waiting.Where(p => !File.Exists(p.Path)).Select(p => p.Id).ToHashSet());
        RefreshQrCodes();
    }

    /// <summary>Newest first, so a stopped check has done the likeliest ones.</summary>
    private List<PhotoViewModel> UncheckedForQr()
    {
        var enabled = _libraries.GetAll().Where(l => l.Enabled).Select(l => l.Id).ToHashSet();
        return _allPhotos.Where(p => p.Model.LocalPath is not null && enabled.Contains(p.Model.LibraryId) 
                && !_qrByPhoto.ContainsKey(p.Model.Id) && !_qrUnreadable.Contains(p.Model.Id))
            .OrderByDescending(TakenAt).ToList();
    }

    private static DateTime? TakenAt(PhotoViewModel photo) =>
        photo.Model.LocalPath is { } path && GamelogCorrelationService.TryParseCaptureTime(path) is { } taken ? taken
        : photo.Model.Mtime is double written ? DateTime.FromOADate(written).ToLocalTime() : null;

    /// <summary>Called when a code was found, when the window opens, and when a check starts or ends.</summary>
    public void RefreshQrCodes()
    {
        var enabled = _libraries.GetAll().Where(l => l.Enabled).Select(l => l.Id).ToHashSet();
        QrCodeRows = _allPhotos.Where(p => enabled.Contains(p.Model.LibraryId) && _qrByPhoto.TryGetValue(p.Model.Id, out var qr) && qr.Codes.Count > 0)
            .SelectMany(p => _qrByPhoto[p.Model.Id].Codes.Select(code => new QrCodeRow(p, code, TakenAt(p))))
            .OrderByDescending(r => r.Taken).ToList();
        OnPropertyChanged(nameof(QrCodeRows));
        RefreshQrText();
    }

    private void RefreshQrText()
    {
        int left = UncheckedForQr().Count, photos = QrCodeRows.Select(r => r.Photo).Distinct().Count();
        string found = QrCodeRows.Count == 0 ? "No QR codes found yet." : $"{Count(QrCodeRows.Count, "QR code")} in {Count(photos, "photo")}.";
        QrSummary = QrChecking ? $"{found} Checking older photos: {_qrDone} of {_qrTotal}."
            : left > 0 ? $"{found} {Count(left, "photo")} not checked yet." : $"{found} Every photo is checked.";
        if (!QrChecking && _qrUnreadable.Count > 0) QrSummary += $" {Count(_qrUnreadable.Count, "photo")} can't be opened, probably because the file is gone.";
        QrCheckButton = left > 0 ? $"Check {Count(left, "older photo")}" : "Check older photos";
        QrCheckTooltip = QrChecking ? "Already checking." : left > 0
            ? "Looks for QR codes in photos that were never checked, newest first. You can stop and go on later."
            : "Every photo is checked. New photos are checked by themselves.";
        QrEmptyText = QrCodeRows.Count > 0 ? null
            : QrChecking ? "Codes appear here as soon as they are found."
            : left > 0 ? "Photos you take from now on are checked by themselves. Check your older photos with the button below."
            : "None of your photos has a QR code that can be read.";
        foreach (string name in (string[])[nameof(QrSummary), nameof(QrCheckButton), nameof(QrCheckTooltip), nameof(QrEmptyText), nameof(QrChecking)])
            OnPropertyChanged(name);
        CheckOlderForQrCommand.RaiseCanExecuteChanged();
        StopQrCheckCommand.RaiseCanExecuteChanged();

        static string Count(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
    }

    private async Task CheckNewForQrCodesAsync(IReadOnlyList<PhotoViewModel> photos)
    {
        try
        {
            await _qrGate.WaitAsync(_shutdownCts.Token);
            try
            {
                foreach (var photo in photos)
                {
                    if (_shutdownCts.IsCancellationRequested) return;
                    if (_qrByPhoto.ContainsKey(photo.Model.Id)) continue;
                    var codes = await CheckForQrCodesAsync(photo);
                    if (codes is not { Count: > 0 }) continue;
                    if (!_vrcdnBusy) StatusMessage = $"QR code in {photo.FileName}: {codes[0]}";
                    ShowToast($"QR code found: {codes[0]}");
                }
            }
            finally { _qrGate.Release(); }
        }
        catch (OperationCanceledException) { return; }
        RefreshQrCodes();
    }

    private async Task CheckOlderForQrCodesAsync()
    {
        using var stop = _qrOlderCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        var photos = UncheckedForQr();
        (_qrDone, _qrTotal) = (0, photos.Count);
        RefreshQrText();
        try
        {
            // A few at a time: each 8K photo takes a third of a second and 30 MB, and the user may be in VR.
            foreach (var chunk in photos.Chunk(3))
            {
                if (stop.IsCancellationRequested) break;
                var results = await Task.WhenAll(chunk.Where(p => !_qrByPhoto.ContainsKey(p.Model.Id)).Select(CheckForQrCodesAsync));
                _qrDone += chunk.Length;
                if (results.Any(r => r is { Count: > 0 })) RefreshQrCodes();
                else if (_qrDone % 30 == 0) RefreshQrText();
            }
        }
        finally { _qrOlderCts = null; }
        RefreshQrCodes();
    }

    /// <summary>Null when the file could not be read; it is then tried again after the next start.</summary>
    private async Task<IReadOnlyList<string>?> CheckForQrCodesAsync(PhotoViewModel photo)
    {
        if (photo.Model.LocalPath is not { } path) return null;
        long id = photo.Model.Id;
        var codes = await Task.Run(() =>
        {
            var found = QrCodeReader.Read(path);
            if (found is not null) _qrCodes.Save(id, found);
            return found;
        });
        if (codes is null) _qrUnreadable.Add(id);
        else _qrByPhoto[id] = new PhotoQr { PhotoId = id, Codes = [.. codes], CheckedAt = DateTime.UtcNow };
        return codes;
    }
}
