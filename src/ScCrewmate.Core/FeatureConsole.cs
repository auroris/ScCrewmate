namespace ScCrewmate.Core;

/// <summary>
/// A text console that lists a role's features and toggles them with single key presses.
/// </summary>
public sealed class FeatureConsole(string title, FeatureSet features, TextWriter output, ManualSeatGate? turretSwitch = null)
{
    public const char TurretKey = 't';
    public const char KillKey = 'k';
    public const char QuitKey = 'q';

    private string? _notice;

    public void Render()
    {
        output.WriteLine(title);
        output.WriteLine();

        var width = Math.Max(features.Features.Max(f => f.Name.Length), "In turret (manual switch)".Length);

        if (turretSwitch is not null)
        {
            output.WriteLine($"  [T] {"In turret (manual switch)".PadRight(width)}  {(turretSwitch.InTurret ? "YES" : "no")}");
            output.WriteLine();
        }

        foreach (var feature in features.Features)
        {
            var status = !feature.Enabled ? "off"
                : features.IsActive(feature) ? "ON"
                : "on, waiting for turret";
            var planned = feature.Implemented ? "" : "  (planned)";
            var note = feature.Status is null ? "" : $"  - {feature.Status}";
            output.WriteLine($"  [{char.ToUpperInvariant(feature.Key)}] {feature.Name.PadRight(width)}  {status}{planned}{note}");
        }

        output.WriteLine();
        output.WriteLine("  [K] Turn everything off    [Q] Quit");

        if (_notice is not null)
        {
            output.WriteLine();
            output.WriteLine($"  {_notice}");
        }
    }

    /// <summary>Applies one key press. Returns false when the key asks to quit.</summary>
    public bool HandleKey(char key)
    {
        key = char.ToLowerInvariant(key);
        _notice = null;

        if (key == QuitKey)
        {
            features.DisableAll();
            return false;
        }

        if (key == KillKey)
        {
            features.DisableAll();
            _notice = "Every feature is off.";
        }
        else if (key == TurretKey && turretSwitch is not null)
        {
            turretSwitch.Toggle();
        }
        else if (features.Find(key) is { } feature)
        {
            features.Toggle(feature);
        }
        else
        {
            _notice = $"'{key}' is not assigned.";
        }

        return true;
    }

    /// <summary>
    /// Runs the console on the process's standard streams until the user quits. Piped input
    /// is read one character per key, and the end of the input quits. Cancelling
    /// <paramref name="stop"/> quits an interactive console within one poll.
    /// </summary>
    public void RunOnSystemConsole(CancellationToken stop = default)
    {
        if (Console.IsInputRedirected)
        {
            do
            {
                Render();
            }
            while (HandleKey(ReadPipedKey()));

            return;
        }

        // Features change their status from other threads, so redraw when one does.
        var redraw = 1;
        features.StatusChanged += () => Interlocked.Exchange(ref redraw, 1);
        features.ActiveChanged += (_, _) => Interlocked.Exchange(ref redraw, 1);

        while (!stop.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref redraw, 0) == 1)
            {
                if (!Console.IsOutputRedirected)
                {
                    Console.Clear();
                }

                Render();
            }

            if (!Console.KeyAvailable)
            {
                Thread.Sleep(50);
                continue;
            }

            if (!HandleKey(Console.ReadKey(intercept: true).KeyChar))
            {
                return;
            }

            Interlocked.Exchange(ref redraw, 1);
        }
    }

    private static char ReadPipedKey()
    {
        int next;
        do
        {
            next = Console.Read();
        }
        while (next is '\r' or '\n' or ' ');

        return next < 0 ? QuitKey : (char)next;
    }
}
