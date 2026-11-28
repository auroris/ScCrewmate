using System.Net.Sockets;
using ScCrewmate.Agent;
using ScCrewmate.Core;
using ScCrewmate.Windows;

// The agent runs on the alt PC, beside the game client that sits in the turret.
var bindMode = args.Contains("--bind");
var trackingMode = args.Contains("--debug") ? TrackingMode.Debug : TrackingMode.Production;
var options = new CommandLine([.. args.Where(arg => arg is not ("--bind" or "--debug"))]);
var gameWindow = WindowMatcher.Parse(options.Get("game-window", "Star Citizen"));
var port = options.Get("port", MirrorProtocol.DefaultPort);
var controls = options.Get("controls", bindMode ? "vjoy" : "keyboard").ToLowerInvariant();
TargetMarkerColor? targetColor = null;
switch (options.Get("target-color", "auto").ToLowerInvariant())
{
    case "red": targetColor = TargetMarkerColor.Red; break;
    case "white": targetColor = TargetMarkerColor.White; break;
    case "auto": break;
    default:
        Console.Error.WriteLine("--target-color takes auto, red or white.");
        return 1;
}

var detectorOption = options.Get("detector", "auto").ToLowerInvariant();
HudDetectionMode detectionMode;
bool requireModel;
switch (detectorOption)
{
    case "auto":
        detectionMode = HudDetectionMode.Hybrid;
        requireModel = false;
        break;
    case "hybrid":
        detectionMode = HudDetectionMode.Hybrid;
        requireModel = true;
        break;
    case "yolo":
        detectionMode = HudDetectionMode.YoloOnly;
        requireModel = true;
        break;
    case "rules":
        detectionMode = HudDetectionMode.RulesOnly;
        requireModel = false;
        break;
    default:
        Console.Error.WriteLine("--detector takes auto, hybrid, yolo or rules.");
        return 1;
}

string? requestedModel = options.Get("model");
OnnxYoloHudDetector? neuralDetector = null;
string detectorSummary = "rules";
if (!bindMode && detectionMode != HudDetectionMode.RulesOnly)
{
    string? modelPath = string.IsNullOrWhiteSpace(requestedModel)
        ? OnnxYoloHudDetector.FindDefaultModelPath()
        : requestedModel;
    if (modelPath is null || !File.Exists(modelPath))
    {
        if (requireModel || !string.IsNullOrWhiteSpace(requestedModel))
        {
            Console.Error.WriteLine($"YOLO ONNX model not found ({modelPath ?? OnnxYoloHudDetector.DefaultModelFileName}). Pass --model <path> or --detector rules.");
            return 1;
        }
        detectionMode = HudDetectionMode.RulesOnly;
        detectorSummary = "rules (YOLO model not found)";
    }
    else
    {
        try
        {
            Console.WriteLine($"Loading YOLO11n 512px detector ({Path.GetFileName(modelPath)})...");
            neuralDetector = new OnnxYoloHudDetector(modelPath);
            detectorSummary = $"{(detectionMode == HudDetectionMode.YoloOnly ? "yolo" : "hybrid")} (YOLO11n 512px, {neuralDetector.ProviderName})";
        }
        catch (Exception error)
        {
            if (requireModel)
            {
                Console.Error.WriteLine($"Failed to load YOLO ONNX model '{modelPath}': {error.Message}");
                return 1;
            }
            Console.Error.WriteLine($"Warning: failed to load YOLO model ({error.Message}); falling back to rules.");
            detectionMode = HudDetectionMode.RulesOnly;
            detectorSummary = "rules (YOLO load failed)";
        }
    }
}
using var neuralDetectorLifetime = neuralDetector;

