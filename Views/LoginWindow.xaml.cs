using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.Views;

/// <summary>
/// Embeds the Patreon-gated panel.vrcdn.live login inside the app. Once the user
/// finishes logging in, the PHPSESSID cookie is read directly from WebView2's
/// CookieManager - no external browser/DevTools dependency.
///
/// Bug history (2026-07-27):
/// 1. Originally guessed "logged in" from the page URL not containing "/login/". That
///    never matched the real redirect path (id.vrcdn.live/Account/Login?ReturnUrl=...),
///    so the dialog closed almost instantly with a bogus, unauthenticated cookie.
/// 2. Fixed by probing the real API (getQuota) on every SourceChanged - but this made an
///    out-of-band HTTP request to panel.vrcdn.live WHILE its own OAuth callback
///    (login/return.php) was mid-flight, validating its `state` against a PHP session.
///    Confirmed via live WebView2 remote-debugging (chrome-devtools MCP attached to
///    --remote-debugging-port) that this raced panel.vrcdn.live's own session handling:
///    the OIDC handshake with id.vrcdn.live/Patreon completed successfully every time
///    (valid code+state came back), but panel's own return.php intermittently rendered
///    "Error: Unable to determine state" anyway - and manually re-navigating to the
///    target page immediately afterward showed the session was ALREADY valid regardless
///    of that error page. So: stop making any extra request mid-flow, and treat the
///    error page as a transient hiccup worth one silent retry rather than a real failure.
/// 3. SourceChanged fires on URL change, before the new page finishes loading - checking
///    document.body.innerText right away can read an empty/partial DOM and miss the
///    "Logout" marker entirely, with no second chance since the URL won't change again.
///    Fixed by using NavigationCompleted instead, which fires once the page has actually
///    finished loading.
///
/// Silent mode (2026-08-12): WebView2 keeps its own persistent browser profile (cookies,
/// including the Patreon OAuth session, survive across app restarts) separately from the
/// PHPSESSID this class extracts - so a PHPSESSID that's expired doesn't mean the
/// underlying Patreon login has expired too, usually a much longer-lived session. Re-running
/// the exact same navigation in an off-screen window lets that stale Patreon session silently
/// complete the OAuth redirect chain and mint a fresh PHPSESSID with no user interaction at
/// all - see TrySilentLoginAsync. Only falls back to an actual visible login when the Patreon
/// session itself is also gone (the flow lands on a real login form and just sits there,
/// caught by the timeout in TrySilentLoginAsync).
///
/// 2026-12-24: silent mode never got past id.vrcdn.live's own sign-in page, because that page's
/// session ends with the browser and it waits for a click on "Sign-in with Patreon". The flow now
/// follows that link once when a Patreon session is saved. It never acts on Patreon's own pages.
/// The browser profile also moved from beside the exe (one per build) to the app's data folder.
/// </summary>
public partial class LoginWindow : Window
{
    private const string TargetUrl = "https://panel.vrcdn.live/obj-upload.php";

    public string? SessionCookie { get; private set; }

    private bool _checking;
    private bool _retried;
    private bool _patreonClicked;
    private bool _lastPageLoaded;
    private readonly bool _silent;
    private readonly TaskCompletionSource<string?>? _silentCompletion;

    public LoginWindow() : this(silent: false)
    {
    }

    private LoginWindow(bool silent)
    {
        InitializeComponent();
        _silent = silent;
        if (silent)
        {
            _silentCompletion = new TaskCompletionSource<string?>();
            // Off-screen rather than Visibility=Hidden - WebView2 needs a real, laid-out HWND
            // to initialize and navigate correctly, which a Hidden window doesn't reliably give
            // it. Placed far off any real desktop instead of relying on WindowStyle=None +
            // ShowInTaskbar=false alone to keep it from ever flashing on screen.
            WindowStyle = WindowStyle.None;
            ShowInTaskbar = false;
            ShowActivated = false;
            Width = 50;
            Height = 50;
            Left = -32000;
            Top = -32000;
        }
        Loaded += async (_, _) => await InitializeAsync();
    }

