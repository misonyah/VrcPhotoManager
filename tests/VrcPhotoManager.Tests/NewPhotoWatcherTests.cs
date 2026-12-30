using System.Collections.Concurrent;
using System.IO;
using VrcPhotoManager.Services;
using Xunit;

namespace VrcPhotoManager.Tests;

public sealed class NewPhotoWatcherTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("vpm-watch-").FullName;
    private readonly NewPhotoWatcher _watcher = new(p => p.EndsWith(".png", StringComparison.OrdinalIgnoreCase), TimeSpan.FromMilliseconds(40));
    private readonly BlockingCollection<(long Library, string Path)> _found = [];
    private readonly ManualResetEventSlim _missed = new();

    public NewPhotoWatcherTests()
    {
        _watcher.Found += (library, path) => _found.Add((library, path));
        _watcher.Missed += _missed.Set;
        Assert.True(_watcher.Watch(7, _folder));
    }

    public void Dispose()
    {
        _watcher.Dispose();
        Directory.Delete(_folder, true);
    }

    private string At(string name) => Path.Combine(_folder, name);
    private (long, string)? Next(int ms = 5000) => _found.TryTake(out var item, ms) ? item : null;

    [Fact]
    public void ReportsAPhotoInANewMonthFolder()
    {
        Directory.CreateDirectory(At("2027-01"));
        File.WriteAllText(At(@"2027-01\a.png"), "x");
        Assert.Equal((7, At(@"2027-01\a.png")), Next());
    }

    [Fact]
    public void WaitsUntilThePhotoIsWritten()
    {
        using (var file = new FileStream(At("a.png"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            file.WriteByte(1);
            file.Flush();
            Assert.Null(Next(400));
            file.WriteByte(2);
        }
        Assert.Equal((7, At("a.png")), Next());
    }

    [Fact]
    public void ReportsAFileThatGetsItsRealNameLater()
    {
        File.WriteAllText(At("a.tmp"), "x");
        File.Move(At("a.tmp"), At("a.png"));
        Assert.Equal((7, At("a.png")), Next());
    }

    [Fact]
    public void IgnoresOtherFilesAndTemporaryOnes()
    {
        File.WriteAllText(At("notes.txt"), "x");
        File.WriteAllText(At("gone.png"), "x");
        File.Delete(At("gone.png"));
        Assert.Null(Next(500));
    }

    [Fact]
    public void AFolderMovedInAsksForAFullLook()
    {
        string outside = Directory.CreateTempSubdirectory("vpm-outside-").FullName;
        File.WriteAllText(Path.Combine(outside, "a.png"), "x");
        Directory.Move(outside, At("moved"));
        Assert.True(_missed.Wait(5000));
    }

    [Fact]
    public void AMissingFolderIsNotAnError() => Assert.False(_watcher.Watch(8, At("not there")));
}
