using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcPhotoManager.Services.Gallery;
using Xunit;

namespace VrcPhotoManager.Tests;

[Collection(WpfCollection.Name)]
public class SheetTests
{
    private static LayoutPhoto P(string id) => new(0, id, new DateTime(2024, 1, 1), "Example World", null, "general");

    private static LayoutRoom Room(int index, int count) =>
        new(index, 2024, "t", ["Example World"], Enumerable.Range(0, count).Select(i => P($"r{index}-{i}")).ToList());

    private static (int, int) FullSize(LayoutPhoto _) => (2048, 1152);

    [Theory]
    [InlineData(256, 8, 14)]
    [InlineData(512, 4, 7)]
    [InlineData(1024, 2, 3)]
    public void Grid_ForTileWidths(int tile, int cols, int rows)
    {
        Assert.Equal((cols, rows), SheetPlanner.Grid(tile));
    }

    [Fact]
    public void Plan_RoomMovesToNewSheetWhenItFitsEmpty()
    {
        // 1024 tiles: 6 per sheet. Rooms of 4 and 4 -> two sheets.
        var tiles = SheetPlanner.Plan([Room(0, 4), Room(1, 4)], 1024, FullSize);
        Assert.Equal(new[] { 0, 0, 0, 0, 1, 1, 1, 1 }, tiles.Select(t => t.Sheet));
    }

    [Fact]
    public void Plan_SmallRoomsShareASheet()
    {
        var tiles = SheetPlanner.Plan([Room(0, 2), Room(1, 3)], 1024, FullSize);
        Assert.All(tiles, t => Assert.Equal(0, t.Sheet));
        Assert.Equal((0, 2), (tiles[4].CellX, tiles[4].CellY)); // row-major, 2 columns
    }

    [Fact]
    public void Plan_OversizedRoomSpansSheets()
    {
        var tiles = SheetPlanner.Plan([Room(0, 2), Room(1, 13)], 1024, FullSize);
        Assert.Equal(new[] { 2, 6, 6, 1 }, tiles.GroupBy(t => t.Sheet).Select(g => g.Count()));
    }

    [Fact]
    public void Plan_RectKeepsAspectInsideCellMinusPadding()
    {
        var tiles = SheetPlanner.Plan([Room(0, 10)], 256, p => p.RemoteId == "r0-9" ? (864, 1152) : (2048, 1152));
        Assert.Equal(new Int32Rect(3, 2, 249, 140), tiles[0].Rect); // manifest format example
        Assert.Equal(new Int32Rect(256 + 3, 2, 249, 140), tiles[1].Rect);
        // 10th photo sits in cell (1, 1): 864x1152 portrait -> 105x140, centred.
        var portrait = tiles[9];
        Assert.Equal((1, 1), (portrait.CellX, portrait.CellY));
        Assert.Equal(new Int32Rect(256 + 2 + (252 - 105) / 2, 144 + 2, 105, 140), portrait.Rect);
    }

    [Fact]
    public void Render_DrawsTileWithEdgeExtendedPadding()
    {
        var tile = new SheetTile("r", 0, 0, 0, new Int32Rect(3, 2, 249, 140));
        var red = Solid(64, 36, Colors.Red);
        var rgb = StaRunner.Run(() => SheetRenderer.Render([(tile, red)]));
        Assert.Equal(2048 * 2048 * 3, rgb.Length);
        (byte, byte, byte) At(int x, int y) { int i = (y * 2048 + x) * 3; return (rgb[i], rgb[i + 1], rgb[i + 2]); }
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(3 + 124, 2 + 70)); // centre
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(3 + 249, 2 + 70)); // 1 px right of the rect: padding
        Assert.Equal(((byte)255, (byte)0, (byte)0), At(2, 1));            // padding corner
        Assert.Equal(((byte)0, (byte)0, (byte)0), At(3 + 249 + 4, 2 + 70)); // beyond the padding: black
    }

    [Fact]
    public void Render_FromWorkerThread_MarshalsToSta()
    {
        var tile = new SheetTile("r", 0, 0, 0, new Int32Rect(3, 2, 249, 140));
        var rgb = Task.Run(() => SheetRenderer.Render([(tile, Solid(8, 8, Colors.Blue))])).Result;
        int i = (72 * 2048 + 100) * 3;
        Assert.Equal(255, rgb[i + 2]);
    }

    private static BitmapSource Solid(int w, int h, Color c)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255; }
        var bmp = WpfThread.Run(() => { var made = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4); made.Freeze(); return made; });
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Every picture is drawn on a thread of its own. The window class WPF makes for it has to go with the thread: its name
    /// comes out of a table all programs share, which a publish of the whole gallery once filled.</summary>
    [Fact]
    public void Drawing_leaves_no_window_class_behind()
    {
        var picture = Solid(8, 8, Colors.Blue);
        SheetRenderer.Downscale(picture, 4, 4);
        int before = OwnWindowClasses();
        for (int i = 0; i < 20; i++) SheetRenderer.Downscale(picture, 4, 4);
        Assert.InRange(OwnWindowClasses() - before, 0, 5);      // other tests run beside this one
    }

    private static int OwnWindowClasses()
    {
        string own = $"HwndWrapper[{AppDomain.CurrentDomain.FriendlyName};";
        var name = new System.Text.StringBuilder(300);
        int count = 0;
        for (uint atom = 0xC000; atom <= 0xFFFF; atom++)
            if (GetClipboardFormatName(atom, name, name.Capacity) > 0 && name.ToString().StartsWith(own, StringComparison.Ordinal)) count++;
        return count;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClipboardFormatName(uint format, System.Text.StringBuilder name, int size);
}
