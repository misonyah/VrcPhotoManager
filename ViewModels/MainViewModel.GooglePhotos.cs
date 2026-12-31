using System.IO;
using System.Net.Http;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;
using VrcPhotoManager.Services.Gallery.Dynamic;
using VrcPhotoManager.Services.GooglePhotos;

namespace VrcPhotoManager.ViewModels;

/// <summary>Photos from Google Photos: the user picks them on Google's page, and they land in a library folder of their own.</summary>
public partial class MainViewModel
{
    private const string GoogleLibraryName = "Google Photos";

    private static readonly HttpClient GoogleHttp = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly GoogleLogin _googleLogin = new(GoogleHttp, GoogleLogin.OpenBrowser);
    private CancellationTokenSource? _googleRun;

    public string GoogleStatus { get; private set; } = "";
    public bool GoogleBusy => _googleRun is not null;
    private GoogleAccount? Google => _credentials.LoadGoogleAccount();

    public bool CanChooseGoogleFile => !GoogleBusy;
    public string GoogleFileTooltip => GoogleBusy ? "Wait until this is done, or click Stop." : "The JSON file Google offers after you made the client. The app keeps a copy, encrypted for your Windows account, so you can delete the file.";
    public bool CanLogInToGoogle => !GoogleBusy && Google is not null;
    public string GoogleLoginButton => Google?.RefreshToken is null ? "2  Log in…" : "2  Log in again…";
    public string GoogleLoginTooltip => GoogleBusy ? "Wait until this is done, or click Stop." : Google is null ? "Choose the client file first." : "Opens Google in your browser. The app never sees your password.";
    public bool CanPickGooglePhotos => !GoogleBusy && Google?.RefreshToken is not null;
    public string GooglePickTooltip => GoogleBusy ? "Wait until this is done, or click Stop." : Google?.RefreshToken is null ? "Log in first." : "Opens Google Photos in your browser: search, select up to 2000 photos and click Done there. They are downloaded here.";
    public bool CanForgetGoogle => !GoogleBusy && Google is not null;
    public string GoogleForgetTooltip => GoogleBusy ? "Wait until this is done, or click Stop." : Google is null ? "Nothing is saved." : "Ends the login and removes the client file's data from the app. Downloaded photos stay.";
    public bool CanShowGooglePhotos => GoogleLibrary is { } l && _allPhotos.Any(p => p.Model.LibraryId == l.Id);

