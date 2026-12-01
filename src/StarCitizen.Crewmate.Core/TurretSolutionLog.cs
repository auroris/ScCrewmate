using System.Diagnostics;
using System.Globalization;

namespace StarCitizen.Crewmate.Core;

/// <summary>Records the firing-solution ring and the visible position brackets independently.</summary>
public sealed class TurretSolutionLog(TextWriter output)
{
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private long? _lastCapture;
    private long _frame;
    private bool _lastFiring;
    private bool? _previousGreen, _previousBrackets;

    public long? Record(TurretSample sample)
    {
        var sight = sample.Sight;
        bool fireChanged = sample.Firing != _lastFiring;
        if (sight.CapturedAt is null && _lastCapture is null && !fireChanged) return null;
        if (_frame == 0)
            output.WriteLine("frame,elapsed_ms,utc,frame_gap_ms,ring,solution_event,brackets_visible,bracket_event,cue,sight_x_px,sight_y_px,target_dx_px,target_dy_px,aim_dx_px,aim_dy_px,stick_x,stick_y,firing,continued_box,steering,marker_color,panel_confirmed_box,temporal_box");

        long? frame = sight.CapturedAt.HasValue ? ++_frame : null;
        var elapsed = Stopwatch.GetElapsedTime(_startedAt, sight.CapturedAt ?? Stopwatch.GetTimestamp());
        double? gap = _lastCapture is { } last && sight.CapturedAt is { } now
            ? Stopwatch.GetElapsedTime(last, now).TotalMilliseconds : null;
        bool? green = sight.Ring == AimRing.Unseen ? null : sight.GreenRing;
        bool? brackets = frame.HasValue ? sight.Cue == TargetCue.Brackets : null;
        string solutionEvent = Transition(_previousGreen, green), bracketEvent = Transition(_previousBrackets, brackets);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{frame},{elapsed.TotalMilliseconds:F3},{_startedUtc + elapsed:yyyy-MM-ddTHH:mm:ss.ffffffZ},{gap:F3}," +
            $"{sight.Ring},{solutionEvent},{brackets},{bracketEvent},{sight.Cue},{sight.SightOffset?.X},{sight.SightOffset?.Y}," +
            $"{sight.TargetOffset?.X},{sight.TargetOffset?.Y},{sight.AimOffset?.X},{sight.AimOffset?.Y}," +
            $"{sample.StickX:F4},{sample.StickY:F4},{sample.Firing},{sight.MatchedPreviousBox},{sample.Steering},{sight.MarkerColor},{sight.PanelConfirmedBox},{sight.TemporalBox}"));
        if (solutionEvent.Length != 0 || bracketEvent.Length != 0 || fireChanged) output.Flush();
        _lastFiring = sample.Firing;
        (_lastCapture, _previousGreen, _previousBrackets) = (sight.CapturedAt, green, brackets);
        return frame;
    }

    // At startup or after a gap, the first visible frame cannot tell us when the ring changed.
    private static string Transition(bool? previous, bool? current) => (previous, current) switch
    {
        (false, true) => "gained",
        (true, false) => "lost",
        (null, true) => "initial_on",
        (null, false) => "initial_off",
        (true or false, null) => "gap",
        _ => "",
    };
}
