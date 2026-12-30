using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services;

/// <summary>Decides whether MainWindow's "time to rescan" bar should show, from the last
/// successful Scan Libraries run that PhotoRepository already records for that button's tooltip.
/// Only ever suggests - starting the scan is always the user's click.</summary>
public class RescanSuggestion(PhotoRepository repo)
{
    public const string ScanActionKey = "ScanLibrary";
    public static readonly TimeSpan Threshold = TimeSpan.FromDays(7);

    private bool _dismissed;
    private DateTime? _dismissedLastScan;

    /// <summary>The text to show, or null when no suggestion is due.</summary>
    public string? GetMessage(DateTime utcNow)
    {
        DateTime? lastScan = repo.GetLastActionSuccess(ScanActionKey);
        if (_dismissed && _dismissedLastScan == lastScan) return null;
        if (lastScan is not DateTime last) return "No library scan recorded yet. Scan now to pick up your photos?";

        TimeSpan age = utcNow - last;
        return age >= Threshold
            ? $"Last library scan was {(int)age.TotalDays} days ago. Rescan to pick up new photos?"
            : null;
    }

    /// <summary>Hides the suggestion for the rest of this session. Tied to the scan it was about,
    /// so in a session left open it can return once the next scan is itself a week old.</summary>
    public void Dismiss()
    {
        _dismissed = true;
        _dismissedLastScan = repo.GetLastActionSuccess(ScanActionKey);
    }
}
