using System.Windows;
using StarCitizen.Crewmate.Core;
using StarCitizen.Crewmate.Windows;

namespace StarCitizen.Crewmate.Agent;

internal static class Program
{
#if DEBUG
    private const bool DiagnosticsBuild = true;
#else
    private const bool DiagnosticsBuild = false;
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception error) { return ShowError(args, error.Message); }
    }

    private static int ShowError(string[] args, string message)
    {
        if (args.Contains("--write-controls", StringComparer.OrdinalIgnoreCase)) Console.Error.WriteLine(message);
        else MessageBox.Show(message, "Star Citizen Crewmate", MessageBoxButton.OK, MessageBoxImage.Error);
        return 1;
    }

    private static int Run(string[] args)
    {
        // The agent runs beside the Star Citizen client that sits in the turret.
        var bindMode = args.Contains("--bind");
        var debugTrackingFlag = args.Contains("--debug");
        var recordRaw = DiagnosticsBuild && args.Contains("--record-raw");
        if (!DiagnosticsBuild && (debugTrackingFlag || args.Contains("--record-raw")))
        {
            return Fail("Use crewmate-debug.exe for --debug or --record-raw.");
        }

        CommandLine options;
        try
        {
            options = new CommandLine([.. args.Where(arg => arg is not ("--bind" or "--debug" or "--record-raw"))]);
        }
        catch (ArgumentException error)
        {
            return Fail(error.Message);
        }

        var trackingMode = DiagnosticsBuild && debugTrackingFlag ? TrackingMode.Debug : TrackingMode.Production;
        var gameWindow = WindowMatcher.Parse(options.Get("game-window", "Star Citizen"));
        if (options.Get("controls", "vjoy").ToLowerInvariant() != "vjoy")
        {
            return Fail("Use --controls vjoy or omit the option for automatic input selection.");
        }

        string? requestedControlsFile = options.Get("controls-file");
        string? controlsFilePath = requestedControlsFile ?? FindDefaultControlsFile();
        ControlBindings controls = DiagnosticsBuild ? ControlBindings.Default : ControlBindings.DefaultRelease;
        if (controlsFilePath is not null)
        {
            if (!File.Exists(controlsFilePath))
            {
                return Fail($"Controls file not found: {controlsFilePath}");
            }
            try
            {
                controls = ControlBindings.LoadFile(controlsFilePath, allowDumpClip: DiagnosticsBuild);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
            {
                return Fail($"Failed to load controls file '{controlsFilePath}': {error.Message}");
            }
        }

        if (options.Get("write-controls") is { } writeControlsPath)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(writeControlsPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(writeControlsPath, controls.ToJson(includeDumpClip: DiagnosticsBuild) + Environment.NewLine);

                return 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Fail($"Cannot write controls file '{writeControlsPath}': {error.Message}");
            }
        }

        int? deviceId = null;
        if (options.Get("vjoy-device") is { } requestedDevice)
        {
            if (!int.TryParse(requestedDevice, out int number) || number is < 1 or > 16)
                return Fail("Choose a --vjoy-device number from 1 to 16.");
            deviceId = number;
        }
        else deviceId = DevicePicker.Saved() ?? 1;
        controlsFilePath ??= Path.Combine(AppContext.BaseDirectory, "controls.json");

        TargetMarkerColor? targetColor = null;
        switch (options.Get("target-color", "red").ToLowerInvariant())
        {
            case "red": targetColor = TargetMarkerColor.Red; break;
            case "white": targetColor = TargetMarkerColor.White; break;
            case "auto": break;
            default:
                return Fail("--target-color takes auto, red or white.");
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
                return Fail("--detector takes auto, hybrid, yolo or rules.");
        }

        string? requestedModel = options.Get("model");
        OnnxYoloHudDetector? neuralDetector = null;
        string detectorSummary = "rules";
        if (detectionMode != HudDetectionMode.RulesOnly)
        {
            string? modelPath = string.IsNullOrWhiteSpace(requestedModel)
                ? OnnxYoloHudDetector.FindDefaultModelPath()
                : requestedModel;
            if (modelPath is null || !File.Exists(modelPath))
            {
                if (requireModel || !string.IsNullOrWhiteSpace(requestedModel))
                {
                    return Fail($"YOLO ONNX model not found ({modelPath ?? OnnxYoloHudDetector.DefaultModelFileName}). Pass --model <path> or --detector rules.");
                }
                detectionMode = HudDetectionMode.RulesOnly;
                detectorSummary = "rules (YOLO model not found)";
            }
            else
            {
                try
                {
                    neuralDetector = new OnnxYoloHudDetector(modelPath);
                    detectorSummary = $"{(detectionMode == HudDetectionMode.YoloOnly ? "yolo" : "hybrid")} (YOLO11n 512px, {neuralDetector.ProviderName})";
                }
                catch (Exception error)
                {
                    if (requireModel)
                    {
                        return Fail($"Failed to load YOLO ONNX model '{modelPath}': {error.Message}");
                    }

                    detectionMode = HudDetectionMode.RulesOnly;
                    detectorSummary = "rules (YOLO load failed)";
                }
            }
        }
        using var neuralDetectorLifetime = neuralDetector;

        while (deviceId is { } selected)
        {
            using var joystick = new VJoyConnection((uint)selected);
            deviceId = RunControls(joystick);
            if (deviceId is { } next) DevicePicker.Remember(next);
        }
        return 0;

        int Fail(string message) => ShowError(args, message);

        int? RunControls(VJoyConnection joystick)
        {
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
            using var hook = new KeyboardHook(monitorControlActivity: true, gameWindow: gameWindow);
            var keyboard = new SendInputKeyboard(GameFocused);
            var routingLock = new Lock();
            static (OutputBindings Outputs, bool MouseAim) Resolve(OutputBindings profile, VJoyDevice? device)
            {
                var axes = device?.Axes ?? Array.Empty<JoystickAxis>();
                return (profile.WithFallbacks(axes, device?.ButtonCount ?? 0), !profile.HasAimAxes(axes));
            }
            var routedDevice = joystick.Current;
            var initial = Resolve(controls.Outputs, routedDevice);
            // Keyboard outputs require game focus; vJoy outputs work whenever Star Citizen is visible.
            var turretKeys = new TurretKeyboardControls(
                keyboard,
                hook.ReadControlActivity,
                GameFocused,
                joystick: joystick,
                outputs: initial.Outputs,
                vjoyOutputAllowed: GameWindowVisible);
            var gunner = new TurretGunner(
                joystick,
                capture.Read,
                GameWindowVisible,
                trackingMode,
                turretKeys,
                initial.Outputs,
                keyboard,
                GameFocused,
                initial.MouseAim);
            // Hotkeys require Star Citizen focus, while vJoy autorun stays active as long as the game window is open.
            var local = new LocalAgentControls(
                joystick,
                gunner,
                GameFocused,
                keepRunning: GameWindowOpen,
                bindings: controls with { Outputs = initial.Outputs },
                keyboard: keyboard);

            string trackingStatus = "waiting for selected target";
            string diagnostics = "";
#if DEBUG
            diagnostics = $"Detector: {detectorSummary}";
            var logFolder = RunLogFolder();
            var logPath = Path.Combine(logFolder, $"turret-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}Z-{trackingMode.ToString().ToLowerInvariant()}.csv");
            diagnostics += $"\nTurret log: {logPath}";
            // Start the recorder on the pool so its image writers never queue work on the WPF dispatcher.
            var screenshots = Task.Run(() => new TrackingLossScreenshots(Path.ChangeExtension(logPath, null),
                capture.TakeFrame, PngScreenshot.Save, detectorSummary, recordRaw)).GetAwaiter().GetResult();
            local.ClipDumpRequested += () => screenshots.TriggerBurst();
            var errorLogPath = Path.ChangeExtension(logPath, null) + "-errors.log";
            capture.NeuralDetectorFailed += error => TryLogError("YOLO detector failed; HUD reader switched to rules", error);
#else
            TrackingLossScreenshots? screenshots = null;
#endif

            var window = new OperatorWindow(joystick, controls, bindMode, diagnostics, Activity, local, () => screenshots?.StopBurst(), Save, ChangeDriverAsync);
            capture.NeuralDetectorFailed += error => window.Report($"HUD detection switched to rules: {error.Message}");
            hook.KeyChanged += local.OnKey;
            hook.HandlerFailed += OnLocalError;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            var monitoring = Task.Run(() => joystick.MonitorAsync(RefreshInputs, RefreshInputs, window.Report, shutdown.Token));
            var polling = Task.Run(() => ReadTurretAsync(gunner, screenshots, shutdown.Token));
            _ = CloseOnFailureAsync();
            try
            {
                window.ShowDialog();
                return window.NextDevice;
            }
            finally
            {
                hook.KeyChanged -= local.OnKey;
                hook.HandlerFailed -= OnLocalError;
                AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
                shutdown.Cancel();
                try { local.Stop(); }
                finally
                {
                    try { Task.WhenAll(monitoring, polling).GetAwaiter().GetResult(); }
                    finally
                    {
#if DEBUG
                        screenshots.DisposeAsync().AsTask().GetAwaiter().GetResult();
#endif
                    }
                }
            }

            async Task CloseOnFailureAsync()
            {
                await Task.WhenAny(monitoring, polling).ConfigureAwait(false);
                if (!shutdown.IsCancellationRequested)
                    await window.Dispatcher.InvokeAsync(() => window.Close());
            }

            string Activity()
            {
                string gunnerStatus = local.GunnerEnabled ? Volatile.Read(ref trackingStatus) : "off";
                string activity = $"Auto-walk  ·  {(local.Walking ? "walking" : "off")}\nTurret gunner  ·  {gunnerStatus}";
#if DEBUG
                if (screenshots.IsBurstActive) activity += $"\nRecording clip  ·  {screenshots.BurstRemaining.TotalSeconds:F0}s remaining";
                else if (screenshots.IsBurstSaving) activity += "\nSaving diagnostic clip…";
                else if (screenshots.LastBurstClipName is { Length: > 0 } name) activity += $"\nSaved clip  ·  {name}";
#endif
                return activity;
            }

            ControlBindings Save(OutputBindings outputs)
            {
                lock (routingLock)
                {
                    var updated = controls with { Outputs = outputs };
                    var device = joystick.Current;
                    var route = Resolve(outputs, device);
                    local.ChangeOutputs(route.Outputs, () => joystick.SaveMapping(updated, controlsFilePath, DiagnosticsBuild), route.MouseAim);
                    routedDevice = device;
                    return controls = updated;
                }
            }

            void RefreshInputs()
            {
                lock (routingLock)
                {
                    var device = joystick.Current;
                    if (ReferenceEquals(device, routedDevice)) return;
                    var route = Resolve(controls.Outputs, device);
                    local.ChangeOutputs(route.Outputs, mouseAim: route.MouseAim);
                    routedDevice = device;
                    screenshots?.StopBurst();
                }
            }

            async Task<string> ChangeDriverAsync(VJoyDriverAction action)
            {
                try
                {
                    local.SetChoosingDevice(true);
                    screenshots?.StopBurst();
                    joystick.PauseAcquisition();
                    RefreshInputs();
                    return await Task.Run(() => VJoyDriver.ChangeAsync(action));
                }
                finally
                {
                    try { joystick.ResumeAcquisition(); RefreshInputs(); }
                    finally { local.SetChoosingDevice(false); }
                }
            }

            void OnLocalError(Exception error)
            {
                window.Report(error.Message);
                TryLogError("Local controls", error);
            }

            void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
            {
                ReleaseOutputsNow();
                TryLogError("Unhandled exception", e.ExceptionObject as Exception);
            }

            void ReleaseOutputsNow()
            {
                try { local.Disarm(); } catch (Exception) { }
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
                        window.Report($"Cannot open turret log {logPath}: {error.Message}");
                    }
#endif
                    while (await timer.WaitForNextTickAsync(stop))
                    {
                        TurretSample sample;
                        bool gunnerActive = local.GunnerEnabled;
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
                                window.Report($"Cannot write turret log: {error.Message}");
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
                    Volatile.Write(ref trackingStatus, status);
                }

                void UpdateStatus(TurretSample sample)
                {
                    diagnosticScreenshots?.PollBurstExpiration();
                    if (!local.GunnerEnabled) return;
                    var (cue, firing) = controller.Status;
                    string tracking = cue switch
                    {
                        TargetCue.DirectionArrow => "following arrow",
                        TargetCue.Brackets => "tracking brackets",
                        TargetCue.LockReticle => "tracking green lock",
                        TargetCue.Predicted => "following predicted target",
                        _ => sample.Sight.SightLimitReached ? "at traverse limit" : "waiting for selected target",
                    };
                    Volatile.Write(ref trackingStatus, $"{tracking} · {(firing ? "firing" : "holding fire")}");
                }
            }
        }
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
                if (File.Exists(Path.Combine(folder.FullName, "StarCitizen.Crewmate.slnx")))
                    return Path.Combine(folder.FullName, "captures", "runs");
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScCrewmate", "logs");
    }
#endif
}
