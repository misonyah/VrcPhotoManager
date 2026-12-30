namespace VrcPhotoManager.Services.Gallery;

/// <summary>
/// BC1 (DXT1) encoder and decoder for photo packs, in Unity's raw texture layout (manifest format
/// section 6.1): mip 0 first, every mip down to 1x1, block rows from the bottom of the image. In
/// other words the image is flipped vertically and then encoded as standard BC1, 4-colour mode.
/// Written here because the app uses WPF imaging only (no third-party image libraries).
/// </summary>
public static class Bc1
{
    /// <summary>Bump when the encoder's output changes, so exports re-encode and re-upload packs.</summary>
    public const int EncoderVersion = 1;

    public static int MipCount(int w, int h) => (int)Math.Floor(Math.Log2(Math.Max(w, h))) + 1;

    public static long TextureLength(int w, int h)
    {
        long total = 0;
        for (int m = 0, n = MipCount(w, h); m < n; m++)
            total += (long)BlocksAcross(Math.Max(1, w >> m)) * BlocksAcross(Math.Max(1, h >> m)) * 8;
        return total;
    }

    private static int BlocksAcross(int pixels) => (pixels + 3) / 4;

    /// <summary>Encodes a top-down Bgra32 image (alpha ignored) with its full mip chain.</summary>
    public static byte[] EncodeTexture(byte[] bgra, int w, int h, out int mipCount)
    {
        mipCount = MipCount(w, h);
        var output = new byte[TextureLength(w, h)];
        long offset = 0;
        byte[] level = bgra;
        int mw = w, mh = h;
        for (int m = 0; m < mipCount; m++)
        {
            if (m > 0)
            {
                level = MipChain.Next(level, mw, mh);
                mw = Math.Max(1, mw >> 1);
                mh = Math.Max(1, mh >> 1);
            }
            EncodeLevel(level, mw, mh, output, offset);
            offset += (long)BlocksAcross(mw) * BlocksAcross(mh) * 8;
        }
        return output;
    }

    private static void EncodeLevel(byte[] bgra, int w, int h, byte[] output, long offset)
    {
        int bw = BlocksAcross(w), bh = BlocksAcross(h);
        Parallel.For(0, bh, by =>
        {
            Span<int> block = stackalloc int[48];
            for (int bx = 0; bx < bw; bx++)
            {
                for (int r = 0; r < 4; r++)
                {
                    // Block row 0 is the bottom of the image; partial blocks repeat the edge pixels.
                    int y = h - 1 - Math.Min(by * 4 + r, h - 1);
                    for (int c = 0; c < 4; c++)
                    {
                        int x = Math.Min(bx * 4 + c, w - 1);
                        int i = (y * w + x) * 4, k = (r * 4 + c) * 3;
                        block[k] = bgra[i + 2];
                        block[k + 1] = bgra[i + 1];
                        block[k + 2] = bgra[i];
                    }
                }
                EncodeBlock(block, output.AsSpan((int)(offset + ((long)by * bw + bx) * 8), 8));
            }
        });
    }

