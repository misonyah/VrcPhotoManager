using System.IO;
using System.Windows;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.ViewModels;

/// <summary>Photos that appear in the library folders are added by themselves.</summary>
public partial class MainViewModel
{
    /// <summary>One at a time: a scan, or adding new photos.</summary>
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private NewPhotoWatcher? _newPhotos;
    private bool _watchReady;
    private int _catchUpWaiting;

    /// <summary>True once new local photos are noticed without a scan, so there is nothing to remind the user of.</summary>
    private bool _noScanNeeded;

    private static bool IsPhotoFile(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private List<Library> LocalLibraries() =>
        _libraries.GetAll().Where(l => l is { Type: LibraryType.LocalFolder, Enabled: true, LocalPath: not null }).ToList();

    /// <summary>A folder full of photos that was never scanned waits for the user's own first scan; an empty one has nothing to wait for.</summary>
    private List<Library> WatchedLibraries()
    {
        var scanned = _allPhotos.Select(p => p.Model.LibraryId).ToHashSet();
        return LocalLibraries().Where(l => scanned.Contains(l.Id) || !HasPhotos(l.LocalPath!)).ToList();
    }

    /// <summary>Starts at the end of startup, and again whenever the libraries change.</summary>
    public void WatchLibraries()
    {
        if (!_watchReady || _shutdownCts.IsCancellationRequested) return;
        _newPhotos?.Dispose();
        var watcher = _newPhotos = new NewPhotoWatcher(IsPhotoFile);
        watcher.Found += (library, path) => Application.Current?.Dispatcher.InvokeAsync(() => AddNewPhotosAsync([(library, path)]));
        watcher.Missed += () => Application.Current?.Dispatcher.InvokeAsync(CatchUpAsync);

        int watched = 0;
        foreach (var library in WatchedLibraries())
            if (watcher.Watch(library.Id, library.LocalPath!)) watched++;
        _noScanNeeded = watched == LocalLibraries().Count && _repo.GetLastActionSuccess(RescanSuggestion.ScanActionKey) is not null
            && !_libraries.GetAll().Any(l => l is { Type: LibraryType.DiscordChannel, Enabled: true });
        RefreshRescanSuggestion();
        _ = CatchUpAsync();
    }

    /// <summary>Adds photos taken while the app was closed.</summary>
    private async Task CatchUpAsync()
    {
        if (Interlocked.Exchange(ref _catchUpWaiting, 1) == 1) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _shutdownCts.Token); // several events in a row need one look
        }
        catch (OperationCanceledException) { return; }
        finally { _catchUpWaiting = 0; }

        var libraries = WatchedLibraries();
        var known = KnownPaths();
        var missing = await Task.Run(() => libraries.SelectMany(l => FilesIn(l.LocalPath!).Where(f => !known.Contains(f)).Select(f => (l.Id, f))).ToList());
        if (missing.Count > 0) await AddNewPhotosAsync(missing);
    }

    private HashSet<string> KnownPaths() =>
        _allPhotos.Select(p => p.Model.LocalPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool HasPhotos(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(IsPhotoFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static List<string> FilesIn(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(IsPhotoFile).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private async Task AddNewPhotosAsync(IReadOnlyList<(long Library, string Path)> files)
    {
        var token = _shutdownCts.Token;
        var added = new List<PhotoViewModel>();
        try
        {
            await _scanGate.WaitAsync(token);
            try
            {
                var known = KnownPaths();
                foreach (var (library, path) in files)
                {
                    if (!known.Add(path)) continue;
                    if (!await ScanFileAsync(library, path, recheckAuthors: false, token)) return;
                    if (_allPhotos.LastOrDefault() is { } photo && photo.Model.LocalPath == path) added.Add(photo);
                    if (added.Count > 0 && added.Count % 25 == 0) RebuildRows();
                }
            }
            finally { _scanGate.Release(); }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't add new photos: {ex.Message}";
        }
        if (added.Count == 0) return;

        ApplyPlayerCounts();
        RebuildRows();
        NotifyPublishPanel();
        if (!_vrcdnBusy) StatusMessage = added.Count == 1 ? $"New photo added: {added[0].FileName}" : $"{added.Count} new photos added.";
        await CheckNewForQrCodesAsync(added);
    }
}
