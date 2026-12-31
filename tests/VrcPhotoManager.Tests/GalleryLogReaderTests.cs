using System.IO;
using VrcPhotoManager.Services.Gallery;
using VrcPhotoManager.Services.Gallery.Dynamic;
using Xunit;

namespace VrcPhotoManager.Tests;

public sealed class GalleryLogReaderTests : IDisposable
{
    private const string Gallery = "wrld_00000000-0000-0000-0000-000000000001", Other = "wrld_00000000-0000-0000-0000-000000000002";
    private const string Building = "0123456789abcdef0123456789abcdef", Id = "0123456789ab", Id2 = "ba9876543210";
    private readonly string _folder = Directory.CreateTempSubdirectory("vpm-log-").FullName;
    private readonly Dictionary<string, LogPosition> _at = [];

    public void Dispose() => Directory.Delete(_folder, true);

    private static string L(string text) => $"2026.12.28 21:04:05 Debug      -  {text}\r\n";
    private static string Enter(string world) => L($"[Behaviour] Destination set: {world}:123~private(usr_x)") + L("[Behaviour] OnLeftRoom") + L($"[Behaviour] Joining {world}:123") + L("[Behaviour] Entering Room: Name");
    private static string Click(string what, string id = Id, string building = Building) => L($"[PhotoGallery] {what} {building} {id}");
    private void Write(string text, string file = "output_log_a.txt") => File.AppendAllText(Path.Combine(_folder, file), text);
    private IReadOnlyList<WorldDecision> Read() => new GalleryLogReader(_folder, Building, Gallery).Read(_at);

    [Fact]
    public void Decisions_AreReadOnce_AlsoAfterRestart()
    {
        Write(Enter(Gallery) + Click("remove") + "junk without a time\r\n" + Click("approve", Id2));
        Assert.Equal([(GalleryDecision.Remove, Id), (GalleryDecision.Approve, Id2)], Read().Select(d => (d.Decision, d.Id)));
        Assert.Empty(Read());
        var saved = GalleryLogReader.LoadPositions(System.Text.Json.JsonSerializer.Serialize(_at));
        Write(Click("reject"));
        var next = Assert.Single(new GalleryLogReader(_folder, Building, Gallery).Read(saved));
        Assert.Equal((GalleryDecision.Reject, new DateTime(2026, 12, 28, 21, 4, 5, DateTimeKind.Local).ToUniversalTime()), (next.Decision, next.Utc));
    }

    [Fact]
    public void TheGalleryToStartWith_ComesAsItsSlot()
    {
        Write(Enter(Gallery) + Click("default", "000000000003"));
        var d = Assert.Single(Read());
        Assert.Equal((GalleryDecision.Default, 3L), (d.Decision, Convert.ToInt64(d.Id, 16)));
    }

    [Fact]
    public void OtherWorlds_AndOtherBuildings_DontCount()
    {
        Write(Click("remove") + Enter(Other) + Click("remove") + Enter(Gallery) + Click("remove", building: new string('f', 32))
            + L($"[Behaviour] Destination set: {Other}:1") + L("[Behaviour] OnLeftRoom") + Click("remove"));
        Assert.Empty(Read());
    }

    [Fact]
    public void ALineStillBeingWritten_WaitsForItsEnd()
    {
        string click = Click("remove");
        Write(Enter(Gallery) + click[..50]);
        Assert.Empty(Read());
        Write(click[50..]);
        Assert.Single(Read());
    }

    [Fact]
    public void TwoClients_AreKeptApart()
    {
        Write(Enter(Gallery));
        Write(Enter(Other) + Click("remove"), "output_log_b.txt");
        Assert.Empty(Read());
        Write(Click("remove"));
        Assert.Single(Read());
    }
}
