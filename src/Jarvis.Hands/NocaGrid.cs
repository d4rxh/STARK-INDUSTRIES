using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Jarvis.Hands;

/// <summary>
/// NOCA-inspired visual coordinate grounding utilities:
/// maps 0..1000 normalized grid coordinates, renders crisp coordinate overlays and cursor reticles,
/// extracts zoomed region crops with exact coordinate back-mapping, and computes fast visual change scores.
/// </summary>
public static class NocaGrid
{
    public readonly record struct CropResult(byte[] ZoomGridPng, double OriginX, double OriginY, double ScaleX, double ScaleY, int CropW, int CropH);

    // Compact 3x5 bitmap glyphs for digits '0'..'9', LSB-first per row (bits 2,1,0 = left..right).
    static readonly byte[][] Digits =
    [
        [0b111, 0b101, 0b101, 0b101, 0b111], // 0
        [0b010, 0b110, 0b010, 0b010, 0b111], // 1
        [0b111, 0b001, 0b111, 0b100, 0b111], // 2
        [0b111, 0b001, 0b111, 0b001, 0b111], // 3
        [0b101, 0b101, 0b111, 0b001, 0b001], // 4
        [0b111, 0b100, 0b111, 0b001, 0b111], // 5
        [0b111, 0b100, 0b111, 0b101, 0b111], // 6
        [0b111, 0b001, 0b001, 0b010, 0b010], // 7
        [0b111, 0b101, 0b111, 0b101, 0b111], // 8
        [0b111, 0b101, 0b111, 0b001, 0b111], // 9
    ];

    /// <summary>Maps normalized 0..1000 coordinates to inclusive pixel indices inside [0, size-1].</summary>
    public static (int X, int Y) GridPoint(int width, int height, double normX, double normY)
    {
        if (width < 1) width = 1;
        if (height < 1) height = 1;
        var nx = Math.Clamp(normX, 0.0, 1000.0);
        var ny = Math.Clamp(normY, 0.0, 1000.0);
        var px = Math.Clamp((int)Math.Round(nx * width / 1000.0), 0, width - 1);
        var py = Math.Clamp((int)Math.Round(ny * height / 1000.0), 0, height - 1);
        return (px, py);
    }

