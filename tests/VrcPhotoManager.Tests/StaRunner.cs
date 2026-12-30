using VrcPhotoManager.Services.Gallery;

namespace VrcPhotoManager.Tests;

/// <summary>Runs a function where WPF can draw: DrawingVisual and RenderTargetBitmap refuse to work on xUnit's MTA pool
/// threads.</summary>
public static class StaRunner
{
    public static T Run<T>(Func<T> f)
    {
        try { return WpfThread.Run(f); }
        catch (Exception ex) { throw new AggregateException(ex); }
    }
}
