using System.Runtime.InteropServices;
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
nint cachedGameHwnd = 0;
bool GameFocused() => gameWindow.Matches(foreground.Title);
bool GameWindowOpen()
{
    var hwnd = ForegroundWindow.FindWindow(gameWindow, cachedGameHwnd, excludeMinimized: false);
    if (hwnd != 0) cachedGameHwnd = hwnd;
    return hwnd != 0;
}
bool GameWindowVisible()
{
    var hwnd = ForegroundWindow.FindWindow(gameWindow, cachedGameHwnd, excludeMinimized: true);
    if (hwnd != 0) cachedGameHwnd = hwnd;
    return hwnd != 0;
}
using var capture = new TurretCapture(gameWindow, targetColor, neuralDetector, detectionMode);
using var hook = new KeyboardHook(monitorControlActivity: true);
// Moonlight can deliver the operator's keystrokes as injected input on the alt PC.
var chat = new ChatTracker(foreground, gameWindow, acceptInjectedKeys: true);
var keyboard = new SendInputKeyboard();
// Synthetic keyboard taps (5/C) only fire when Star Citizen has focus and chat is closed.
var turretKeys = new TurretKeyboardControls(keyboard, hook.ReadControlActivity,
    () => GameFocused() && !chat.IsOpenInForeground);
// vJoy turret steering/firing continues while Star Citizen is open and not minimized (even when tasked out).
var gunner = new TurretGunner(joystick, capture.Read, GameWindowVisible, trackingMode, turretKeys);
// Hotkeys require Star Citizen focus, while vJoy autorun stays active as long as the game window is open.
var local = new LocalAgentControls(joystick, gunner, GameFocused, turretKeys, keepRunning: GameWindowOpen, chat: chat);
hook.KeyChanged += local.OnKey;
hook.HandlerFailed += error => Console.Error.WriteLine($"Local controls: {error.Message}");

var title = $"ScCrewmate agent (alt PC), local vJoy controls{Environment.NewLine}Game keys: Up Arrow toggles walking, WASD cancels walking, Left Arrow toggles the gunner, Right Arrow dumps 10s raw video + logs.";
title += $"{Environment.NewLine}Detector: {detectorSummary}";
if (targetColor.HasValue) title += $"{Environment.NewLine}Selected marker color: {targetColor}";
var logFolder = RunLogFolder();
var logPath = Path.Combine(logFolder, $"turret-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}Z-{trackingMode.ToString().ToLowerInvariant()}.csv");
title += $"{Environment.NewLine}Turret log: {logPath}";
await using var screenshots = new TrackingLossScreenshots(Path.ChangeExtension(logPath, null), capture.TakeFrame,
    PngScreenshot.Save, detectorSummary, recordRaw);
local.ClipDumpRequested += () => screenshots.TriggerBurst();
local.Features.ActiveChanged += (feature, active) =>
{
    if (feature == local.DumpClip && !active)
        screenshots.StopBurst();
};
local.Features.SetStatus(local.DumpClip, "ready (Right Arrow)");
var errorLogPath = Path.ChangeExtension(logPath, null) + "-errors.log";
capture.NeuralDetectorFailed += error => TryLogError("YOLO detector failed; HUD reader switched to rules", error);
using var shutdown = new CancellationTokenSource();
using var quitConsole = new CancellationTokenSource();
using var pollingStopped = new ManualResetEventSlim();

// Ctrl+C and Ctrl+Break: release everything now, then quit through the normal path so logs flush.
ConsoleCancelEventHandler stopOnInterrupt = (_, e) =>
{
    e.Cancel = true;
    StopOutputs();
    quitConsole.Cancel();
};
Console.CancelKeyPress += stopOnInterrupt;
// Closing the console window (SIGHUP) or a Windows shutdown (SIGTERM) ends the process soon after
// the handler returns, so release outputs first and give the polling loop a moment to close its log.
using var onClose = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate);
using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
// A crash on any thread must not leave the stick deflected, the trigger held or a key down.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    ReleaseOutputsNow();
    TryLogError("Unhandled exception; outputs released", e.ExceptionObject as Exception);
    try { local.Stop(); } catch (Exception) { }
};

