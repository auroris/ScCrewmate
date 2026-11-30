namespace ScCrewmate.Core;

/// <summary>
/// A text console that lists a role's features and toggles them with single key presses.
/// </summary>
public sealed class FeatureConsole(string title, FeatureSet features, TextWriter output, ManualSeatGate? turretSwitch = null,
    ConsoleBindings? bindings = null)
{
    private readonly ConsoleBindings _keys = bindings ?? new();

    private string? _notice;
    private volatile string? _connectionStatus;
    private int _redraw = 1;

    public void ShowConnectionStatus(string status)
    {
        _connectionStatus = status;
        Interlocked.Exchange(ref _redraw, 1);
        if (Console.IsInputRedirected) output.WriteLine(status);
    }

    public void Render()
    {
        output.WriteLine(title);
        if (_connectionStatus is { } statusLine) output.WriteLine(statusLine);
        output.WriteLine();

        var width = Math.Max(features.Features.Max(f => f.Name.Length), "In turret (manual switch)".Length);

        if (turretSwitch is not null)
        {
            output.WriteLine($"  [{_keys.Seat}] {"In turret (manual switch)".PadRight(width)}  {(turretSwitch.InTurret ? "YES" : "no")}");
            output.WriteLine();
        }

        foreach (var feature in features.Features)
        {
            var status = !feature.Enabled ? "off"
                : features.IsActive(feature) ? "ON"
                : "on, waiting for turret";
            var planned = feature.Implemented ? "" : "  (planned)";
            var note = feature.Status is null ? "" : $"  - {feature.Status}";
            var shortcut = feature.Key is { } key ? $"[{char.ToUpperInvariant(key)}]" : "   ";
            output.WriteLine($"  {shortcut} {feature.Name.PadRight(width)}  {status}{planned}{note}");
        }

        output.WriteLine();
        output.WriteLine($"  [{_keys.Stop}] Turn everything off    [{_keys.Quit}] Quit");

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

        if (key == char.ToLowerInvariant(_keys.Quit))
        {
            features.DisableAll();
            return false;
        }

        if (key == char.ToLowerInvariant(_keys.Stop))
        {
            features.DisableAll();
            _notice = "Every feature is off.";
        }
        else if (key == char.ToLowerInvariant(_keys.Seat) && turretSwitch is not null)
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
    /// <paramref name="stop"/> also quits while the console is waiting for input.
    /// </summary>
    public void RunOnSystemConsole(CancellationToken stop = default, Func<ConsoleKeyInfo, bool>? handleKey = null)
    {
        handleKey ??= key => HandleKey(key.KeyChar);
        if (Console.IsInputRedirected)
        {
            RunOnPipedInput(Console.In, stop, key => handleKey(new ConsoleKeyInfo(key, 0, false, false, false)));
            return;
        }

        // Features change their status from other threads, so redraw when one does.
        features.StatusChanged += () => Interlocked.Exchange(ref _redraw, 1);
        features.ActiveChanged += (_, _) => Interlocked.Exchange(ref _redraw, 1);

        while (!stop.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref _redraw, 0) == 1)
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

            if (!handleKey(Console.ReadKey(intercept: true)))
            {
                return;
            }

            Interlocked.Exchange(ref _redraw, 1);
        }
    }

    internal void RunOnPipedInput(TextReader input, CancellationToken stop, Func<char, bool>? handleKey = null)
    {
        handleKey ??= HandleKey;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                Render();
                // An open pipe can block a synchronous read. Only read on the worker so
                // a key delivered after cancellation cannot toggle a feature.
                int key = Task.Run(ReadKey, stop).WaitAsync(stop).GetAwaiter().GetResult();
                if (stop.IsCancellationRequested || !handleKey(key < 0 ? _keys.Quit : (char)key)) return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        int ReadKey()
        {
            int key;
            do { key = input.Read(); } while (!stop.IsCancellationRequested && key is '\r' or '\n' or ' ');
            return key;
        }
    }
}