VJoyDevice? joystick = null;
ITargetingOutput targeting;
switch (controls)
{
    case "keyboard":
        targeting = new KeyboardTargeting(new SendInputKeyboard());
        break;
    case "vjoy":
        try
        {
            joystick = new VJoyDevice((uint)options.Get("vjoy-device", 1));
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        targeting = new JoystickTargeting(joystick);
        break;
    default:
        Console.Error.WriteLine($"--controls takes 'keyboard' or 'vjoy', not '{controls}'.");
        return 1;
}

using var joystickLifetime = joystick;

if (bindMode)
{
    if (joystick is null)
    {
        Console.Error.WriteLine("--bind works with --controls vjoy.");
        return 1;
    }

    await RunBindingHelperAsync(new BindingHelper(joystick, Console.Out));
    return 0;
}

var turret = new ManualSeatGate();
var autoFire = new Feature("auto-fire", '1', "Fire while the auto-aim ring is green", requiresTurret: true, implemented: true);
var track = new Feature("track", '2', "Follow the selected target", requiresTurret: true, implemented: true);
var keyMirror = new Feature("key-mirror", '4', "Repeat 5, T and Alt+T from the main PC", requiresTurret: true, implemented: true);
var attention = new Feature("attention", '6', "Attention button engages or stops the turret", requiresTurret: true, implemented: true);
var features = new FeatureSet(
[
    autoFire,
    track,
    new Feature("recenter", '3', "Hold C to recenter when there is no target", requiresTurret: true),
    keyMirror,
    new Feature("position", '5', "Read position from the screen"),
    attention,
], turret);

var foreground = new ForegroundWindow();
var receiver = new KeyMirrorReceiver(targeting, foreground, gameWindow);

using var capture = new TurretCapture(gameWindow, targetColor, neuralDetector, detectionMode);
var gunner = joystick is null ? null : new TurretGunner(joystick, capture.Read, () => gameWindow.Matches(foreground.Title), trackingMode);
if (gunner is null)
{
    features.SetStatus(autoFire, "needs --controls vjoy");
    features.SetStatus(track, "needs --controls vjoy");
    features.SetStatus(attention, "needs --controls vjoy");
}

features.ActiveChanged += (feature, active) =>
{
    if (feature == keyMirror)
    {
        receiver.Active = active;
    }
    else if (feature == track || feature == autoFire || feature == attention)
    {
        try { gunner?.SetModes(features.IsActive(track), features.IsActive(autoFire), features.IsActive(attention)); }
        catch (InvalidOperationException error) { features.SetStatus(feature, error.Message); }
    }
};

var pressed = 0;
var skipped = 0;
MirrorListener? listener = null;
try
{
    listener = new MirrorListener(port);
    listener.Received += command =>
    {
        if (command == RemoteCommand.Attention)
        {
            OnAttention();
        }
        else
        {
            _ = PressAsync(command);
        }
    };
    listener.Start();
    features.SetStatus(keyMirror, $"listening on UDP port {listener.Port}");
}
catch (SocketException error)
{
    features.SetStatus(keyMirror, $"cannot listen on UDP port {port}: {error.Message}");
}

var title = $"ScCrewmate agent (alt PC), controls: {(joystick is null ? "keyboard" : "vJoy")}";
title += $"{Environment.NewLine}Detector: {detectorSummary}";
if (targetColor.HasValue) title += $"{Environment.NewLine}Selected marker color: {targetColor}";
var logFolder = RunLogFolder();
var logPath = Path.Combine(logFolder, $"turret-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}Z-{trackingMode.ToString().ToLowerInvariant()}.csv");
if (gunner is not null) title += $"{Environment.NewLine}Turret log: {logPath}";
using var shutdown = new CancellationTokenSource();
var polling = gunner is null ? Task.CompletedTask : Task.Run(() => ReadTurretAsync(gunner, shutdown.Token));
try
{
    new FeatureConsole(title, features, Console.Out, turret).RunOnSystemConsole();
}
finally
{
    listener?.Dispose();
    shutdown.Cancel();
    try { await polling; }
    finally { gunner?.SetModes(false, false, false); }
}
return 0;

static string RunLogFolder()
{
    foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
    {
        for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "ScCrewmate.slnx")))
                return Path.Combine(folder.FullName, "captures", "runs");
        }
    }
    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScCrewmate", "logs");
}

