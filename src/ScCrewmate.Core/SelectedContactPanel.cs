namespace ScCrewmate.Core;

/// <summary>Identifies the FACTION and VELOCITY labels on the selected-contact display.</summary>
internal static class SelectedContactPanel
{
    // Each sample compares a letter stroke to a nearby gap on the same scanline.
    // The two observed panel styles use different fonts and align the labels differently.
    private readonly record struct Stroke(int X, int Y, int Gap);
    private readonly record struct Word(int FromRight, int Y, Stroke[] Strokes);
    private static readonly (Word Faction, Word Velocity)[] Styles =
    [
        (new(313, 276, [new(0,3,2), new(8,6,-2), new(10,1,-2), new(16,1,-2), new(24,0,-2),
            new(25,0,-3), new(34,0,-2), new(35,-1,-3), new(43,0,-2), new(48,2,2)]),
         new(313, 298, [new(0,2,3), new(8,5,-2), new(11,1,3), new(16,8,-2), new(22,1,-3),
            new(27,6,-2), new(35,7,2), new(43,-1,-3), new(44,3,-2), new(53,0,2)])),
        (new(267, 223, [new(2,2,-3), new(10,7,-2), new(12,1,2), new(23,9,3), new(29,0,-3),
            new(31,8,-2), new(37,0,-2), new(47,7,2), new(53,-1,3), new(58,2,3)]),
         new(291, 244, [new(0,1,-3), new(10,9,-2), new(15,1,2), new(23,8,2), new(28,8,-3),
            new(37,6,-3), new(42,-1,3), new(47,6,2), new(53,6,-2), new(63,1,3)])),
    ];

    // Center-aligned cyan turret HUD style where mission/party widgets shift FACTION and VELOCITY
    // vertically (Y ~= 200..500) and each line centers independently on its value text.
    private static readonly Stroke[] CyanFactionStrokes =
    [
        new(1, 5, -3), new(6, 7, -2), new(10, 4, -2), new(14, 9, -2), new(17, 8, 2), new(21, 2, -2),
        new(25, 8, -3), new(30, 0, -3), new(33, 2, -3), new(36, 7, -2), new(39, 5, 3), new(49, 5, -2),
    ];
    private static readonly Stroke[] CyanVelocityStrokes =
    [
        new(1, 5, -2), new(5, 3, -3), new(8, 3, -2), new(14, 2, -2), new(19, 2, 2), new(24, 2, -3),
        new(27, 5, 3), new(33, 2, -2), new(38, 7, 3), new(43, 2, 3), new(46, 0, 3), new(51, 7, 2),
    ];

    public static bool Visible(ReadOnlySpan<int> frame, int width, int height)
    {
        if (height != 1080) return false; // Game captures are normalized to this height.
        foreach (var (faction, velocity) in Styles)
        for (int dy = -14; dy <= 14; dy++)
        for (int dx = -22; dx <= 22; dx++)
        {
            if (Matches(faction, frame, width, dx, dy) && Matches(velocity, frame, width, dx, dy)) return true;
        }
        return MatchesCyanCenteredPanel(frame, width, height);
    }

    private static bool MatchesCyanCenteredPanel(ReadOnlySpan<int> frame, int width, int height)
    {
        int minX = Math.Max(4, width - 310);
        int maxX = width - 155;
        if (maxX <= minX || maxX + 55 >= width || height < 550) return false;

        for (int fy = 190; fy <= 510; fy++)
        for (int fx = minX; fx <= maxX; fx++)
        {
            if (!MatchesCyanWord(CyanFactionStrokes, frame, width, fx, fy)) continue;
            int vxMin = Math.Max(minX, fx - 50);
            int vxMax = Math.Min(maxX, fx + 50);
            for (int vy = fy + 18; vy <= fy + 26; vy++)
            for (int vx = vxMin; vx <= vxMax; vx++)
            {
                if (MatchesCyanWord(CyanVelocityStrokes, frame, width, vx, vy)) return true;
            }
        }
        return false;
    }

    private static bool MatchesCyanWord(Stroke[] strokes, ReadOnlySpan<int> frame, int width, int originX, int originY)
    {
        int misses = 0;
        foreach (var stroke in strokes)
        {
            int i = (originY + stroke.Y) * width + originX + stroke.X;
            int pixel = frame[i];
            int b = pixel & 255;
            int r = (pixel >> 16) & 255;
            int gapB = frame[i + stroke.Gap] & 255;
            if ((b < 85 || b < gapB + 18 || b < r + 18) && ++misses > 3) return false;
        }
        return true;
    }

    private static bool Matches(Word word, ReadOnlySpan<int> frame, int width, int dx, int dy)
    {
        int origin = (word.Y + dy) * width + width - word.FromRight + dx, misses = 0;
        foreach (var stroke in word.Strokes)
        {
            int i = origin + stroke.Y * width + stroke.X;
            int ink = frame[i] & 255, gap = frame[i + stroke.Gap] & 255;
            if ((ink < 82 || ink < gap + 18) && ++misses > 2) return false;
        }
        return true;
    }
}
