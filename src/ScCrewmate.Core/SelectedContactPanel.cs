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

    public static bool Visible(ReadOnlySpan<int> frame, int width, int height)
    {
        if (height != 1080) return false; // Game captures are normalized to this height.
        foreach (var (faction, velocity) in Styles)
        for (int dy = -14; dy <= 14; dy++)
        for (int dx = -22; dx <= 22; dx++)
        {
            if (Matches(faction, frame, width, dx, dy) && Matches(velocity, frame, width, dx, dy)) return true;
        }
        return false;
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
