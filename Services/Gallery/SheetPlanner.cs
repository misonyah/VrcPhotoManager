using System.Windows;

namespace VrcPhotoManager.Services.Gallery;

/// <summary>A photo's place on a preview sheet: its grid cell and its exact pixel rectangle
/// (top-left origin, without the edge-extended padding).</summary>
public sealed record SheetTile(string RemoteId, int Sheet, int CellX, int CellY, Int32Rect Rect);

/// <summary>
/// Preview-sheet packing (publishing spec section 3): 2048x2048 sheets of equal 16:9 cells, filled
/// row by row; a room that does not fit the rest of a sheet but fits an empty one starts a new
/// sheet, a room larger than a sheet continues over several.
/// </summary>
public static class SheetPlanner
{
    public const int SheetSize = 2048;
    public const int Padding = 2;

    public static int CellHeight(int tileWidth) => (int)Math.Round(tileWidth * 9 / 16.0);

    public static (int Columns, int Rows) Grid(int tileWidth) => (SheetSize / tileWidth, SheetSize / CellHeight(tileWidth));

    public static IReadOnlyList<SheetTile> Plan(IReadOnlyList<LayoutRoom> rooms, int tileWidth, Func<LayoutPhoto, (int W, int H)> servedSize)
    {
        int cellH = CellHeight(tileWidth);
        var (cols, rows) = Grid(tileWidth);
        int perSheet = cols * rows;
        if (perSheet < 1) throw new ArgumentOutOfRangeException(nameof(tileWidth));

        var tiles = new List<SheetTile>();
        int sheet = 0, used = 0;
        foreach (var room in rooms)
        {
            int n = room.Photos.Count;
            if (used > 0 && n > perSheet - used) { sheet++; used = 0; }
            foreach (var photo in room.Photos)
            {
                if (used == perSheet) { sheet++; used = 0; }
                int cx = used % cols, cy = used / cols;
                var (w, h) = servedSize(photo);
                tiles.Add(new SheetTile(photo.RemoteId, sheet, cx, cy, FitRect(cx * tileWidth, cy * cellH, tileWidth, cellH, w, h)));
                used++;
            }
        }
        return tiles;
    }

    private static Int32Rect FitRect(int cellX, int cellY, int cellW, int cellH, int w, int h)
    {
        int innerW = cellW - 2 * Padding, innerH = cellH - 2 * Padding;
        double scale = Math.Min((double)innerW / w, (double)innerH / h);
        int rw = Math.Clamp((int)Math.Round(w * scale), 1, innerW);
        int rh = Math.Clamp((int)Math.Round(h * scale), 1, innerH);
        return new Int32Rect(cellX + Padding + (innerW - rw) / 2, cellY + Padding + (innerH - rh) / 2, rw, rh);
    }
}
