using ScCrewmate.Agent;
using ScCrewmate.Core;
using ScCrewmate.Windows;

// The agent runs on the alt PC, beside the game client that sits in the turret.
var bindMode = args.Contains("--bind");
var trackingMode = args.Contains("--debug") ? TrackingMode.Debug : TrackingMode.Production;
var recordRaw = args.Contains("--record-raw");
var options = new CommandLine([.. args.Where(arg => arg is not ("--bind" or "--debug" or "--record-raw"))]);
var gameWindow = WindowMatcher.Parse(options.Get("game-window", "Star Citizen"));
if (options.Get("controls", "vjoy").ToLowerInvariant() != "vjoy")
{
    Console.Error.WriteLine("Local walking and turret controls require vJoy. Use --controls vjoy or omit the option.");
    return 1;
}
TargetMarkerColor? targetColor = null;
switch (options.Get("target-color", "red").ToLowerInvariant())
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

VJoyDevice joystick;
try { joystick = new VJoyDevice((uint)options.Get("vjoy-device", 1)); }
catch (InvalidOperationException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
using var joystickLifetime = joystick;
if (bindMode)
{
    await RunBindingHelperAsync(new BindingHelper(joystick, Console.Out));
    return 0;
}

var foreground = new ForegroundWindow();
bool GameFocused() => gameWindow.Matches(foreground.Title);
using var capture = new TurretCapture(gameWindow, targetColor, neuralDetector, detectionMode);
using var hook = new KeyboardHook(monitorControlActivity: true);
var chat = new ChatTracker(foreground, gameWindow);
hook.KeyChanged += chat.OnKey;
var turretKeys = new TurretKeyboardControls(new SendInputKeyboard(), hook.ReadControlActivity,
    () => GameFocused() && !chat.IsOpenInForeground);
var gunner = new TurretGunner(joystick, capture.Read, GameFocused, trackingMode, turretKeys);
var local = new LocalAgentControls(joystick, gunner, GameFocused);
hook.KeyChanged += local.OnKey;
hook.HandlerFailed += error => Console.Error.WriteLine($"Local controls: {error.Message}");

var title = $"ScCrewmate agent (alt PC), local vJoy controls{Environment.NewLine}Game keys: Up Arrow toggles walking, Left Arrow toggles the gunner.";
title += $"{Environment.NewLine}Detector: {detectorSummary}";
if (targetColor.HasValue) title += $"{Environment.NewLine}Selected marker color: {targetColor}";
var logFolder = RunLogFolder();
var logPath = Path.Combine(logFolder, $"turret-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}Z-{trackingMode.ToString().ToLowerInvariant()}.csv");
title += $"{Environment.NewLine}Turret log: {logPath}";
using var shutdown = new CancellationTokenSource();
ConsoleCancelEventHandler stopOnInterrupt = (_, _) => local.Stop();
Console.CancelKeyPress += stopOnInterrupt;
var polling = Task.Run(() => ReadTurretAsync(gunner, shutdown.Token));
try
{
    new FeatureConsole(title, local.Features, Console.Out, local.Seat).RunOnSystemConsole();
}
finally
{
    hook.KeyChanged -= local.OnKey;
    Console.CancelKeyPress -= stopOnInterrupt;
    shutdown.Cancel();
    try { local.Stop(); }
    finally { await polling; }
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
    await using var screenshots = new TrackingLossScreenshots(Path.ChangeExtension(logPath, null), detectorSummary, recordRaw);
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
            try
            {
                local.Tick();
                sample = controller.Update();
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                local.Features.SetStatus(local.Track, error.Message);
                local.Features.SetStatus(local.Fire, error.Message);
                continue;
            }
            // The controller skips Read when the modes are off or the game loses focus.
            if (sample.Sight.CapturedAt is null &&
                (!(local.Features.IsActive(local.Track) || local.Features.IsActive(local.Fire)) ||
                 !GameFocused()))
                capture.Stop();
            try
            {
                if (log is not null)
                    await screenshots.RecordAsync(log.Record(sample), sample, capture);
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
            local.Features.SetStatus(local.Track, local.Features.IsActive(local.Track) ? (paused ? "paused" : tracking) : null);
            local.Features.SetStatus(local.Fire, local.Features.IsActive(local.Fire)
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
