using Velopack;

namespace VrcPhotoManager.Services;

/// <summary>The installed app's version (Velopack), or "dev" for a build run from source.
/// GenerateAssemblyInfo is off in this project, so the assembly version is not meaningful.</summary>
public static class AppVersion
{
    public static string Current
    {
        get
        {
            try
            {
                var mgr = new UpdateManager(new Velopack.Sources.GithubSource("https://github.com/misonyah/VrcPhotoManager", null, false));
                return mgr.IsInstalled && mgr.CurrentVersion is { } v ? v.ToString() : "dev";
            }
            catch (Exception)
            {
                return "dev";
            }
        }
    }
}
