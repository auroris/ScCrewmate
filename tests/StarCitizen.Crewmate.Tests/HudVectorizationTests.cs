using System.Runtime.InteropServices;
using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

/// <summary>
/// The vectorized HUD passes must return exactly what their scalar paths return, on the HUD fixtures and on noise
/// dense enough to pass every early contrast test.
/// </summary>
public class HudVectorizationTests
{
    private const int Size = TurretHud.Size;
    // The full sight travel: centres 70..442 of the 512 px window.
    private const int Low = 70, High = 442;

    private static readonly (int MinX, int MaxX, int MinY, int MaxY)[] Windows =
    [
        (Low, High, Low, High),
        (228, 284, 228, 284),
        (Low + 1, Low + 41, High - 33, High),
        (300, 301, 200, 260),
    ];

    public static TheoryData<string> Images()
    {
        var data = new TheoryData<string>();
        var dir = FixtureDirectory();
        if (Directory.Exists(dir))
        {
            foreach (var path in Directory.EnumerateFiles(dir, "*.bmp").Order())
                data.Add(Path.GetFileNameWithoutExtension(path));
            if (File.Exists(Path.Combine(dir, "green-close.bmp"))) data.Add("noisy:green-close");
        }
        data.Add("noise:all");
        data.Add("noise:sparse");
        data.Add("blank");
        return data;
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void UprightSightSearchMatchesScalar(string image)
    {
        var pixels = Window(image);
        var maps = new TurretHud.SightContrastMaps();
        maps.Build(pixels);
        foreach (var (minX, maxX, minY, maxY) in Windows)
        foreach (bool expanded in new[] { false, true })
        foreach (int bars in new[] { 4, 3 })
        {
            if (minX != Low && !image.StartsWith("noise")) continue;
            Assert.Equal(TurretHud.FindSightBox(pixels, minX, maxX, minY, maxY, expanded, bars),
                TurretHud.FindSightBoxFast(pixels, maps, minX, maxX, minY, maxY, expanded, bars));
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void ArcSightSearchMatchesScalar(string image)
    {
        var pixels = Window(image);
        var maps = new TurretHud.SightContrastMaps();
        maps.Build(pixels);
        foreach (var (minX, maxX, minY, maxY) in Windows)
        foreach (int radius in new[] { 47, 50, 53 })
        foreach (bool tracked in new[] { false, true })
        {
            if (minX != Low && !image.StartsWith("noise")) continue;
            Assert.Equal(TurretHud.FindArcSightBox(pixels, minX, maxX, minY, maxY, radius, tracked),
                TurretHud.FindArcSightBoxFast(pixels, maps, minX, maxX, minY, maxY, radius, tracked));
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void RolledSightSearchMatchesScalar(string image)
    {
        var pixels = Window(image);
        foreach (var (minX, maxX, minY, maxY) in Windows)
        foreach (bool expanded in new[] { false, true })
        foreach (int arms in new[] { 4, 3 })
        {
            if (minX != Low && !image.StartsWith("noise")) continue;
            Assert.Equal(TurretHud.FindRolledSightBox(pixels, minX, maxX, minY, maxY, 2, expanded, arms, vectorize: false),
                TurretHud.FindRolledSightBox(pixels, minX, maxX, minY, maxY, 2, expanded, arms));
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void MarkerMaskMatchesScalar(string image)
    {
        var pixels = Window(image);
        foreach (var color in new[] { TargetMarkerColor.Red, TargetMarkerColor.White })
        {
            var scalar = new byte[pixels.Length];
            var vector = new byte[pixels.Length];
            int scalarInk = TurretHud.FillMarkerMask(pixels, color, scalar, vectorize: false);
            Assert.Equal(scalarInk, TurretHud.FillMarkerMask(pixels, color, vector));
            Assert.Equal(scalar, vector);
        }
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void CellCountsMatchScalar(string image)
    {
        // An odd width leaves a scalar tail on every row.
        foreach (var (width, height) in new[] { (1920, 1080), (1925, 1083) })
        {
            var frame = Canvas(image, width, height);
            int stride = (width + 3) / 4 + 2, length = stride * ((height + 3) / 4 + 2);
            int[] red = new int[length], white = new int[length], fastRed = new int[length], fastWhite = new int[length];
            ShipTargetBox.CountCells(frame, width, height, stride, red, white, vectorize: false);
            ShipTargetBox.CountCells(frame, width, height, stride, fastRed, fastWhite);
            Assert.Equal(red, fastRed);
            Assert.Equal(white, fastWhite);
        }
    }

    private static int[] Window(string image) => Canvas(image, Size, Size);

    private static int[] Canvas(string image, int width, int height)
    {
        var pixels = new int[width * height];
        if (image == "blank") return pixels;
        if (image.StartsWith("noise:"))
        {
            var random = new Random(image.Length * 7919 + width);
            bool sparse = image.EndsWith("sparse");
            for (int i = 0; i < pixels.Length; i++)
                if (!sparse || random.Next(8) == 0) pixels[i] = random.Next(0, 1 << 24) | unchecked((int)0xFF000000);
            return pixels;
        }
        bool noisy = image.StartsWith("noisy:");
        Draw(noisy ? image["noisy:".Length..] : image, pixels, width, height);
        if (noisy)
        {
            var random = new Random(17);
            for (int i = 0; i < pixels.Length; i += 1 + random.Next(4)) pixels[i] = random.Next(0, 1 << 24);
        }
        return pixels;
    }

    // Centres an uncompressed 32-bit BMP fixture on the canvas, cropping whatever does not fit.
    private static void Draw(string name, int[] canvas, int width, int height)
    {
        var bytes = File.ReadAllBytes(Path.Combine(FixtureDirectory(), name + ".bmp"));
        int cropWidth = BitConverter.ToInt32(bytes, 18), cropHeight = BitConverter.ToInt32(bytes, 22);
        var source = MemoryMarshal.Cast<byte, int>(bytes.AsSpan(54, cropWidth * cropHeight * 4));
        int left = (width - cropWidth) / 2, top = (height - cropHeight) / 2;
        for (int row = 0; row < cropHeight; row++)
        {
            int y = top + cropHeight - 1 - row; // Bottom-up rows.
            if (y < 0 || y >= height) continue;
            for (int col = 0; col < cropWidth; col++)
            {
                int x = left + col;
                if (x >= 0 && x < width) canvas[y * width + x] = source[row * cropWidth + col];
            }
        }
    }

    private static string FixtureDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "StarCitizen.Crewmate.slnx")))
                return Path.Combine(dir.FullName, "captures", "fixtures");
        throw new DirectoryNotFoundException("Run the HUD tests in a StarCitizen.Crewmate checkout with its captures/fixtures archive.");
    }
}
