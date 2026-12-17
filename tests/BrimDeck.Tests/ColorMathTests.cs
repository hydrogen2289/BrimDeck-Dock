using BrimDeck.Core;

internal static class ColorMathTests
{
    internal static void Run(Action<string, bool> check)
    {
        bool roundTrip = true;
        foreach (var preset in AppPresets.Palette)
        {
            var c = Convert.FromHexString(preset[1..]);
            var hsv = ColorMath.ToHsv(c[0], c[1], c[2]); var back = ColorMath.FromHsv(hsv.H, hsv.S, hsv.V);
            roundTrip &= ColorMath.ToHex(back.R, back.G, back.B) == preset;
        }
        check("HSV wraps/clamps, zero saturation gives gray, and preset colors round-trip cleanly",
            ColorMath.FromHsv(360, 1, 1) == (255, 0, 0) && ColorMath.FromHsv(-120, 1, 1) == (0, 0, 255)
            && ColorMath.FromHsv(30, 2, -1) == (0, 0, 0) && ColorMath.FromHsv(200, 0, .5) == (128, 128, 128) && roundTrip);

        check("Hex input normalizes valid colors and rejects invalid ones",
            AppPresets.NormalizeColor("b9a8ff") == "#B9A8FF" && AppPresets.NormalizeColor(" #b9a8ff ") == "#B9A8FF"
            && AppPresets.NormalizeColor("b9a8f") == "" && AppPresets.NormalizeColor("zzzzzz") == "" && ColorMath.ToHex(1, 171, 255) == "#01ABFF");

        static byte[] Picture(params (int Count, byte R, byte G, byte B, byte A)[] parts)
        {
            var pixels = new List<byte>();
            foreach (var (count, r, g, b, a) in parts) for (int i = 0; i < count; i++) pixels.AddRange([b, g, r, a]);
            return [.. pixels];
        }
        check("Achromatic, transparent, empty or sparsely colored images have no dominant color",
            ColorMath.Dominant(Picture((256, 128, 128, 128, 255))) is null
            && ColorMath.Dominant(Picture((128, 255, 255, 255, 255), (128, 0, 0, 0, 255))) is null
            && ColorMath.Dominant(Picture((256, 255, 0, 0, 0))) is null && ColorMath.Dominant([]) is null
            && ColorMath.Dominant(Picture((250, 230, 230, 230, 255), (6, 255, 0, 0, 255))) is null);

        var avatar = ColorMath.Dominant(Picture((80, 255, 255, 255, 255), (120, 40, 110, 230, 255), (30, 230, 40, 40, 255), (26, 0, 0, 0, 255)));
        var split = ColorMath.Dominant(Picture((60, 30, 95, 230, 255), (60, 30, 75, 230, 255), (90, 230, 60, 40, 255), (46, 255, 255, 255, 255)));
        check("Dominant color picks the largest colored cluster, merges across hue-bin boundaries, and ignores low-alpha pixels",
            avatar == (40, 110, 230) && split is { } blue && blue.B > blue.R && blue.B > blue.G
            && ColorMath.Dominant(Picture((200, 230, 40, 40, 60), (56, 40, 110, 230, 255))) == (40, 110, 230));
    }
}
