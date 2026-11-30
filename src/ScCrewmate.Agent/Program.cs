using System.Runtime.InteropServices;
using ScCrewmate.Agent;
using ScCrewmate.Core;
using ScCrewmate.Windows;

#if DEBUG
const bool DiagnosticsBuild = true;
#else
const bool DiagnosticsBuild = false;
#endif

// The agent runs beside the Star Citizen client that sits in the turret.
var bindMode = args.Contains("--bind");
var debugTrackingFlag = args.Contains("--debug");
var recordRaw = DiagnosticsBuild && args.Contains("--record-raw");
if (!DiagnosticsBuild && (debugTrackingFlag || args.Contains("--record-raw")))
{
    Console.Error.WriteLine("Use crewmate-debug.exe for --debug or --record-raw.");
    return 1;
}

CommandLine options;
try
{
    options = new CommandLine([.. args.Where(arg => arg is not ("--bind" or "--debug" or "--record-raw"))]);
}
catch (ArgumentException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

var trackingMode = DiagnosticsBuild && debugTrackingFlag ? TrackingMode.Debug : TrackingMode.Production;
var gameWindow = WindowMatcher.Parse(options.Get("game-window", "Star Citizen"));
if (options.Get("controls", "vjoy").ToLowerInvariant() != "vjoy")
{
    Console.Error.WriteLine("Local walking and turret controls require vJoy. Use --controls vjoy or omit the option.");
    return 1;
}

string? requestedControlsFile = options.Get("controls-file");
string? controlsFilePath = requestedControlsFile ?? FindDefaultControlsFile();
ControlBindings controls = DiagnosticsBuild ? ControlBindings.Default : ControlBindings.DefaultRelease;
if (controlsFilePath is not null)
{
    if (!File.Exists(controlsFilePath))
    {
        Console.Error.WriteLine($"Controls file not found: {controlsFilePath}");
        return 1;
    }
    try
    {
        controls = ControlBindings.LoadFile(controlsFilePath, allowDumpClip: DiagnosticsBuild);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine($"Failed to load controls file '{controlsFilePath}': {error.Message}");
        return 1;
    }
}

if (options.Get("write-controls") is { } writeControlsPath)
{
    try
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(writeControlsPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(writeControlsPath, controls.ToJson(includeDumpClip: DiagnosticsBuild) + Environment.NewLine);
        Console.WriteLine($"Wrote controls configuration to {Path.GetFullPath(writeControlsPath)}");
        return 0;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot write controls file '{writeControlsPath}': {error.Message}");
        return 1;
    }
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

VJoyConnection joystick;
try
{
    joystick = new VJoyConnection(
        (uint)options.Get("vjoy-device", 1),
        controls.RequiredVJoyAxes(),
        controls.RequiredVJoyButtonCount());
}
catch (Exception error) when (error is InvalidOperationException or ArgumentException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
try
{
    using (joystick) await RunControlsAsync();
    return 0;
}
catch (VJoyOutputException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

async Task RunControlsAsync()
{
    if (bindMode)
    {
        await RunBindingHelperAsync(joystick, controls.VJoyControlsForBindingHelper());
        return;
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
    using var shutdown = new CancellationTokenSource();
    using var hook = new KeyboardHook(monitorControlActivity: true);
    // Moonlight can deliver the operator's keystrokes as injected input on the alt PC.
    var chat = new ChatTracker(foreground, gameWindow, acceptInjectedKeys: true,
        controls.Inputs.ChatToggle, controls.Inputs.ChatClose);
    var keyboard = new SendInputKeyboard();
    bool KeyboardOutputAllowed() => joystick.Connected && GameFocused() && !chat.IsOpenInForeground;
    // Keyboard outputs require game focus and closed chat; vJoy outputs work whenever Star Citizen is visible.
    var turretKeys = new TurretKeyboardControls(
        keyboard,
        hook.ReadControlActivity,
        KeyboardOutputAllowed,
        joystick: joystick,
        outputs: controls.Outputs,
        vjoyOutputAllowed: GameWindowVisible);
    var gunner = new TurretGunner(
        joystick,
        capture.Read,
        GameWindowVisible,
        trackingMode,
        turretKeys,
        controls.Outputs,
        keyboard,
        KeyboardOutputAllowed);
    // Hotkeys require Star Citizen focus, while vJoy autorun stays active as long as the game window is open.
    var local = new LocalAgentControls(
        joystick,
        gunner,
        GameFocused,
        turretKeys,
        keepRunning: GameWindowOpen,
        chat: chat,
        bindings: controls,
        keyboard: keyboard,
        connected: () => joystick.Connected);

    var title = BuildBanner(controls, detectorSummary, targetColor, controlsFilePath);
#if DEBUG
    var logFolder = RunLogFolder();
    var logPath = Path.Combine(logFolder, $"turret-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}Z-{trackingMode.ToString().ToLowerInvariant()}.csv");
    title += $"{Environment.NewLine}Turret log: {logPath}";
    await using var screenshots = new TrackingLossScreenshots(Path.ChangeExtension(logPath, null), capture.TakeFrame,
        PngScreenshot.Save, detectorSummary, recordRaw);
    if (controls.Inputs.DumpClip is { } clipVk)
    {
        var clipKeyName = KeyCatalog.FormatVirtualKey(clipVk);
        local.ClipDumpRequested += () => screenshots.TriggerBurst();
        local.Features.ActiveChanged += (feature, active) =>
        {
            if (feature == local.DumpClip && !active)
                screenshots.StopBurst();
        };
        local.Features.SetStatus(local.DumpClip, $"ready ({clipKeyName})");
    }
    var errorLogPath = Path.ChangeExtension(logPath, null) + "-errors.log";
    capture.NeuralDetectorFailed += error => TryLogError("YOLO detector failed; HUD reader switched to rules", error);
#else
    TrackingLossScreenshots? screenshots = null;
    capture.NeuralDetectorFailed += error => Console.Error.WriteLine($"YOLO detector failed; HUD reader switched to rules: {error.Message}");
#endif

    using var pollingStopped = new ManualResetEventSlim();
    hook.KeyChanged += local.OnKey;
    hook.HandlerFailed += OnLocalError;
    void OnLocalError(Exception error)
    {
        if (error is not VJoyOutputException) Console.Error.WriteLine($"Local controls: {error.Message}");
    }

    // Ctrl+C and Ctrl+Break: release everything now, then quit through the normal path so logs flush.
    ConsoleCancelEventHandler stopOnInterrupt = (_, e) =>
    {
        e.Cancel = true;
        StopOutputs();
        shutdown.Cancel();
    };
    Console.CancelKeyPress += stopOnInterrupt;
    // Closing the console window (SIGHUP) or a Windows shutdown (SIGTERM) ends the process soon after
    // the handler returns, so release outputs first and give the polling loop a moment to finish cleanly.
    using var onClose = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate);
    using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);
    // A crash on any thread must not leave the stick deflected, the trigger held or a key down.
    AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        ReleaseOutputsNow();
        TryLogError("Unhandled exception; outputs released", e.ExceptionObject as Exception);
        try { local.Stop(); } catch (Exception) { }
    };

    var console = new FeatureConsole(title, local.Features, Console.Out, local.Seat, controls.Console);
    var monitoring = MonitorAsync();
    var polling = Task.Run(() => ReadTurretAsync(gunner, screenshots, shutdown.Token));
    try
    {
        console.RunOnSystemConsole(shutdown.Token, key =>
        {
            try { return local.HandleConsoleKey(console, key.KeyChar, hook.LastPress(key.Key)); }
            catch (VJoyOutputException) { return char.ToUpperInvariant(key.KeyChar) != char.ToUpperInvariant(controls.Console.Quit); }
        });
    }
    finally
    {
        hook.KeyChanged -= local.OnKey;
        hook.HandlerFailed -= OnLocalError;
        Console.CancelKeyPress -= stopOnInterrupt;
        shutdown.Cancel();
        try { local.Stop(); }
        finally
        {
            try { await Task.WhenAll(polling, monitoring); }
            finally
            {
                if (!joystick.Connected) ReleaseOutputsNow();
                pollingStopped.Set();
            }
        }
    }

    async Task MonitorAsync()
    {
        try
        {
            await joystick.MonitorAsync(() =>
            {
                try { local.Suspend(); }
                finally { ReleaseOutputsNow(); }
            }, local.Resume, console.ShowConnectionStatus, shutdown.Token);
        }
        finally { shutdown.Cancel(); }
    }

    void OnTerminate(PosixSignalContext context)
    {
        context.Cancel = true;
        StopOutputs();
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
        foreach (var scanCode in controls.KeyboardScanCodes())
        {
            try { keyboard.KeyUp(scanCode); } catch (Exception) { }
        }
    }

    void TryLogError(string context, Exception? error)
    {
#if DEBUG
        try
        {
            Directory.CreateDirectory(logFolder);
            File.AppendAllText(errorLogPath, $"{DateTime.UtcNow:O} {context}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception) { }
#else
        if (error is not null)
            Console.Error.WriteLine($"{context}: {error.Message}");
#endif
    }

    async Task ReadTurretAsync(TurretGunner controller, TrackingLossScreenshots? diagnosticScreenshots, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
        StreamWriter? logFile = null;
        TurretSolutionLog? log = null;
        bool gunnerWasActive = false;
        string? lastError = null;
        int repeats = 0;
        try
        {
#if DEBUG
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
#endif
            while (await timer.WaitForNextTickAsync(stop))
            {
                if (!joystick.Connected)
                {
                    if (gunnerWasActive)
                    {
                        capture.Stop();
                        diagnosticScreenshots?.ResetTracking();
                        gunnerWasActive = false;
                    }
                    continue;
                }
                TurretSample sample;
                bool gunnerActive = local.Features.IsActive(local.Track) || local.Features.IsActive(local.Fire);
                if (gunnerWasActive && !gunnerActive) diagnosticScreenshots?.ResetTracking();
                gunnerWasActive = gunnerActive;
                try
                {
                    local.Tick();
                    sample = controller.Update();
                    // Allow burst capture even while the gunner is turned off (Debug build only).
                    if (!gunnerActive && sample.Sight.CapturedAt is null &&
                        diagnosticScreenshots is { IsBurstActive: true } && GameWindowVisible())
                        sample = new TurretSample(capture.Read(), 0, 0, false);
                }
                catch (VJoyOutputException)
                {
                    continue;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // The gunner has already centered the stick, released the trigger and active keys.
                    // Report the failure and try again on the next tick instead of ending the loop.
                    ReportLoopError(error);
                    continue;
                }
                bool burstActive = diagnosticScreenshots?.IsBurstActive ?? false;
                // The controller skips Read when the modes are off or the game window is minimized/closed.
                if (sample.Sight.CapturedAt is null && ((!gunnerActive && !burstActive) || !GameWindowVisible()))
                {
                    capture.Stop();
                    diagnosticScreenshots?.ResetTracking();
                }
                if (log is not null || diagnosticScreenshots is not null)
                {
                    try
                    {
                        var burstExtra = new BurstExtraInfo(
                            gunnerActive,
                            turretKeys.UnreachableCycleCount,
                            turretKeys.RecentCycleReason,
                            turretKeys.IsSettlingAfterCycle);
                        long? frameNumber = log?.Record(sample);
                        diagnosticScreenshots?.Record(frameNumber, sample, burstExtra);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"Cannot write turret log: {error.Message}");
                        log = null;
                    }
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
#if DEBUG
            string status = $"error: {error.Message}{(repeats > 0 ? $" (x{repeats + 1})" : "")} - see {Path.GetFileName(errorLogPath)}";
#else
            string status = $"error: {error.Message}{(repeats > 0 ? $" (x{repeats + 1})" : "")}";
#endif
            local.Features.SetStatus(local.Track, local.Features.IsActive(local.Track) ? status : null);
            local.Features.SetStatus(local.Fire, local.Features.IsActive(local.Fire) ? status : null);
        }

        void UpdateStatus(TurretSample sample)
        {
            if (diagnosticScreenshots is not null && controls.Inputs.DumpClip is { } clipVk)
            {
                diagnosticScreenshots.PollBurstExpiration();
                if (diagnosticScreenshots.IsBurstActive)
                {
                    int secsLeft = Math.Max(1, (int)Math.Ceiling(diagnosticScreenshots.BurstRemaining.TotalSeconds));
                    local.Features.SetStatus(local.DumpClip, $"RECORDING clip-{diagnosticScreenshots.ActiveBurstClip:D2} ({secsLeft}s left)");
                }
                else
                {
                    if (local.DumpClip.Enabled)
                        local.Features.SetEnabled(local.DumpClip, false);
                    var dumpStatus = diagnosticScreenshots.IsBurstSaving
                        ? $"SAVING clip-{diagnosticScreenshots.SavingBurstClip:D2} to disk..."
                        : diagnosticScreenshots.CompletedBurstClips > 0
                            ? $"saved {diagnosticScreenshots.CompletedBurstClips} clip(s) (last: {diagnosticScreenshots.LastBurstClipName})"
                            : $"ready ({KeyCatalog.FormatVirtualKey(clipVk)})";
                    local.Features.SetStatus(local.DumpClip, dumpStatus);
                }
            }
            var (cue, firing) = controller.Status;
            var neuralTag = sample.Sight.NeuralDetection ? " [YOLO]" : "";
            var limitTag = sample.Sight.SightLimitReached ? " [LIMIT]" : "";
            var tracking = cue switch
            {
                TargetCue.DirectionArrow => $"following arrow{neuralTag}{limitTag}",
                TargetCue.Brackets => $"tracking brackets{neuralTag}{limitTag}",
                TargetCue.LockReticle => $"tracking green lock{neuralTag}{limitTag}",
                TargetCue.Predicted => $"following nameplate prediction{limitTag}",
                _ => sample.Steering switch
                {
                    SteeringState.HoldingTurn => $"holding last turn{limitTag}",
                    SteeringState.Decaying => $"easing to neutral{limitTag}",
                    _ => sample.Sight.SightLimitReached ? "at traverse limit" : "waiting for selected target",
                },
            };
            if (capture.NeuralDisabled)
            {
                tracking += DiagnosticsBuild
                    ? " [rules only: YOLO failed, see errors log]"
                    : " [rules only: YOLO failed]";
            }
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
}

static string BuildBanner(ControlBindings bindings, string detector, TargetMarkerColor? color, string? controlsPath)
{
    List<string> keyHints = [];
    if (bindings.Inputs.ToggleWalk is { } walkVk)
        keyHints.Add($"{KeyCatalog.FormatVirtualKey(walkVk)} toggles walking");
    if (bindings.Inputs.WalkCancel.Count > 0)
        keyHints.Add($"{string.Join("/", bindings.Inputs.WalkCancel.Select(KeyCatalog.FormatVirtualKey))} cancels walking");
    if (bindings.Inputs.ToggleGunner is { } gunnerVk)
        keyHints.Add($"{KeyCatalog.FormatVirtualKey(gunnerVk)} toggles gunner");
    if (DiagnosticsBuild && bindings.Inputs.DumpClip is { } clipVk)
        keyHints.Add($"{KeyCatalog.FormatVirtualKey(clipVk)} dumps 10s diagnostic clip");

    var header = DiagnosticsBuild ? "SC Crewmate (Debug build)" : "SC Crewmate";
    var lines = new List<string> { header };
    if (keyHints.Count > 0)
        lines.Add($"Game keys: {string.Join(", ", keyHints)}.");
    lines.Add($"Detector: {detector}");
    if (color.HasValue)
        lines.Add($"Selected marker color: {color}");
    if (controlsPath is not null)
        lines.Add($"Controls: {controlsPath}");
    return string.Join(Environment.NewLine, lines);
}

static string? FindDefaultControlsFile()
{
    string besideExe = Path.Combine(AppContext.BaseDirectory, "controls.json");
    if (File.Exists(besideExe)) return besideExe;
    string inCwd = Path.Combine(Environment.CurrentDirectory, "controls.json");
    if (File.Exists(inCwd)) return inCwd;
    return null;
}

#if DEBUG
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
#endif

static async Task RunBindingHelperAsync(VJoyConnection connection, IReadOnlyList<GameControl> controls)
{
    using var stop = new CancellationTokenSource();
    var monitoring = connection.MonitorAsync(() => { }, () => { }, Console.WriteLine, stop.Token);
    var menu = new BindingHelper(connection, Console.Out, controls: controls);
    try
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("Bind the virtual joystick in Star Citizen");
            Console.WriteLine();
            menu.List();
            Console.WriteLine();
            Console.WriteLine("  Type a number, then select that binding in the game before the countdown ends.");
            Console.WriteLine("  [Q] Quit");

            int key = Console.IsInputRedirected ? Console.Read() : Console.ReadKey(intercept: true).KeyChar;
            if (key is < 0 or 'q' or 'Q') return;
            int index = key - '1';
            var device = connection.Device;
            if (index < 0 || index >= controls.Count || device.Failure is not null) continue;

            // Interrupt a countdown or held pulse as soon as its original device is lost.
            var helper = new BindingHelper(device, Console.Out, WaitWhileConnected);
            try { await helper.PulseAsync(controls[index]); }
            catch (VJoyOutputException) { } // The monitor reports the failure.

            async Task WaitWhileConnected(TimeSpan duration)
            {
                await Task.WhenAny(Task.Delay(duration), device.Disconnected);
                if (device.Failure is { } error) throw new VJoyOutputException(error);
            }
        }
    }
    finally
    {
        stop.Cancel();
        await monitoring;
    }
}
