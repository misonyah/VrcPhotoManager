using Xunit;

namespace VrcPhotoManager.Tests;

/// <summary>Tests that render with WPF (DrawingVisual/RenderTargetBitmap on STA threads) run one
/// at a time: run in parallel with each other the suite intermittently hung.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfCollection
{
    public const string Name = "WPF rendering";
}
