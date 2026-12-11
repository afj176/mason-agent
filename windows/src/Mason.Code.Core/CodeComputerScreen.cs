using System.IO.Compression;

namespace Mason.Code;

/// <summary>A display as Windows numbers it, in physical pixels.</summary>
public sealed record CodeComputerDisplay(int Number, int Left, int Top, int Width, int Height, bool Primary);

/// <summary>A capture of one display at physical pixels (BGRA, top row first).</summary>
public sealed record CodeComputerCapture(CodeComputerDisplay Display, byte[] Pixels);

/// <summary>
/// The latest screenshot the model saw (§3, §11.5): the display, its physical rectangle, and the picture fitted inside
/// 1280×800 keeping its shape (never scaled up). Every coordinate the model gives is in this picture; Mason maps it back
/// to the screen, and points outside it are refused, not clamped.
/// </summary>
public sealed record CodeComputerFrame(int Display, int DisplayCount, int Left, int Top, int PhysicalWidth, int PhysicalHeight, int Width, int Height, byte[] Pixels)
{
    public const int MaxWidth = 1280, MaxHeight = 800;

    /// <summary>The picture's size for a display: fitted inside 1280×800, never larger than the display.</summary>
    public static (int Width, int Height) Fit(int width, int height, int maxWidth = MaxWidth, int maxHeight = MaxHeight)
    {
        double ratio = Math.Min(1, Math.Min(maxWidth / (double)width, maxHeight / (double)height));
        return (Math.Max(1, (int)Math.Round(width * ratio)), Math.Max(1, (int)Math.Round(height * ratio)));
    }

    public bool Inside(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    /// <summary>A screenshot pixel as a physical screen point (the centre of the screen pixels it stands for).</summary>
    public (int X, int Y) ToScreen(int x, int y) =>
        (Left + Math.Min(PhysicalWidth - 1, (int)Math.Floor((x + 0.5) * PhysicalWidth / Width)), Top + Math.Min(PhysicalHeight - 1, (int)Math.Floor((y + 0.5) * PhysicalHeight / Height)));

    /// <summary>A physical screen point in screenshot pixels, or null when it is on another display.</summary>
    public (int X, int Y)? ToShot(int px, int py)
    {
        if (px < Left || py < Top || px >= Left + PhysicalWidth || py >= Top + PhysicalHeight) return null;
        return ((int)Math.Floor((px - Left + 0.5) * Width / PhysicalWidth), (int)Math.Floor((py - Top + 0.5) * Height / PhysicalHeight));
    }

    /// <summary>A screenshot region [x0,y0,x1,y1] as a physical rectangle on this display.</summary>
    public (int X, int Y, int Width, int Height) RegionToScreen(int x0, int y0, int x1, int y1)
    {
        int left = (int)Math.Floor(x0 * (double)PhysicalWidth / Width), top = (int)Math.Floor(y0 * (double)PhysicalHeight / Height);
        int right = (int)Math.Ceiling(x1 * (double)PhysicalWidth / Width), bottom = (int)Math.Ceiling(y1 * (double)PhysicalHeight / Height);
        right = Math.Min(PhysicalWidth, Math.Max(left + 1, right)); bottom = Math.Min(PhysicalHeight, Math.Max(top + 1, bottom));
        return (left, top, right - left, bottom - top);
    }

    /// <summary>Fits a capture into a frame.</summary>
    public static CodeComputerFrame From(CodeComputerCapture capture, int displayCount)
    {
        var d = capture.Display;
        var (w, h) = Fit(d.Width, d.Height);
        return new(d.Number, displayCount, d.Left, d.Top, d.Width, d.Height, w, h, CodeComputerImage.Resize(capture.Pixels, d.Width, d.Height, w, h));
    }

    /// <summary>The same display captured again, fitted the same way, for the patch check.</summary>
    public byte[] Refit(CodeComputerCapture capture) => CodeComputerImage.Resize(capture.Pixels, capture.Display.Width, capture.Display.Height, Width, Height);

    public string Line(string? frontApp) => $"Screen {Width}×{Height} (display {Display} of {DisplayCount})." + (frontApp is { Length: > 0 } app ? " Front app: " + app + "." : "");
}

/// <summary>Pixels without any image library: area-average resizing, cropping, covering, the patch check and PNG.</summary>
public static class CodeComputerImage
{
    /// <summary>Resizes a BGRA picture: averaging when it shrinks, nearest pixel when it grows (zoom of a small region).</summary>
    public static byte[] Resize(byte[] source, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return (byte[])source.Clone();
        var result = new byte[dw * dh * 4];
        var xs = new int[dw + 1]; var ys = new int[dh + 1];
        for (int x = 0; x <= dw; x++) xs[x] = (int)((long)x * sw / dw);
        for (int y = 0; y <= dh; y++) ys[y] = (int)((long)y * sh / dh);
        for (int y = 0; y < dh; y++)
        {
            int y0 = ys[y], y1 = Math.Max(y0 + 1, ys[y + 1]);
            for (int x = 0; x < dw; x++)
            {
                int x0 = xs[x], x1 = Math.Max(x0 + 1, xs[x + 1]);
                long b = 0, g = 0, r = 0; int n = 0;
                for (int yy = y0; yy < y1 && yy < sh; yy++)
                {
                    int row = yy * sw * 4;
                    for (int xx = x0; xx < x1 && xx < sw; xx++) { int i = row + xx * 4; b += source[i]; g += source[i + 1]; r += source[i + 2]; n++; }
                }
                int o = (y * dw + x) * 4; n = Math.Max(1, n);
                result[o] = (byte)(b / n); result[o + 1] = (byte)(g / n); result[o + 2] = (byte)(r / n); result[o + 3] = 255;
            }
        }
        return result;
    }

