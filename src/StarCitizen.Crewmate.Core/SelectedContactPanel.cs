namespace StarCitizen.Crewmate.Core;

internal enum ContactPanelState { Unknown, Selected, NoTarget }

/// <summary>
/// Identifies the selected-contact readout (FACTION / VELOCITY) across ship turret HUD styles
/// as well as the explicit "NO TARGET" state when a target is destroyed or deselected.
/// </summary>
internal static class SelectedContactPanel
{
    private const int StyleNone = 0;
    private const int StyleCyanNarrow = 1;
    private const int StyleBoldWide = 2;
    private const int StyleNoTarget = 3;

    internal struct Anchor
    {
        public int Style;
        public int X;
        public int Y;
    }

    // Each sample compares a letter stroke to a nearby gap on the same scanline.
    // The two legacy panel styles use fixed relative offsets between FACTION and VELOCITY.
    private readonly record struct Stroke(int X, int Y, int Gap);
    private readonly record struct Word(int FromRight, int Y, Stroke[] Strokes);
    private static readonly (Word Faction, Word Velocity)[] LegacyStyles =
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

    // Style A (Drake / RSI turrets): narrow cyan FACTION > / VELOCITY >, independently centered on each line's value.
    private static readonly Stroke[] CyanNarrowFactionStrokes =
    [
        new(1, 5, -3), new(6, 7, -2), new(10, 4, -2), new(14, 9, -2), new(17, 8, 2), new(21, 2, -2),
        new(25, 8, -3), new(30, 0, -3), new(33, 2, -3), new(36, 7, -2), new(39, 5, 3), new(49, 5, -2),
    ];
    private static readonly Stroke[] CyanNarrowVelocityStrokes =
    [
        new(1, 5, -2), new(5, 3, -3), new(8, 3, -2), new(14, 2, -2), new(19, 2, 2), new(24, 2, -3),
        new(27, 5, 3), new(33, 2, -2), new(38, 7, 3), new(43, 2, 3), new(46, 0, 3), new(51, 7, 2),
    ];

    // Styles B & C (Anvil / Aegis / MISC turrets): bold wide tilted FACTION ▸ / VELOCITY ▸ in cyan or white,
    // independently centered on each line's value text. Checking blue-channel contrast matches both cyan and white
    // while rejecting orange gun barrels and asteroids passing behind the panel.
    private static readonly Stroke[] BoldWideFactionStrokes =
    [
        new(0, 5, -2), new(5, 3, 3), new(8, 11, -2), new(11, 5, -3), new(14, 7, 2), new(19, 3, -3),
        new(30, 4, 3), new(36, 4, -2), new(42, 4, 2), new(51, 8, 3), new(53, 1, 3), new(59, 1, 2),
    ];
    private static readonly Stroke[] BoldWideVelocityStrokes =
    [
        new(0, 6, -2), new(2, 12, -2), new(5, 10, 2), new(7, 4, -3), new(18, 10, -2), new(26, 5, -2),
        new(33, 6, -3), new(37, 5, 2), new(47, 4, 2), new(60, 4, -3), new(63, 4, 3), new(65, 1, 2),
    ];

    // Explicit cyan "NO TARGET" indicator shown in the right contact panel after a target is destroyed or deselected.
    private static readonly Stroke[] NoTargetStrokes =
    [
        new(0, 5, -2), new(3, 7, 3), new(9, 5, 2), new(15, 7, 2), new(23, 5, 2), new(36, 6, 2),
        new(43, 12, -2), new(46, 5, -3), new(50, 10, 3), new(55, 6, -2), new(62, 10, 3), new(69, 3, -3),
        new(77, 2, 2), new(88, 7, 3), new(97, 4, -3), new(101, 1, 2),
    ];

    public static bool Visible(ReadOnlySpan<int> frame, int width, int height)
    {
        Anchor anchor = default;
        return Read(frame, width, height, ref anchor) == ContactPanelState.Selected;
    }