    public static string GoogleFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), GoogleLibraryName);
    private Library? GoogleLibrary => _libraries.GetAll().FirstOrDefault(l => l.Type == LibraryType.LocalFolder && string.Equals(l.LocalPath, GoogleFolder, StringComparison.OrdinalIgnoreCase));

    /// <summary>Private until the user decides otherwise: these photos start in no gallery, however they were noticed.</summary>
    private void KeepOutOfGalleries(PhotoViewModel photo)
    {
        if (photo.Model.LocalPath?.StartsWith(GoogleFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) != true || photo.Model.GalleryProfileMask is not null) return;
        SaveMasks([(photo, 0)]);
    }

    public void RefreshGoogle(string? status = null)
    {
        GoogleStatus = status ?? (Google is not { } account ? "To start, make your own Google app (free, once) and choose its client file."
            : account.RefreshToken is null ? "The client file is saved. Now log in." : $"Logged in. Picked photos go to {GoogleFolder}.");
        foreach (string name in (string[])[nameof(GoogleStatus), nameof(GoogleBusy), nameof(CanChooseGoogleFile), nameof(GoogleFileTooltip), nameof(CanLogInToGoogle), nameof(GoogleLoginButton),
            nameof(GoogleLoginTooltip), nameof(CanPickGooglePhotos), nameof(GooglePickTooltip), nameof(CanForgetGoogle), nameof(GoogleForgetTooltip), nameof(CanShowGooglePhotos)])
            OnPropertyChanged(name);
    }

    public void SaveGoogleClientFile(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 100_000) throw new InvalidDataException("This isn't a client file of Google: it is too large.");
            _credentials.SaveGoogleAccount(GoogleAccount.FromClientFile(File.ReadAllText(path)));
            RefreshGoogle();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RefreshGoogle(ex.Message); }
    }

    public Task LogInToGoogleAsync() => GoogleRunAsync("Waiting for your login in the browser…", async token =>
    {
        _credentials.SaveGoogleAccount(await _googleLogin.LogInAsync(Google!, token));
        return null;
    });

    public Task ForgetGoogleAsync() => GoogleRunAsync("Logging out…", async token =>
    {
        bool ended = await _googleLogin.LogOutAsync(Google!, token);
        _credentials.SaveGoogleAccount(null);
        return ended ? null : "Removed here. Google couldn't be reached, so also remove the app at myaccount.google.com/connections.";
    });

    public void StopGoogle() => _googleRun?.Cancel();

    public Task PickGooglePhotosAsync() => GoogleRunAsync("Opening Google Photos…", async token =>
    {
        var account = Google!;
        var picker = new GooglePhotosPicker(GoogleHttp, t => _googleLogin.AccessTokenAsync(account, t));
        var session = await picker.StartAsync(token);
        try
        {
            if (!Uri.TryCreate(session.Address, UriKind.Absolute, out var page) || page.Scheme != "https" || !page.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Google sent an address that isn't Google's.");
            GoogleLogin.OpenBrowser(session.Address.TrimEnd('/') + "/autoclose");
            RefreshGoogle("Pick photos in the browser and click Done there. The download starts by itself.");
            var until = DateTime.UtcNow + session.Timeout;
            while (!session.Done)
            {
                if (DateTime.UtcNow > until) return "Nothing was picked in time. Click Pick photos to try again.";
                await Task.Delay(session.Ask, token);
                session = await picker.LookAsync(session.Id, token);
            }

            RefreshGoogle("Reading what you picked…");
            var (photos, videos) = await picker.ListAsync(session.Id, token);
            // The folder is a library of its own, so the filter can show just these photos.
            Directory.CreateDirectory(GoogleFolder);
            var library = GoogleLibrary;
            if (library is null)
            {
                library = _libraries.AddLocalFolder(GoogleFolder, GoogleLibraryName);
                OnPropertyChanged(nameof(LibraryFilterOptions));
            }

            int done = 0, there = 0;
            var files = new List<(long, string)>();
            var failures = new List<string>();
            try
            {
                foreach (var photo in photos)
                {
                    RefreshGoogle($"Downloading {++done} of {photos.Count}…");
                    try
                    {
                        if (await picker.DownloadAsync(photo, GoogleFolder, token) is { } path) files.Add((library.Id, path));
                        else there++;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or NotSupportedException || (ex is TaskCanceledException && !token.IsCancellationRequested))
                    {
                        failures.Add($"{photo.FileName}: {ex.Message}");
                    }
                }
            }
            finally
            {
                if (files.Count > 0) await AddNewPhotosAsync(files); // also after Stop: what is here is here
                WatchLibraries();
            }
            return $"{Count(files.Count)} downloaded, in no gallery yet."
                + (there > 0 ? $" {there} you had already." : "") + (videos > 0 ? $" {videos} skipped: videos." : "")
                + (failures.Count > 0 ? $"\n{failures.Count} failed. Pick them again to retry.\n" + string.Join("\n", failures.Take(5)) + (failures.Count > 5 ? "\n…" : "") : "");
        }
        finally { await picker.EndAsync(session.Id); }
    });

    /// <summary>Returns what to say at the end; null for the usual state.</summary>
    private async Task GoogleRunAsync(string status, Func<CancellationToken, Task<string?>> work)
    {
        if (GoogleBusy) return;
        _googleRun = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        RefreshGoogle(status);
        string? result;
        try { result = await work(_googleRun.Token); }
        catch (OperationCanceledException) { result = _googleRun.IsCancellationRequested ? "Stopped." : "Google didn't answer in time. Try again."; }
        catch (Exception ex) { result = ex is GoogleLoginException or HttpRequestException or InvalidDataException or IOException ? ex.Message : $"It didn't work: {ex.Message}"; }
        _googleRun.Dispose();
        _googleRun = null;
        RefreshGoogle(result);
    }

    public void ShowGooglePhotos()
    {
        if (GoogleLibrary is not { } library) return;
        _applyingFilterState = true;
        try
        {
            ResetFiltersToDefaults();
            LibraryFilter = library.Id;
        }
        finally { _applyingFilterState = false; }
        OnUserFilterChanged();
    }
}
