using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BrimDeck.Native;

// Whether two pictures have the very same colour in every pixel, whatever file each came in. Alpha is left out: a screenshot
// copied only as a bitmap reads with every alpha at 0 and is kept as opaque (ClipboardWatch), while another program may keep it
// as it read it. The pixels are read a band of rows at a time and the comparison stops at the first that differs.
internal static class PicturePixels
{
    public static bool Same(byte[] first, byte[] second) =>
        first.AsSpan().SequenceEqual(second) || Decode(first) is { } a && Decode(second) is { } b && Same(a, b);
    public static bool Same(byte[] encoded, BitmapSource picture) => Decode(encoded) is { } decoded && Same(decoded, picture);

    public static bool Same(BitmapSource first, BitmapSource second)
    {
        if (first.PixelWidth != second.PixelWidth || first.PixelHeight != second.PixelHeight) return false;
        BitmapSource a = Bgra(first), b = Bgra(second);
        int width = a.PixelWidth, height = a.PixelHeight, stride = width * 4, rows = Math.Clamp(262144 / stride, 1, height);
        var left = new byte[stride * rows];
        var right = new byte[stride * rows];
        for (int top = 0; top < height; top += rows)
        {
            int count = Math.Min(rows, height - top);
            var area = new Int32Rect(0, top, width, count);
            a.CopyPixels(area, left, stride, 0);
            b.CopyPixels(area, right, stride, 0);
            var x = MemoryMarshal.Cast<byte, uint>(left.AsSpan(0, stride * count));
            var y = MemoryMarshal.Cast<byte, uint>(right.AsSpan(0, stride * count));
            for (int i = 0; i < x.Length; i++)
                if (((x[i] ^ y[i]) & 0x00FFFFFF) != 0) return false;
        }
        return true;
    }

    private static BitmapSource Bgra(BitmapSource image) =>
        image.Format == PixelFormats.Bgra32 || image.Format == PixelFormats.Bgr32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

    private static BitmapSource? Decode(byte[] encoded)
    {
        try
        {
            using var input = new MemoryStream(encoded, writable: false);
            return BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        }
        catch (Exception error) when (error is IOException or FileFormatException or NotSupportedException or ArgumentException
            or InvalidOperationException or OverflowException or ExternalException) { return null; }
    }
}