    public static ContactPanelState Read(ReadOnlySpan<int> frame, int width, int height, ref Anchor anchor)
    {
        if (height != 1080 || width < 400) return ContactPanelState.Unknown;

        // Fast path: probe a tight neighborhood around the last matched ship panel anchor first.
        if (anchor.Style == StyleCyanNarrow &&
            MatchesCenteredPanel(frame, width, height, CyanNarrowFactionStrokes, CyanNarrowVelocityStrokes,
                requireCyan: true, maxMisses: 3, dyMin: 18, dyMax: 26,
                Math.Max(4, anchor.X - 64), Math.Min(width - 150, anchor.X + 64),
                Math.Max(190, anchor.Y - 12), Math.Min(510, anchor.Y + 12), out int fx, out int fy))
        {
            anchor = new Anchor { Style = StyleCyanNarrow, X = fx, Y = fy };
            return ContactPanelState.Selected;
        }
        if (anchor.Style == StyleBoldWide &&
            MatchesCenteredPanel(frame, width, height, BoldWideFactionStrokes, BoldWideVelocityStrokes,
                requireCyan: false, maxMisses: 2, dyMin: 15, dyMax: 26,
                Math.Max(4, anchor.X - 64), Math.Min(width - 150, anchor.X + 64),
                Math.Max(190, anchor.Y - 12), Math.Min(510, anchor.Y + 12), out fx, out fy))
        {
            anchor = new Anchor { Style = StyleBoldWide, X = fx, Y = fy };
            return ContactPanelState.Selected;
        }
        if (anchor.Style == StyleNoTarget &&
            MatchesNoTarget(frame, width, height,
                Math.Max(4, anchor.X - 16), Math.Min(width - 110, anchor.X + 16),
                Math.Max(260, anchor.Y - 16), Math.Min(560, anchor.Y + 16), out int nx, out int ny))
        {
            anchor = new Anchor { Style = StyleNoTarget, X = nx, Y = ny };
            return ContactPanelState.NoTarget;
        }

        // Full scan across all ship contact-panel styles (selected contact always checked before NO TARGET).
        foreach (var (faction, velocity) in LegacyStyles)
        for (int dy = -14; dy <= 14; dy++)
        for (int dx = -22; dx <= 22; dx++)
        {
            if (MatchesLegacy(faction, frame, width, dx, dy) && MatchesLegacy(velocity, frame, width, dx, dy))
                return ContactPanelState.Selected;
        }

        int minX = Math.Max(4, width - 335);
        int maxX = Math.Min(width - 150, width - 70);
        if (MatchesCenteredPanel(frame, width, height, CyanNarrowFactionStrokes, CyanNarrowVelocityStrokes,
            requireCyan: true, maxMisses: 3, dyMin: 18, dyMax: 26, minX, maxX, 190, 510, out fx, out fy))
        {
            anchor = new Anchor { Style = StyleCyanNarrow, X = fx, Y = fy };
            return ContactPanelState.Selected;
        }
        if (MatchesCenteredPanel(frame, width, height, BoldWideFactionStrokes, BoldWideVelocityStrokes,
            requireCyan: false, maxMisses: 2, dyMin: 15, dyMax: 26, minX, maxX, 190, 510, out fx, out fy))
        {
            anchor = new Anchor { Style = StyleBoldWide, X = fx, Y = fy };
            return ContactPanelState.Selected;
        }

        int ntMinX = Math.Max(4, width - 360);
        int ntMaxX = Math.Min(width - 130, width - 110);
        if (MatchesNoTarget(frame, width, height, ntMinX, ntMaxX, 260, 560, out nx, out ny))
        {
            anchor = new Anchor { Style = StyleNoTarget, X = nx, Y = ny };
            return ContactPanelState.NoTarget;
        }

        return ContactPanelState.Unknown;
    }

    private static bool MatchesCenteredPanel(
        ReadOnlySpan<int> frame, int width, int height,
        Stroke[] factionStrokes, Stroke[] velocityStrokes,
        bool requireCyan, int maxMisses, int dyMin, int dyMax,
        int minX, int maxX, int minY, int maxY,
        out int foundX, out int foundY)
    {
        foundX = foundY = 0;
        if (maxX < minX || maxY < minY || maxX + 68 >= width || maxY + dyMax + 14 >= height) return false;
        int velMinX = Math.Max(4, width - 355);
        int velMaxX = Math.Min(width - 140, width - 70);

        for (int fy = minY; fy <= maxY; fy++)
        for (int fx = minX; fx <= maxX; fx++)
        {
            if (!MatchesWord(factionStrokes, frame, width, fx, fy, minBlue: requireCyan ? 85 : 82,
                minContrast: 18, minBlueOverRed: requireCyan ? 18 : 0, maxMisses))
                continue;
            int vxMin = Math.Max(velMinX, fx - 55);
            int vxMax = Math.Min(velMaxX, fx + 55);
            for (int vy = fy + dyMin; vy <= fy + dyMax; vy++)
            for (int vx = vxMin; vx <= vxMax; vx++)
            {
                if (MatchesWord(velocityStrokes, frame, width, vx, vy, minBlue: requireCyan ? 85 : 82,
                    minContrast: 18, minBlueOverRed: requireCyan ? 18 : 0, maxMisses))
                {
                    foundX = fx;
                    foundY = fy;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool MatchesNoTarget(ReadOnlySpan<int> frame, int width, int height,
        int minX, int maxX, int minY, int maxY, out int foundX, out int foundY)
    {
        foundX = foundY = 0;
        if (maxX < minX || maxY < minY || maxX + 105 >= width || maxY + 16 >= height) return false;
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            if (MatchesWord(NoTargetStrokes, frame, width, x, y, minBlue: 90, minContrast: 20, minBlueOverRed: 18, maxMisses: 3))
            {
                foundX = x;
                foundY = y;
                return true;
            }
        }
        return false;
    }

    private static bool MatchesWord(Stroke[] strokes, ReadOnlySpan<int> frame, int width, int originX, int originY,
        int minBlue, int minContrast, int minBlueOverRed, int maxMisses)
    {
        int misses = 0;
        foreach (var stroke in strokes)
        {
            int i = (originY + stroke.Y) * width + originX + stroke.X;
            int pixel = frame[i];
            int b = pixel & 255;
            int gapB = frame[i + stroke.Gap] & 255;
            bool bad = b < minBlue || b < gapB + minContrast;
            if (!bad && minBlueOverRed > 0)
            {
                int r = (pixel >> 16) & 255;
                bad = b < r + minBlueOverRed;
            }
            if (bad && ++misses > maxMisses) return false;
        }
        return true;
    }

    private static bool MatchesLegacy(Word word, ReadOnlySpan<int> frame, int width, int dx, int dy)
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
