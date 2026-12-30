using System.IO;

namespace VrcPhotoManager.Services;

public enum LoginStep { Wait, ClickPatreon, RetryTarget, ReadCookie }

/// <summary>The decisions of the VRCDN sign-in, apart from the browser control so they can be tested.
/// See Views/LoginWindow for the flow itself.</summary>
public static class VrcdnLoginFlow
{
    private const string PanelHost = "panel.vrcdn.live", IdHost = "id.vrcdn.live";

    /// <summary>What to do once a page has loaded. Patreon's own pages are never acted on: signing in
    /// and approving access there is the user's to do.</summary>
    public static LoginStep Decide(string url, string pageText, bool patreonSessionSaved, bool alreadyClicked, bool alreadyRetried)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return LoginStep.Wait;
        if (uri.Host == IdHost)
            return patreonSessionSaved && !alreadyClicked && uri.AbsolutePath.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase)
                ? LoginStep.ClickPatreon : LoginStep.Wait;
        if (uri.Host != PanelHost) return LoginStep.Wait;
        if (pageText.Contains("Unable to determine state", StringComparison.OrdinalIgnoreCase))
            return alreadyRetried ? LoginStep.Wait : LoginStep.RetryTarget;
        return pageText.Contains("Logout", StringComparison.OrdinalIgnoreCase) ? LoginStep.ReadCookie : LoginStep.Wait;
    }

    public static bool IsVrcdn(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Host == PanelHost || uri.Host == IdHost);

    /// <summary>True when the flow is sitting on a page only the user can get past.</summary>
    public static bool NeedsUser(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host == IdHost || uri.Host == "patreon.com" || uri.Host.EndsWith(".patreon.com", StringComparison.Ordinal));

    /// <summary>Older versions kept the browser profile next to the exe, so each build or update started
    /// signed out. Copies that login into the shared profile the first time; best effort.</summary>
    public static void SeedProfile(string sharedDir, string oldDir)
    {
        if (Directory.Exists(sharedDir) || !Directory.Exists(oldDir)) return;
        string temp = sharedDir + ".new";
        try
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            foreach (string file in Directory.EnumerateFiles(oldDir, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(temp, Path.GetRelativePath(oldDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            if (Directory.Exists(temp)) Directory.Move(temp, sharedDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The user just signs in once more.
        }
    }
}