    /// <summary>Maps a normalized 0..1000 box (x, y, w, h) to exact integer crop pixels inside the image.</summary>
    public static (int X, int Y, int W, int H) GridRegion(int width, int height, double gx, double gy, double gw, double gh)
    {
        var x = Math.Clamp(gx, 0.0, 999.0);
        var y = Math.Clamp(gy, 0.0, 999.0);
        var w = Math.Clamp(gw, 1.0, 1000.0 - x);
        var h = Math.Clamp(gh, 1.0, 1000.0 - y);
        var (left, top) = GridPoint(width, height, x, y);
        var right = Math.Clamp((int)Math.Round((x + w) * width / 1000.0), left + 1, width);
        var bottom = Math.Clamp((int)Math.Round((y + h) * height / 1000.0), top + 1, height);
        return (left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    /// <summary>Maps a coordinate from a zoomed sub-grid (0..1000) back to the original 0..1000 space.</summary>
    public static (int OrigX, int OrigY) MapBack(double originX, double originY, double scaleX, double scaleY, double cropNormX, double cropNormY)
    {
        var ox = (int)Math.Clamp(Math.Round(originX + Math.Clamp(cropNormX, 0, 1000) * scaleX / 1000.0), 0, 1000);
        var oy = (int)Math.Clamp(Math.Round(originY + Math.Clamp(cropNormY, 0, 1000) * scaleY / 1000.0), 0, 1000);
        return (ox, oy);
    }

    /// <summary>Draws a translucent 10x10 NOCA coordinate grid (100..900), axis ruler labels, and optional cursor crosshair onto a BGRA buffer in-place.</summary>
    public static void AnnotateBgra(byte[] bgra, int width, int height, double? cursorNormX = null, double? cursorNormY = null)
    {
        if (width < 32 || height < 32 || bgra.Length < width * height * 4) return;
        int scale = width >= 900 ? 2 : 1;

        void Blend(int x, int y, byte r, byte g, byte b, float alpha)
        {
            if ((uint)x >= (uint)width || (uint)y >= (uint)height) return;
            int idx = (y * width + x) * 4;
            float inv = 1f - alpha;
            bgra[idx] = (byte)Math.Clamp(bgra[idx] * inv + b * alpha, 0, 255);
            bgra[idx + 1] = (byte)Math.Clamp(bgra[idx + 1] * inv + g * alpha, 0, 255);
            bgra[idx + 2] = (byte)Math.Clamp(bgra[idx + 2] * inv + r * alpha, 0, 255);
            bgra[idx + 3] = 255;
        }

        void FillRect(int rx, int ry, int rw, int rh, byte r, byte g, byte b, float alpha)
        {
            int x1 = Math.Min(width, Math.Max(0, rx + rw)), y1 = Math.Min(height, Math.Max(0, ry + rh));
            for (int y = Math.Max(0, ry); y < y1; y++)
                for (int x = Math.Max(0, rx); x < x1; x++)
                    Blend(x, y, r, g, b, alpha);
        }

        void DrawText(string text, int tx, int ty, byte r, byte g, byte b)
        {
            int pad = 2 * scale;
            int gw = text.Length * 4 * scale - scale;
            int gh = 5 * scale;
            FillRect(tx - pad, ty - pad, gw + pad * 2, gh + pad * 2, 12, 18, 28, 0.80f);
            int curX = tx;
            foreach (var ch in text)
            {
                if (ch is >= '0' and <= '9')
                {
                    var glyph = Digits[ch - '0'];
                    for (int row = 0; row < 5; row++)
                        for (int col = 0; col < 3; col++)
                            if ((glyph[row] & (1 << (2 - col))) != 0)
                                FillRect(curX + col * scale, ty + row * scale, scale, scale, r, g, b, 1.0f);
                }
                curX += 4 * scale;
            }
        }

        // Draw 100..900 grid lines with crisp shadow + cyan/amber accent so visible on both dark & light UIs.
        for (int step = 100; step <= 900; step += 100)
        {
            var (px, py) = GridPoint(width, height, step, step);
            for (int y = 0; y < height; y++)
            {
                if ((y & 7) >= 5) continue;
                Blend(px, y, 0, 235, 255, 0.36f);
                Blend(px + 1, y, 10, 15, 24, 0.25f);
            }
            for (int x = 0; x < width; x++)
            {
                if ((x & 7) >= 5) continue;
                Blend(x, py, 0, 235, 255, 0.36f);
                Blend(x, py + 1, 10, 15, 24, 0.25f);
            }
            DrawText(step.ToString(), Math.Clamp(px + 4, 4, width - 36 * scale), 6, 120, 245, 255);
            DrawText(step.ToString(), 6, Math.Clamp(py + 4, 24 * scale, height - 12 * scale), 255, 230, 120);
        }

        // Optional live pointer marker reticle (+)
        if (cursorNormX is >= 0 and <= 1000 && cursorNormY is >= 0 and <= 1000)
        {
            var (cx, cy) = GridPoint(width, height, cursorNormX.Value, cursorNormY.Value);
            int arm = 10 * scale;
            for (int d = -arm; d <= arm; d++)
            {
                Blend(cx + d, cy, 255, 50, 190, 0.92f);
                Blend(cx, cy + d, 255, 50, 190, 0.92f);
            }
            FillRect(cx - 2 * scale, cy - 2 * scale, 5 * scale, 5 * scale, 255, 255, 90, 0.95f);
        }
    }

    /// <summary>Encodes raw BGRA pixels to PNG, optionally downscaling proportionally to maxWidth.</summary>
    public static async Task<byte[]> EncodeBgraToPngAsync(byte[] bgra, int width, int height, uint maxWidth = 0, CancellationToken c = default)
    {
        using var bmp = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
        using var ms = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms).AsTask(c);
        enc.SetSoftwareBitmap(bmp);
        if (maxWidth > 0 && width > maxWidth)
        {
            enc.BitmapTransform.ScaledWidth = maxWidth;
            enc.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(height * (maxWidth / (double)width)));
            enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await enc.FlushAsync().AsTask(c);
        ms.Seek(0);
        using var net = ms.AsStreamForRead();
        using var outMs = new MemoryStream();
        await net.CopyToAsync(outMs, c);
        return outMs.ToArray();
    }

    /// <summary>Decodes PNG bytes to BGRA8 pixels + dimensions.</summary>
    public static async Task<(byte[] Bgra, int Width, int Height)> DecodePngBgraAsync(byte[] png, CancellationToken c = default)
    {
        using var ms = new InMemoryRandomAccessStream();
        await ms.WriteAsync(png.AsBuffer()).AsTask(c);
        ms.Seek(0);
        var dec = await BitmapDecoder.CreateAsync(ms).AsTask(c);
        using var sb = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask(c);
        int w = sb.PixelWidth, h = sb.PixelHeight;
        var buf = new byte[w * h * 4];
        sb.CopyToBuffer(buf.AsBuffer());
        return (buf, w, h);
    }

    /// <summary>
    /// Crops a 0..1000 normalized box from rawPng, enlarges it cleanly, annotates it with a fresh 0..1000 local grid,
    /// and returns exact origin/scale metadata so zoomed points map cleanly back to the original image.
    /// </summary>
    public static async Task<CropResult> CropAnnotatedPngAsync(byte[] rawPng, double gx, double gy, double gw, double gh, uint outWidth = 1024, CancellationToken c = default)
    {
        using var srcStream = new InMemoryRandomAccessStream();
        await srcStream.WriteAsync(rawPng.AsBuffer()).AsTask(c);
        srcStream.Seek(0);
        var dec = await BitmapDecoder.CreateAsync(srcStream).AsTask(c);
        int origW = (int)dec.PixelWidth, origH = (int)dec.PixelHeight;
        var (cx, cy, cw, ch) = GridRegion(origW, origH, gx, gy, gw, gh);
        uint targetW = Math.Clamp(outWidth, 64u, 2048u);
        uint targetH = (uint)Math.Clamp(Math.Round(ch * (targetW / (double)cw)), 1, 2048);

        using var sb = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask(c);
        using var cropEncStream = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, cropEncStream).AsTask(c);
        enc.SetSoftwareBitmap(sb);
        enc.BitmapTransform.Bounds = new BitmapBounds { X = (uint)cx, Y = (uint)cy, Width = (uint)cw, Height = (uint)ch };
        enc.BitmapTransform.ScaledWidth = targetW;
        enc.BitmapTransform.ScaledHeight = targetH;
        enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        await enc.FlushAsync().AsTask(c);

        var (zoomBgra, zw, zh) = await DecodePngBgraAsync(await ReadAllAsync(cropEncStream, c), c);
        AnnotateBgra(zoomBgra, zw, zh);
        var zoomPng = await EncodeBgraToPngAsync(zoomBgra, zw, zh, 0, c);

        return new CropResult(
            zoomPng,
            cx * 1000.0 / origW,
            cy * 1000.0 / origH,
            cw * 1000.0 / origW,
            ch * 1000.0 / origH,
            cw,
            ch);
    }