    /// <summary>Decodes mip 0 back to a top-down Bgra32 image (tests and diagnostics).</summary>
    public static byte[] DecodeTexture(byte[] data, int w, int h)
    {
        var bgra = new byte[w * h * 4];
        int bw = BlocksAcross(w), bh = BlocksAcross(h);
        Span<int> palette = stackalloc int[12];
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                int o = (by * bw + bx) * 8;
                int c0 = data[o] | (data[o + 1] << 8), c1 = data[o + 2] | (data[o + 3] << 8);
                Palette(c0, c1, palette);
                for (int r = 0; r < 4; r++)
                {
                    int dy = by * 4 + r;
                    if (dy >= h) continue;
                    int y = h - 1 - dy;
                    for (int c = 0; c < 4; c++)
                    {
                        int x = bx * 4 + c;
                        if (x >= w) continue;
                        int idx = (data[o + 4 + r] >> (2 * c)) & 3;
                        int i = (y * w + x) * 4;
                        bgra[i] = (byte)palette[idx * 3 + 2];
                        bgra[i + 1] = (byte)palette[idx * 3 + 1];
                        bgra[i + 2] = (byte)palette[idx * 3];
                        bgra[i + 3] = 255;
                    }
                }
            }
        }
        return bgra;
    }

    private static void Expand(int c565, Span<int> rgb)
    {
        int r = (c565 >> 11) & 31, g = (c565 >> 5) & 63, b = c565 & 31;
        rgb[0] = (r << 3) | (r >> 2);
        rgb[1] = (g << 2) | (g >> 4);
        rgb[2] = (b << 3) | (b >> 2);
    }

    private static void Palette(int c0, int c1, Span<int> p)
    {
        Expand(c0, p[..3]);
        Expand(c1, p.Slice(3, 3));
        for (int ch = 0; ch < 3; ch++)
        {
            if (c0 > c1)
            {
                p[6 + ch] = (2 * p[ch] + p[3 + ch] + 1) / 3;
                p[9 + ch] = (p[ch] + 2 * p[3 + ch] + 1) / 3;
            }
            else
            {
                p[6 + ch] = (p[ch] + p[3 + ch]) / 2;
                p[9 + ch] = 0;
            }
        }
    }

    private static int Quantize(double r, double g, double b) =>
        (Math.Clamp((int)Math.Round(r * 31 / 255), 0, 31) << 11)
        | (Math.Clamp((int)Math.Round(g * 63 / 255), 0, 63) << 5)
        | Math.Clamp((int)Math.Round(b * 31 / 255), 0, 31);

    /// <summary>16 RGB colours (48 ints, row-major in the block) -> 8 bytes.</summary>
    internal static void EncodeBlock(ReadOnlySpan<int> px, Span<byte> dst)
    {
        double mr = 0, mg = 0, mb = 0;
        for (int i = 0; i < 16; i++)
        {
            mr += px[i * 3];
            mg += px[i * 3 + 1];
            mb += px[i * 3 + 2];
        }
        mr /= 16; mg /= 16; mb /= 16;

        double crr = 0, crg = 0, crb = 0, cgg = 0, cgb = 0, cbb = 0;
        for (int i = 0; i < 16; i++)
        {
            double r = px[i * 3] - mr, g = px[i * 3 + 1] - mg, b = px[i * 3 + 2] - mb;
            crr += r * r; crg += r * g; crb += r * b; cgg += g * g; cgb += g * b; cbb += b * b;
        }

        // Principal axis of the colours by power iteration.
        double ar = 1, ag = 1, ab = 1;
        for (int it = 0; it < 8; it++)
        {
            double nr = crr * ar + crg * ag + crb * ab;
            double ng = crg * ar + cgg * ag + cgb * ab;
            double nb = crb * ar + cgb * ag + cbb * ab;
            double len = Math.Sqrt(nr * nr + ng * ng + nb * nb);
            if (len < 1e-9) break;
            ar = nr / len; ag = ng / len; ab = nb / len;
        }
        double alen = Math.Sqrt(ar * ar + ag * ag + ab * ab);
        ar /= alen; ag /= alen; ab /= alen;

        double minT = double.MaxValue, maxT = double.MinValue;
        for (int i = 0; i < 16; i++)
        {
            double t = (px[i * 3] - mr) * ar + (px[i * 3 + 1] - mg) * ag + (px[i * 3 + 2] - mb) * ab;
            minT = Math.Min(minT, t);
            maxT = Math.Max(maxT, t);
        }
        double inset = (maxT - minT) / 16;
        double hi = maxT - inset, lo = minT + inset;
        int q0 = Quantize(mr + ar * hi, mg + ag * hi, mb + ab * hi);
        int q1 = Quantize(mr + ar * lo, mg + ag * lo, mb + ab * lo);

        Span<int> idx = stackalloc int[16];
        long err = Fit(px, ref q0, ref q1, idx);

        // One least-squares refinement of the endpoints for the chosen indices.
        if (q0 != q1)
        {
            double aa = 0, abSum = 0, bb = 0, xr = 0, xg = 0, xb = 0, yr = 0, yg = 0, yb = 0;
            for (int i = 0; i < 16; i++)
            {
                double a = idx[i] switch { 0 => 1, 1 => 0, 2 => 2.0 / 3, _ => 1.0 / 3 };
                double b = 1 - a;
                aa += a * a; abSum += a * b; bb += b * b;
                xr += a * px[i * 3]; xg += a * px[i * 3 + 1]; xb += a * px[i * 3 + 2];
                yr += b * px[i * 3]; yg += b * px[i * 3 + 1]; yb += b * px[i * 3 + 2];
            }
            double det = aa * bb - abSum * abSum;
            if (Math.Abs(det) > 1e-9)
            {
                double f = 1 / det;
                int r0 = Quantize((bb * xr - abSum * yr) * f, (bb * xg - abSum * yg) * f, (bb * xb - abSum * yb) * f);
                int r1 = Quantize((aa * yr - abSum * xr) * f, (aa * yg - abSum * xg) * f, (aa * yb - abSum * xb) * f);
                Span<int> idx2 = stackalloc int[16];
                long err2 = Fit(px, ref r0, ref r1, idx2);
                if (err2 < err)
                {
                    q0 = r0;
                    q1 = r1;
                    idx2.CopyTo(idx);
                }
            }
        }

        dst[0] = (byte)q0;
        dst[1] = (byte)(q0 >> 8);
        dst[2] = (byte)q1;
        dst[3] = (byte)(q1 >> 8);
        for (int r = 0; r < 4; r++)
            dst[4 + r] = (byte)(idx[r * 4] | (idx[r * 4 + 1] << 2) | (idx[r * 4 + 2] << 4) | (idx[r * 4 + 3] << 6));
    }

    /// <summary>Orders the endpoints for 4-colour mode (c0 > c1), picks the nearest palette entry
    /// per pixel and returns the squared error. Equal endpoints: every index 0 (colour c0).</summary>
    private static long Fit(ReadOnlySpan<int> px, ref int c0, ref int c1, Span<int> idx)
    {
        if (c0 < c1) (c0, c1) = (c1, c0);
        Span<int> p = stackalloc int[12];
        Palette(c0, c1, p);
        int entries = c0 == c1 ? 1 : 4;
        long err = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0;
            long bestD = long.MaxValue;
            for (int e = 0; e < entries; e++)
            {
                long dr = px[i * 3] - p[e * 3], dg = px[i * 3 + 1] - p[e * 3 + 1], db = px[i * 3 + 2] - p[e * 3 + 2];
                long d = dr * dr + dg * dg + db * db;
                if (d < bestD)
                {
                    bestD = d;
                    best = e;
                }
            }
            idx[i] = best;
            err += bestD;
        }
        return err;
    }
}