async Task ReadTurretAsync(TurretGunner controller, CancellationToken stop)
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
    await using var screenshots = new TrackingLossScreenshots(Path.ChangeExtension(logPath, null));
    StreamWriter? logFile = null;
    TurretSolutionLog? log = null;
    try
    {
        try
        {
            Directory.CreateDirectory(logFolder);
            logFile = File.CreateText(logPath);
            log = new TurretSolutionLog(logFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Cannot open turret log {logPath}: {error.Message}");
        }
        while (await timer.WaitForNextTickAsync(stop))
        {
            TurretSample sample;
            try { sample = controller.Update(); }
            catch (InvalidOperationException error)
            {
                features.SetStatus(track, error.Message);
                features.SetStatus(autoFire, error.Message);
                continue;
            }
            // The controller skips Read when the modes are off or the game loses focus.
            if (sample.Sight.CapturedAt is null &&
                (!(features.IsActive(track) || features.IsActive(autoFire) || features.IsActive(attention)) ||
                 !gameWindow.Matches(foreground.Title)))
                capture.Stop();
            try
            {
                if (log is not null)
                    await screenshots.RecordAsync(log.Record(sample), sample.Sight.Cue, capture);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot write turret log {logPath}: {error.Message}");
                log = null;
            }
            var (cue, firing, paused) = controller.Status;
            var neuralTag = sample.Sight.NeuralDetection ? " [YOLO]" : "";
            var tracking = cue switch
            {
                TargetCue.DirectionArrow => $"following arrow{neuralTag}",
                TargetCue.Brackets => $"tracking brackets{neuralTag}",
                TargetCue.LockReticle => "tracking green lock",
                TargetCue.Predicted => "following nameplate prediction",
                _ => sample.Steering switch
                {
                    SteeringState.HoldingTurn => "holding last turn",
                    SteeringState.Decaying => "easing to neutral",
                    _ => "waiting for selected target",
                },
            };
            features.SetStatus(track, features.IsActive(track) ? (paused ? "paused" : tracking) : null);
            features.SetStatus(autoFire, features.IsActive(autoFire)
                ? (paused ? "paused" : firing ? "FIRING" : "holding fire") : null);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    finally
    {
        try { controller.SetModes(false, false, false); }
        finally { logFile?.Dispose(); }
    }
}

void OnAttention()
{
    if (gunner is null)
    {
        return;
    }

    try
    {
        var note = gunner.Attention() switch
        {
            AttentionResult.Engaged => "engaged, firing requires green ring",
            AttentionResult.Stopped => "paused",
            AttentionResult.NoTarget => "pressed, no target",
            AttentionResult.GameNotFocused => "pressed, game window not focused",
            _ => "pressed while off",
        };
        features.SetStatus(attention, note);
    }
    catch (Exception error)
    {
        features.SetStatus(attention, $"failed: {error.Message}");
    }
}

async Task PressAsync(RemoteCommand command)
{
    try
    {
        if (await receiver.HandleAsync(command))
        {
            Interlocked.Increment(ref pressed);
        }
        else
        {
            Interlocked.Increment(ref skipped);
        }

        features.SetStatus(keyMirror, $"pressed {pressed}, skipped {skipped}, last {MirrorProtocol.Name(command)}");
    }
    catch (Exception error)
    {
        features.SetStatus(keyMirror, $"failed: {error.Message}");
    }
}

static async Task RunBindingHelperAsync(BindingHelper helper)
{
    while (true)
    {
        Console.WriteLine();
        Console.WriteLine("Bind the virtual joystick in Star Citizen");
        Console.WriteLine();
        helper.List();
        Console.WriteLine();
        Console.WriteLine("  Type a number, then select that binding in the game before the countdown ends.");
        Console.WriteLine("  [Q] Quit");

        var key = Console.IsInputRedirected ? (char)Math.Max(Console.Read(), 0) : Console.ReadKey(intercept: true).KeyChar;
        if (key is 'q' or 'Q' or '\0')
        {
            return;
        }

        var index = key - '1';
        if (index >= 0 && index < ControlMap.All.Count)
        {
            await helper.PulseAsync(ControlMap.All[index]);
        }
    }
}