    static async Task<byte[]> ReadAllAsync(InMemoryRandomAccessStream s, CancellationToken c)
    {
        s.Seek(0);
        using var net = s.AsStreamForRead();
        using var ms = new MemoryStream();
        await net.CopyToAsync(ms, c);
        return ms.ToArray();
    }

    /// <summary>Compact 32x32 intensity signature of a BGRA frame for fast post-action visual change checks.</summary>
    public static byte[] ComputeSignature(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return [];
        const int grid = 32;
        var sig = new byte[grid * grid];
        for (int gy = 0; gy < grid; gy++)
        {
            int y = (int)((gy + 0.5) * height / grid);
            for (int gx = 0; gx < grid; gx++)
            {
                int x = (int)((gx + 0.5) * width / grid);
                int idx = (Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)) * 4;
                sig[gy * grid + gx] = (byte)((bgra[idx] + bgra[idx + 1] * 2 + bgra[idx + 2]) / 4);
            }
        }
        return sig;
    }

    /// <summary>Percentage (0..100) of sampled 32x32 regions that shifted visibly after an action.</summary>
    public static double DiffPercent(byte[] before, byte[] after)
    {
        if (before.Length == 0 || before.Length != after.Length) return -1;
        int changed = 0;
        for (int i = 0; i < before.Length; i++)
            if (Math.Abs(before[i] - after[i]) > 10) changed++;
        return changed * 100.0 / before.Length;
    }
}
