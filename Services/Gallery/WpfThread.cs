using System.Runtime.ExceptionServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>One thread for all the pictures the gallery draws. WPF registers window classes for every thread that touches a
/// picture. A thread per photo used up the 16,384 names all programs of a Windows session share, and on a full desktop Windows
/// refuses some registrations ("Not enough memory resources"), so with a thread per photo one of hundreds always failed.
/// This one asks once, and again until it gets them.</summary>
public static class WpfThread
{
    private const int Attempts = 100;
    private static readonly object Gate = new();
    private static Dispatcher? _dispatcher;

    /// <summary>Runs f on the drawing thread and returns its result, or throws what it threw. An STA caller (the window's own
    /// thread, or f itself) runs it in place. Bitmaps in the result must be frozen.</summary>
    public static T Run<T>(Func<T> f) =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? f() : Ready().Invoke(f);

    private static Dispatcher Ready()
    {
        lock (Gate)
        {
            Exception? refused = null;
            for (int i = 0; _dispatcher is null && i < Attempts; i++)
            {
                if (i > 0) Thread.Sleep(20);
                _dispatcher = Start(out refused);
            }
            if (_dispatcher is null) ExceptionDispatchInfo.Throw(refused!);
            return _dispatcher;
        }
    }

    private static Dispatcher? Start(out Exception? refused)
    {
        Dispatcher? made = null;
        Exception? error = null;
        using var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            Dispatcher? mine = null;
            try
            {
                mine = Dispatcher.CurrentDispatcher;
                // the first drawing makes the rest of what WPF needs, so a refusal shows here and not at a photo
                new RenderTargetBitmap(1, 1, 96, 96, PixelFormats.Pbgra32).Render(new DrawingVisual());
                made = mine;
            }
            catch (Exception ex) { error = ex; }
            if (made is null) mine?.InvokeShutdown();
            done.Set();
            if (made is not null) Dispatcher.Run();
        }) { IsBackground = true, Name = "Gallery pictures" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        done.Wait();
        refused = error;
        return made;
    }
}