    /// <summary>Attempts to refresh the VRCDN session with no visible UI - see the class doc
    /// comment's "Silent mode" section. Never throws. The cookie is null on any failure; NeedsUser
    /// is then true when the flow stopped on a sign-in or approval page, so an interactive
    /// LoginWindow would help (unlike, say, being offline).</summary>
    public static async Task<(string? Cookie, bool NeedsUser)> TrySilentLoginAsync(TimeSpan? timeout = null)
    {
        var window = new LoginWindow(silent: true);
        window.Show();
        try
        {
            var completed = window._silentCompletion!.Task;
            var winner = await Task.WhenAny(completed, Task.Delay(timeout ?? TimeSpan.FromSeconds(30)));
            if (winner == completed) return (await completed, false);
            return (null, window._lastPageLoaded && VrcdnLoginFlow.NeedsUser(window.Browser.CoreWebView2?.Source ?? ""));
        }
        catch
        {
            return (null, false);
        }
        finally
        {
            window.Close();
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            string shared = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VrcdnManager", "WebView2");
            string beside = Environment.ProcessPath + ".WebView2";
            await Task.Run(() => VrcdnLoginFlow.SeedProfile(shared, beside));
            await Browser.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: shared));
        }
        catch (Exception ex)
        {
            if (!_silent)
            {
                MessageBox.Show(this,
                    $"Couldn't start the embedded browser (WebView2 Runtime may be missing):\n{ex.Message}",
                    "Login failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Complete(success: false);
            return;
        }

        Browser.CoreWebView2.NavigationCompleted += async (_, e) =>
        {
            _lastPageLoaded = e.IsSuccess;
            if (VrcdnLoginFlow.NeedsUser(Browser.CoreWebView2.Source)) Title = "Log in to VRCDN — sign in or allow access to continue";
            await OnNavigationCompletedAsync();
        };
        // The redirects back from Patreon can take a while with nothing on screen changing, so say
        // that it is working from the moment a page is left until one that needs the user loads.
        Browser.CoreWebView2.NavigationStarting += (_, _) => Title = "Log in to VRCDN — please wait...";
        Browser.CoreWebView2.Navigate(TargetUrl);
    }

    private async Task OnNavigationCompletedAsync()
    {
        if (_checking) return; // fires repeatedly during the OAuth redirect chain
        _checking = true;
        try
        {
            // Leave Patreon's pages at once: the next page's event is dropped while _checking is set.
            string currentUrl = Browser.CoreWebView2.Source;
            if (!VrcdnLoginFlow.IsVrcdn(currentUrl)) return;
            string pageText = await Browser.CoreWebView2.ExecuteScriptAsync("document.body.innerText");
            bool patreonSaved = (await Browser.CoreWebView2.CookieManager.GetCookiesAsync("https://www.patreon.com"))
                .Any(c => c.Name == "session_id");

            switch (VrcdnLoginFlow.Decide(currentUrl, pageText, patreonSaved, _patreonClicked, _retried))
            {
                case LoginStep.ClickPatreon:
                    _patreonClicked = true;
                    await Browser.CoreWebView2.ExecuteScriptAsync(
                        """document.querySelector('a[href*="/Account/ExternalLogin?provider=Patreon"]')?.click()""");
                    break;
                case LoginStep.RetryTarget:
                    // Confirmed (via live devtools) this is a transient hiccup in panel's own
                    // callback handler, not an actual failed login - the underlying session is
                    // already valid by this point. One silent retry resolves it.
                    _retried = true;
                    Browser.CoreWebView2.Navigate(TargetUrl);
                    break;
                case LoginStep.ReadCookie:
                    var cookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync("https://panel.vrcdn.live");
                    if (cookies.FirstOrDefault(c => c.Name == "PHPSESSID") is not { } sessionCookie) return;
                    await KeepVrcdnSignInAsync();
                    SessionCookie = sessionCookie.Value;
                    Complete(success: true);
                    break;
            }
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>id.vrcdn.live's own sign-in lives in session cookies, which the browser drops when this
    /// window closes - and without them Patreon asks the user to press Allow again. Giving them an
    /// expiry date keeps them in the profile (encrypted by the browser) for the next silent login;
    /// how long they stay valid is still up to VRCDN.</summary>
    private async Task KeepVrcdnSignInAsync()
    {
        var manager = Browser.CoreWebView2.CookieManager;
        foreach (var cookie in await manager.GetCookiesAsync("https://id.vrcdn.live"))
        {
            if (!cookie.IsSession) continue;
            cookie.Expires = DateTime.UtcNow.AddYears(1);
            manager.AddOrUpdateCookie(cookie);
        }
    }

    /// <summary>Routes "the login flow finished" (success or failure) through DialogResult/Close
    /// for the interactive case (LoginAsync's caller awaits ShowDialog()) or the completion
    /// source for the silent case (TrySilentLoginAsync's caller awaits that directly) - setting
    /// DialogResult on a window that was never shown via ShowDialog throws, so the two paths
    /// can't share the same call.</summary>
    private void Complete(bool success)
    {
        if (_silent)
        {
            _silentCompletion!.TrySetResult(success ? SessionCookie : null);
        }
        else
        {
            DialogResult = success;
            Close();
        }
    }
}