var polling = Task.Run(() => ReadTurretAsync(gunner, screenshots, shutdown.Token));
try
{
    new FeatureConsole(title, local.Features, Console.Out, local.Seat).RunOnSystemConsole(quitConsole.Token);
}
finally
{
    hook.KeyChanged -= local.OnKey;
    Console.CancelKeyPress -= stopOnInterrupt;
    shutdown.Cancel();
    try { local.Stop(); }
    finally
    {
        try { await polling; }
        finally { pollingStopped.Set(); }
    }
}
return 0;

void OnTerminate(PosixSignalContext context)
{
    context.Cancel = true;
    StopOutputs();
    quitConsole.Cancel();
    shutdown.Cancel();
    try { pollingStopped.Wait(TimeSpan.FromSeconds(2)); } catch (ObjectDisposedException) { }
}

// Switches every feature off through the normal paths, then releases the device and keys directly
// in case the polling loop is stuck holding the gunner.
void StopOutputs()
{
    try { local.Stop(); } catch (Exception error) { TryLogError("Stopping features failed", error); }
    ReleaseOutputsNow();
}

// Needs no lock the polling loop holds: vJoy serialises its own calls, and an extra key-up is harmless.
void ReleaseOutputsNow()
{
    try { joystick.Reset(); } catch (Exception) { }
    foreach (var scanCode in new[] { ScanCodes.C, ScanCodes.D5 })
    {
        try { keyboard.KeyUp(scanCode); } catch (Exception) { }
    }
}