    public static byte[] Crop(byte[] source, int sw, int x, int y, int w, int h)
    {
        var result = new byte[w * h * 4];
        for (int row = 0; row < h; row++) Buffer.BlockCopy(source, ((y + row) * sw + x) * 4, result, row * w * 4, w * 4);
        return result;
    }

    /// <summary>§3: windows of apps that are not allowed are covered. <paramref name="windows"/> come bottom to top (z-order),
    /// in display coordinates; a later allowed window uncovers what it lies over, as on screen.</summary>
    public static void Cover(byte[] pixels, int width, int height, IEnumerable<(int X, int Y, int Width, int Height, bool Shown)> windows)
    {
        var covered = new bool[width * height];
        bool any = false;
        foreach (var (x, y, w, h, shown) in windows)
        {
            int left = Math.Max(0, x), top = Math.Max(0, y), right = Math.Min(width, x + w), bottom = Math.Min(height, y + h);
            for (int row = top; row < bottom; row++)
                for (int col = left; col < right; col++) covered[row * width + col] = !shown;
            any |= !shown;
        }
        if (!any) return;
        for (int i = 0; i < covered.Length; i++)
            if (covered[i]) { int o = i * 4; pixels[o] = 0x58; pixels[o + 1] = 0x55; pixels[o + 2] = 0x52; pixels[o + 3] = 255; }
    }

    /// <summary>§11.5: the mean absolute difference (0–255) of a 64×64 patch around a point, over red, green and blue.</summary>
    public static double PatchDifference(byte[] before, byte[] after, int width, int height, int x, int y, int size = 64)
    {
        int left = Math.Clamp(x - size / 2, 0, Math.Max(0, width - 1)), top = Math.Clamp(y - size / 2, 0, Math.Max(0, height - 1));
        int right = Math.Min(width, left + size), bottom = Math.Min(height, top + size);
        long sum = 0; long count = 0;
        for (int row = top; row < bottom; row++)
            for (int col = left; col < right; col++)
            {
                int i = (row * width + col) * 4;
                sum += Math.Abs(before[i] - after[i]) + Math.Abs(before[i + 1] - after[i + 1]) + Math.Abs(before[i + 2] - after[i + 2]);
                count += 3;
            }
        return count == 0 ? 0 : sum / (double)count;
    }

    /// <summary>The threshold of §11.5: more than 12/255 on average means the screen changed.</summary>
    public const double ChangedAbove = 12;

    /// <summary>A BGRA picture as an RGB PNG (8 bits, the Sub filter on every row, zlib).</summary>
    public static byte[] Png(byte[] bgra, int width, int height)
    {
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, true))
        {
            var line = new byte[1 + width * 3];
            for (int y = 0; y < height; y++)
            {
                line[0] = 1; // Sub
                int o = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int i = o + x * 4, j = 1 + x * 3;
                    byte r = bgra[i + 2], g = bgra[i + 1], b = bgra[i];
                    if (x == 0) { line[j] = r; line[j + 1] = g; line[j + 2] = b; }
                    else { int p = i - 4; line[j] = (byte)(r - bgra[p + 2]); line[j + 1] = (byte)(g - bgra[p + 1]); line[j + 2] = (byte)(b - bgra[p]); }
                }
                z.Write(line, 0, line.Length);
            }
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBig(header, 0, width); WriteBig(header, 4, height); header[8] = 8; header[9] = 2; header[10] = 0; header[11] = 0; header[12] = 0;
        Chunk(png, "IHDR", header); Chunk(png, "IDAT", raw.ToArray()); Chunk(png, "IEND", []);
        return png.ToArray();
    }

    static void WriteBig(byte[] buffer, int at, int value) { buffer[at] = (byte)(value >> 24); buffer[at + 1] = (byte)(value >> 16); buffer[at + 2] = (byte)(value >> 8); buffer[at + 3] = (byte)value; }

    static void Chunk(Stream png, string type, byte[] data)
    {
        var length = new byte[4]; WriteBig(length, 0, data.Length); png.Write(length);
        var body = new byte[4 + data.Length];
        for (int i = 0; i < 4; i++) body[i] = (byte)type[i];
        Buffer.BlockCopy(data, 0, body, 4, data.Length);
        png.Write(body);
        var crc = new byte[4]; WriteBig(crc, 0, unchecked((int)Crc(body))); png.Write(crc);
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Crc(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    /// <summary>Reads back the size of a PNG (for checks and the thread's thumbnails).</summary>
    public static (int Width, int Height)? PngSize(byte[] png) =>
        png.Length >= 24 && png[0] == 0x89 && png[1] == 0x50 ? ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]) : null;
}
