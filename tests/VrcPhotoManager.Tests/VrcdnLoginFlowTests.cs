using System.IO;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public class VrcdnLoginFlowTests
{
    private const string SignIn = "https://id.vrcdn.live/Account/Login?ReturnUrl=x";

    [Theory]
    [InlineData("https://panel.vrcdn.live/obj-upload.php", "Files Logout", false, LoginStep.ReadCookie)]
    [InlineData("https://panel.vrcdn.live/login/return.php", "Error: Unable to determine state", false, LoginStep.RetryTarget)]
    [InlineData("https://panel.vrcdn.live/x", "loading", true, LoginStep.Wait)]
    [InlineData(SignIn, "Login", true, LoginStep.ClickPatreon)]
    [InlineData(SignIn, "Login", false, LoginStep.Wait)]
    [InlineData("https://www.patreon.com/oauth2/authorize", "Allow Logout", true, LoginStep.Wait)]
    [InlineData("https://panel.vrcdn.live.example.com/", "Logout", true, LoginStep.Wait)]
    [InlineData("https://id.vrcdn.live.example.com/Account/Login", "Login", true, LoginStep.Wait)]
    [InlineData("about:blank", "", true, LoginStep.Wait)]
    public void Decide(string url, string text, bool patreonSaved, LoginStep expected) =>
        Assert.Equal(expected, VrcdnLoginFlow.Decide(url, text, patreonSaved, alreadyClicked: false, alreadyRetried: false));

    [Fact]
    public void ClicksAndRetriesOnlyOnce()
    {
        Assert.Equal(LoginStep.Wait, VrcdnLoginFlow.Decide(SignIn, "", true, alreadyClicked: true, alreadyRetried: false));
        Assert.Equal(LoginStep.Wait, VrcdnLoginFlow.Decide("https://panel.vrcdn.live/", "Unable to determine state", true, false, alreadyRetried: true));
    }

    [Theory]
    [InlineData("https://www.patreon.com/login", true)]
    [InlineData(SignIn, true)]
    [InlineData("https://panel.vrcdn.live/", false)]
    [InlineData("about:blank", false)]
    [InlineData("https://notpatreon.com/", false)]
    public void NeedsUser_OnlyOnASignInPage(string url, bool expected) => Assert.Equal(expected, VrcdnLoginFlow.NeedsUser(url));

    [Fact]
    public void Profile_IsSeededOnceFromTheOldPerBuildFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vpm-profile-{Guid.NewGuid():N}");
        string old = Path.Combine(root, "app.exe.WebView2"), shared = Path.Combine(root, "data", "WebView2");
        try
        {
            Directory.CreateDirectory(Path.Combine(old, "EBWebView", "Default"));
            File.WriteAllText(Path.Combine(old, "EBWebView", "Default", "Cookies"), "first");
            VrcdnLoginFlow.SeedProfile(shared, old);
            string copied = Path.Combine(shared, "EBWebView", "Default", "Cookies");
            Assert.Equal("first", File.ReadAllText(copied));
            File.WriteAllText(Path.Combine(old, "EBWebView", "Default", "Cookies"), "second");
            VrcdnLoginFlow.SeedProfile(shared, old);
            Assert.Equal("first", File.ReadAllText(copied));
            VrcdnLoginFlow.SeedProfile(Path.Combine(root, "other"), Path.Combine(root, "missing"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
