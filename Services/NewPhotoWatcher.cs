using System.IO;

namespace VrcPhotoManager.Services;

/// <summary>Watches library folders and reports each new picture once it is completely written. Events come from background threads.</summary>
public sealed class NewPhotoWatcher : IDisposable
{
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(1);

    private readonly Func<string, bool> _isPhoto;
    private readonly TimeSpan _poll;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly CancellationTokenSource _stop = new();

    /// <summary>A new picture: its library and path. May report a file the app already knows.</summary>
    public event Action<long, string>? Found;

    /// <summary>Windows dropped events (too many at once, or a drive went away), so files may have been missed.</summary>
    public event Action? Missed;

    public NewPhotoWatcher(Func<string, bool> isPhoto, TimeSpan? poll = null) =>
        (_isPhoto, _poll) = (isPhoto, poll ?? TimeSpan.FromMilliseconds(500));

    /// <summary>False when the folder can't be watched, for example because its drive is not there.</summary>
    public bool Watch(long libraryId, string folder)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true, // VRChat makes a new folder every month
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Look(libraryId, e.FullPath);
            watcher.Renamed += (_, e) => Look(libraryId, e.FullPath);
            watcher.Error += (_, _) => Missed?.Invoke();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            watcher?.Dispose();
            return false;
        }
    }

    private void Look(long libraryId, string path)
    {
        // A folder moved in brings files that raise no event of their own.
        if (Directory.Exists(path)) Missed?.Invoke();
        else if (_isPhoto(path)) _ = ReportWhenWrittenAsync(libraryId, path);
    }

    private async Task ReportWhenWrittenAsync(long libraryId, string path)
    {
        try
        {
            long before = -1;
            for (var until = DateTime.UtcNow + GiveUpAfter; DateTime.UtcNow < until;)
            {
                await Task.Delay(_poll, _stop.Token);
                if (!File.Exists(path)) return; // a temporary file
                long now = SizeWhenFree(path);
                if (now > 0 && now == before)
                {
                    Found?.Invoke(libraryId, path);
                    return;
                }
                before = now;
            }
            Missed?.Invoke();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>-1 while another program is still writing the file.</summary>
    private static long SizeWhenFree(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