void TryLogError(string context, Exception? error)
{
    try
    {
        Directory.CreateDirectory(logFolder);
        File.AppendAllText(errorLogPath, $"{DateTime.UtcNow:O} {context}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
    }
    catch (Exception) { }
}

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

async Task ReadTurretAsync(TurretGunner controller, TrackingLossScreenshots screenshots, CancellationToken stop)
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
    StreamWriter? logFile = null;
    TurretSolutionLog? log = null;
    bool gunnerWasActive = false;
    string? lastError = null;
    int repeats = 0;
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
            bool gunnerActive = local.Features.IsActive(local.Track) || local.Features.IsActive(local.Fire);
            if (gunnerWasActive && !gunnerActive) screenshots.ResetTracking();
            gunnerWasActive = gunnerActive;
            try
            {
                local.Tick();
                sample = controller.Update();
                // Allow Right-Arrow burst capture even while the gunner is turned off.
                if (!gunnerActive && sample.Sight.CapturedAt is null && screenshots.IsBurstActive && GameWindowVisible())
                    sample = new TurretSample(capture.Read(), 0, 0, false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // The gunner has already centered the stick, released the trigger and the 5/C keys.
                // Report the failure and try again on the next tick instead of ending the loop.
                ReportLoopError(error);
                continue;
            }
            // The controller skips Read when the modes are off or the game window is minimized/closed.
            if (sample.Sight.CapturedAt is null && ((!gunnerActive && !screenshots.IsBurstActive) || !GameWindowVisible()))
            {
                capture.Stop();
                screenshots.ResetTracking();
            }
            try
            {
                var burstExtra = new BurstExtraInfo(
                    gunnerActive,
                    turretKeys.UnreachableCycleCount,
                    turretKeys.RecentCycleReason,
                    turretKeys.IsSettlingAfterCycle);
                long? frameNumber = log?.Record(sample);
                screenshots.Record(frameNumber, sample, burstExtra);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot write turret log {logPath}: {error.Message}");
                log = null;
            }
            try
            {
                UpdateStatus(sample);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                ReportLoopError(error);
            }
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    finally
    {
        try { controller.SetModes(false, false); }
        finally { logFile?.Dispose(); }
    }

    void ReportLoopError(Exception error)
    {
        string key = $"{error.GetType().FullName}: {error.Message}";
        if (key == lastError)
        {
            repeats++;
        }
        else
        {
            if (repeats > 0) TryLogError($"Previous error repeated {repeats} more time(s)", null);
            TryLogError("Turret loop error", error);
            lastError = key;
            repeats = 0;
        }
        string status = $"error: {error.Message}{(repeats > 0 ? $" (x{repeats + 1})" : "")} - see {Path.GetFileName(errorLogPath)}";
        local.Features.SetStatus(local.Track, local.Features.IsActive(local.Track) ? status : null);
        local.Features.SetStatus(local.Fire, local.Features.IsActive(local.Fire) ? status : null);
    }

    void UpdateStatus(TurretSample sample)
    {
        screenshots.PollBurstExpiration();
        if (screenshots.IsBurstActive)
        {
            int secsLeft = Math.Max(1, (int)Math.Ceiling(screenshots.BurstRemaining.TotalSeconds));
            local.Features.SetStatus(local.DumpClip, $"RECORDING clip-{screenshots.ActiveBurstClip:D2} ({secsLeft}s left)");
        }
        else
        {
            if (local.DumpClip.Enabled)
                local.Features.SetEnabled(local.DumpClip, false);
            var dumpStatus = screenshots.IsBurstSaving
                ? $"SAVING clip-{screenshots.SavingBurstClip:D2} to disk..."
                : screenshots.CompletedBurstClips > 0
                    ? $"saved {screenshots.CompletedBurstClips} clip(s) (last: {screenshots.LastBurstClipName})"
                    : "ready (Right Arrow)";
            local.Features.SetStatus(local.DumpClip, dumpStatus);
        }
        var (cue, firing) = controller.Status;
        var neuralTag = sample.Sight.NeuralDetection ? " [YOLO]" : "";
        var limitTag = sample.Sight.SightLimitReached ? " [LIMIT]" : "";
        var tracking = cue switch
        {
            TargetCue.DirectionArrow => $"following arrow{neuralTag}{limitTag}",
            TargetCue.Brackets => $"tracking brackets{neuralTag}{limitTag}",
            TargetCue.LockReticle => $"tracking green lock{limitTag}",
            TargetCue.Predicted => $"following nameplate prediction{limitTag}",
            _ => sample.Steering switch
            {
                SteeringState.HoldingTurn => $"holding last turn{limitTag}",
                SteeringState.Decaying => $"easing to neutral{limitTag}",
                _ => sample.Sight.SightLimitReached ? "at traverse limit" : "waiting for selected target",
            },
        };
        if (capture.NeuralDisabled) tracking += " [rules only: YOLO failed, see errors log]";
        local.Features.SetStatus(local.Track, local.Features.IsActive(local.Track) ? tracking : null);
        local.Features.SetStatus(local.Fire, local.Features.IsActive(local.Fire)
            ? (firing ? "FIRING" : "holding fire") : null);
        var cycleStatus = turretKeys.RecentCycleReason switch
        {
            UnreachableReason.TraverseLimit => "cycling target (traverse limit)",
            UnreachableReason.StuckSlew => "cycling target (stuck slew)",
            _ when sample.Sight.SightLimitReached => "traverse limit detected",
            _ when turretKeys.UnreachableCycleCount > 0 => $"watching ({turretKeys.UnreachableCycleCount} cycled)",
            _ => "watching",
        };
        local.Features.SetStatus(local.CycleUnreachable, local.Features.IsActive(local.CycleUnreachable)
            ? cycleStatus : null);
        local.Features.SetStatus(local.Walk, local.Walk.Enabled
            ? (GameFocused() ? "walking" : "walking (background)") : null);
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
