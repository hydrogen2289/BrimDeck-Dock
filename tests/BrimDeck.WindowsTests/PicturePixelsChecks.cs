using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Native;

// The same picture in files of different kinds is the same picture; one pixel changed makes another.
internal static class PicturePixelsChecks
{
    public static void Run(Action<string, bool> check)
    {
        const int width = 300, height = 1200;
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = (byte)(i / 4 % 251); pixels[i + 1] = (byte)(i / 4 / width); pixels[i + 2] = 200; pixels[i + 3] = 255; }
        var opaque = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);

        var clear = (byte[])pixels.Clone();
        for (int i = 3; i < clear.Length; i += 4) clear[i] = 0;
        var transparent = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, clear, width * 4);

        var changed = (byte[])pixels.Clone();
        changed[(1100 * width + 250) * 4 + 1] ^= 1;
        var marked = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, changed, width * 4);

        byte[] png = Encode(new PngBitmapEncoder(), opaque);
        byte[] interlaced = Encode(new PngBitmapEncoder { Interlace = PngInterlaceOption.On }, opaque);
        byte[] bmp = Encode(new BmpBitmapEncoder(), new FormatConvertedBitmap(opaque, PixelFormats.Bgr24, null, 0));

        check("Pictures: the same pixels in PNG files encoded differently, and in a BMP, are the same picture",
            !png.AsSpan().SequenceEqual(interlaced) && PicturePixels.Same(png, interlaced) && PicturePixels.Same(png, bmp) && PicturePixels.Same(png, opaque));
        check("Pictures: alpha is left out", PicturePixels.Same(png, transparent));
        check("Pictures: one channel of one pixel changed, near the end, makes another picture",
            !PicturePixels.Same(png, marked) && !PicturePixels.Same(png, Encode(new PngBitmapEncoder(), marked)));
        check("Pictures: another size, or a file that is not a picture, is not the same",
            !PicturePixels.Same(png, BitmapSource.Create(width, height - 1, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4))
            && !PicturePixels.Same(png, [1, 2, 3, 4]));
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapSource image)
    {
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
