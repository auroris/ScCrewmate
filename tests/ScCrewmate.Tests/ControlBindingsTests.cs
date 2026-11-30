using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public sealed class ControlBindingsTests
{
    [Fact]
    public void JsonRoundTripPreservesRemappedInputsAndAllVJoyOutputs()
    {
        const string json = """
        {
          "inputs": {
            "toggleWalk": "F7",
            "toggleGunner": "F8",
            "dumpClip": "F9",
            "walkCancel": ["I", "J", "K", "L"],
            "chatToggle": "F12",
            "chatClose": "Escape"
          },
          "outputs": {
            "turretYaw": "vjoy:axis:Z-",
            "turretPitch": "vjoy:axis:RotationX",
            "fire": "vjoy:button:1",
            "walkForward": "vjoy:button:4",
            "targetHostile": "vjoy:button:2",
            "recenterTurret": "vjoy:button:3"
          }
        }
        """;

        var debugBindings = ControlBindings.LoadJson(json, allowDumpClip: true);
        Assert.Equal(KeyCatalog.ParseVirtualKey("F7"), debugBindings.Inputs.ToggleWalk);
        Assert.Equal(KeyCatalog.ParseVirtualKey("F8"), debugBindings.Inputs.ToggleGunner);
        Assert.Equal(KeyCatalog.ParseVirtualKey("F9"), debugBindings.Inputs.DumpClip);
        Assert.Equal(4, debugBindings.Inputs.WalkCancel.Count);
        Assert.Equal(new AxisBinding(JoystickAxis.Z, Invert: true), debugBindings.Outputs.TurretYaw);
        Assert.Equal(new AxisBinding(JoystickAxis.RotationX, Invert: false), debugBindings.Outputs.TurretPitch);
        Assert.Equal(ActionBinding.VJoyButton(1), debugBindings.Outputs.Fire);
        Assert.Equal(ActionBinding.VJoyButton(4), debugBindings.Outputs.WalkForward);
        Assert.Equal(ActionBinding.VJoyButton(2), debugBindings.Outputs.TargetHostile);
        Assert.Equal(ActionBinding.VJoyButton(3), debugBindings.Outputs.RecenterTurret);
        Assert.Equal([JoystickAxis.Z, JoystickAxis.RotationX], debugBindings.RequiredVJoyAxes());
        Assert.Equal(4, debugBindings.RequiredVJoyButtonCount());
        Assert.Empty(debugBindings.KeyboardScanCodes());

        // Release mode forcibly disables dumpClip even if specified in controls.json.
        var releaseBindings = ControlBindings.LoadJson(json, allowDumpClip: false);
        Assert.Null(releaseBindings.Inputs.DumpClip);

        // Roundtrip JSON stays valid and preserves every setting.
        var reparsed = ControlBindings.LoadJson(debugBindings.ToJson(includeDumpClip: true), allowDumpClip: true);
        Assert.Equal(debugBindings.Outputs, reparsed.Outputs);
        Assert.Equal(debugBindings.Inputs.ToggleWalk, reparsed.Inputs.ToggleWalk);
        Assert.Equal(debugBindings.Inputs.ToggleGunner, reparsed.Inputs.ToggleGunner);
        Assert.Equal(debugBindings.Inputs.DumpClip, reparsed.Inputs.DumpClip);
        Assert.Equal(debugBindings.Inputs.WalkCancel, reparsed.Inputs.WalkCancel);
    }

    [Fact]
    public void ReleaseModeUnmapsRightArrowAndHidesDumpClipFromFeatures()
    {
        var stick = new FakeJoystick();
        var gunner = new TurretGunner(stick, () => default, () => true);
        var local = new LocalAgentControls(stick, gunner, () => true, bindings: ControlBindings.DefaultRelease);

        bool clipTriggered = false;
        local.ClipDumpRequested += () => clipTriggered = true;

        Assert.DoesNotContain(local.Features.Features, f => f.Id == "dump-clip");

        local.OnKey(new KeyEvent(VirtualKeys.Right, IsDown: true));
        local.OnKey(new KeyEvent(VirtualKeys.Right, IsDown: false));

        Assert.False(clipTriggered);
        Assert.False(local.DumpClip.Enabled);
    }

    [Fact]
    public void DebugClipUsesTheRemappedKeyOncePerPressWithGunnerOff()
    {
        var bindings = ControlBindings.LoadJson("""{"inputs":{"dumpClip":"F9"}}""");
        var stick = new FakeJoystick();
        var gunner = new TurretGunner(stick, () => default, () => true);
        var local = new LocalAgentControls(stick, gunner, () => true, bindings: bindings);
        int requests = 0;
        local.ClipDumpRequested += () => requests++;

        local.OnKey(new(VirtualKeys.Right, true));
        Assert.Equal(0, requests);
        int f9 = KeyCatalog.ParseVirtualKey("F9");
        local.OnKey(new(f9, true, IsInjected: true));
        local.OnKey(new(f9, true, IsInjected: true));
        Assert.Equal(1, requests);
        local.OnKey(new(f9, false, IsInjected: true));
        local.OnKey(new(f9, true, IsInjected: true));
        Assert.Equal(2, requests);
        Assert.False(local.Seat.InTurret);
        Assert.Empty(stick.Events);
    }

    [Fact]
    public void RemappedHotkeysAndVJoyWalkForwardWorkEndToEnd()
    {
        var bindings = ControlBindings.LoadJson("""
        {
          "inputs": {
            "toggleWalk": "F7",
            "toggleGunner": "F8",
            "walkCancel": ["I", "K"]
          },
          "outputs": {
            "walkForward": "vjoy:button:4"
          }
        }
        """, allowDumpClip: false);

        var stick = new FakeJoystick();
        var gunner = new TurretGunner(stick, () => default, () => true, outputs: bindings.Outputs);
        var local = new LocalAgentControls(stick, gunner, () => true, bindings: bindings);

        // Default Up Arrow does nothing once remapped to F7.
        local.OnKey(new(VirtualKeys.Up, true));
        local.OnKey(new(VirtualKeys.Up, false));
        Assert.False(local.Walk.Enabled);
        Assert.Empty(stick.Events);

        // F7 toggles walking via vJoy button 4.
        int f7 = KeyCatalog.ParseVirtualKey("F7");
        local.OnKey(new(f7, true));
        local.OnKey(new(f7, false));
        Assert.True(local.Walk.Enabled);
        Assert.Equal(["button 4 down"], stick.Events);

        // W no longer cancels; I cancels.
        local.OnKey(new(VirtualKeys.W, true));
        Assert.True(local.Walk.Enabled);
        local.OnKey(new(KeyCatalog.ParseVirtualKey("I"), true));
        Assert.False(local.Walk.Enabled);
        Assert.Equal(["button 4 down", "button 4 up"], stick.Events);

        // F8 toggles gunner.
        int f8 = KeyCatalog.ParseVirtualKey("F8");
        local.OnKey(new(f8, true));
        local.OnKey(new(f8, false));
        Assert.True(local.Seat.InTurret);
        Assert.True(local.Features.IsActive(local.Track));
        Assert.True(local.Features.IsActive(local.Fire));
    }

    [Fact]
    public void AllTurretFunctionsRouteThroughVJoyEvenWhenChatBlocksKeyboard()
    {
        var outputs = new OutputBindings
        {
            TurretYaw = new AxisBinding(JoystickAxis.Z, Invert: true),
            TurretPitch = new AxisBinding(JoystickAxis.RotationY, Invert: false),
            Fire = ActionBinding.VJoyButton(1),
            TargetHostile = ActionBinding.VJoyButton(2),
            RecenterTurret = ActionBinding.VJoyButton(3),
        };

        var clock = new ManualClock();
        var stick = new FakeJoystick();
        var keyboard = new FakeKeyboard();
        // Simulate chat open / game unfocused for keyboard, while game window remains visible for vJoy!
        var controls = new TurretKeyboardControls(
            keyboard,
            readManualActivity: () => false,
            gameAcceptsKeys: () => false,
            clock: clock,
            joystick: stick,
            outputs: outputs,
            vjoyOutputAllowed: () => true);

        // 1. Target acquisition after 1 s missing contact sends vJoy button 2 (and zero keyboard events!).
        var emptySight = new TurretSight(TargetCue.None, 0, 0, AimRing.Idle) { CapturedAt = 1 };
        for (int ms = 0; ms <= 1000; ms += 100)
        {
            clock.Milliseconds = ms;
            controls.Update(new TurretSample(emptySight with { CapturedAt = ms }, 0, 0, false));
        }
        Assert.Contains("button 2 down", stick.Events);
        Assert.Empty(keyboard.Events);

        clock.Milliseconds = 1060;
        controls.Update(new TurretSample(emptySight with { CapturedAt = 1060 }, 0, 0, false));
        Assert.Contains("button 2 up", stick.Events);

        // 2. Idle recenter after 60 s sends vJoy button 3 (and zero keyboard events!).
        clock.Milliseconds = 60_000;
        controls.Update(new TurretSample(emptySight with { CapturedAt = 60_000, SelectedContactVisible = true }, 0, 0, false));
        Assert.Contains("button 3 down", stick.Events);
        Assert.Empty(keyboard.Events);
        controls.Reset();
        Assert.Equal("button 3 up", stick.Events.Last());

        // 3. Gunner routes inverted yaw -> Z, pitch -> RotationY, and fire -> button 1.
        stick.Events.Clear();
        var activeSight = new TurretSight(TargetCue.DirectionArrow, 0.5, -0.4, AimRing.Green) { CapturedAt = 100 };
        var gunner = new TurretGunner(stick, () => activeSight, () => true, outputs: outputs, keyboard: keyboard);
        gunner.SetModes(track: true, autoFire: true);
        _ = gunner.Update();
        Assert.Contains("Z=-0.5", stick.Events);
        Assert.Contains("RotationY=0.4", stick.Events);
        Assert.Contains("button 1 down", stick.Events);
        gunner.SetModes(false, false);
        Assert.Equal(["button 1 up", "Z=0", "RotationY=0"], stick.Events.TakeLast(3));
        Assert.Empty(keyboard.Events);
    }

    [Fact]
    public void FireAndWalkCanAlsoRouteToKeyboardKeys()
    {
        var bindings = ControlBindings.LoadJson("""
        {
          "outputs": {
            "fire": "key:Space",
            "walkForward": "key:W"
          }
        }
        """, allowDumpClip: false);

        var stick = new FakeJoystick();
        var keyboard = new FakeKeyboard();
        var activeSight = new TurretSight(TargetCue.Brackets, 0, 0, AimRing.Green) { CapturedAt = 100 };
        bool focused = true;
        var gunner = new TurretGunner(stick, () => activeSight, () => true, outputs: bindings.Outputs,
            keyboard: keyboard, keyboardFireAllowed: () => focused);
        gunner.SetModes(track: false, autoFire: true);
        _ = gunner.Update();
        Assert.Contains("down 39", keyboard.Events); // Space scan code = 0x39

        focused = false;
        Assert.False(gunner.Update().Firing);
        Assert.Equal(["down 39", "up 39"], keyboard.Events);

        focused = true;
        var local = new LocalAgentControls(stick, gunner, () => focused, bindings: bindings, keyboard: keyboard);
        local.OnKey(new(VirtualKeys.Up, true));
        local.OnKey(new(VirtualKeys.Up, false));
        Assert.Contains("down 11", keyboard.Events); // W scan code = 0x11
        focused = false;
        local.Tick();
        Assert.False(local.Walk.Enabled);
        Assert.Equal("up 11", keyboard.Events.Last());
    }

    [Fact]
    public void ConsoleUsesConfiguredKeysForFeaturesSeatStopAndQuit()
    {
        var bindings = ControlBindings.LoadJson("""{"console":{"seat":"s","fire":"F","track":"V","stop":"X","quit":"E"}}""");
        var stick = new FakeJoystick();
        var gunner = new TurretGunner(stick, () => default, () => true);
        var local = new LocalAgentControls(stick, gunner, () => true, bindings: bindings);
        var console = new FeatureConsole("Agent", local.Features, TextWriter.Null, local.Seat, bindings.Console);
        Assert.True(console.HandleKey('q'));
        console.HandleKey('S');
        console.HandleKey('f');
        console.HandleKey('v');
        Assert.True(local.Features.IsActive(local.Fire));
        Assert.True(local.Features.IsActive(local.Track));
        console.HandleKey('x');
        Assert.False(local.Features.IsActive(local.Fire));
        Assert.False(console.HandleKey('e'));
        Assert.Equal(bindings.Console, ControlBindings.LoadJson(bindings.ToJson()).Console);
    }

    [Theory]
    [InlineData("""{"inputs":{"toggleWalk":"W"}}""")]
    [InlineData("""{"outputs":{"turretPitch":"vjoy:axis:X-"}}""")]
    [InlineData("""{"outputs":{"targetHostile":"key:scan:0x2E"}}""")]
    [InlineData("""{"outputs":{"fire":"vjoy:axis:99"}}""")]
    [InlineData("""{"console":{"stop":"q"}}""")]
    public void RejectsAmbiguousOrUnsupportedBindings(string json) =>
        Assert.Throws<FormatException>(() => ControlBindings.LoadJson(json));

    [Fact]
    public async Task BindingHelperIncludesAllConfiguredVJoyButtonsAndAxes()
    {
        var bindings = ControlBindings.LoadJson("""
        {
          "outputs": {
            "turretYaw": "vjoy:axis:X-",
            "turretPitch": "vjoy:axis:Y",
            "fire": "vjoy:button:1",
            "walkForward": "vjoy:button:4",
            "targetHostile": "vjoy:button:2",
            "recenterTurret": "vjoy:button:3"
          }
        }
        """, allowDumpClip: false);

        var vjoyControls = bindings.VJoyControlsForBindingHelper();
        Assert.Equal(6, vjoyControls.Count);
        Assert.Contains(vjoyControls, c => c.Id == "target-hostile" && c.Button == 2);
        Assert.Contains(vjoyControls, c => c.Id == "recenter-turret" && c.Button == 3);
        Assert.Contains(vjoyControls, c => c.Id == "walk-forward" && c.Button == 4);

        var stick = new FakeJoystick();
        var helper = new BindingHelper(stick, new StringWriter(), _ => Task.CompletedTask, vjoyControls);
        await helper.PulseAsync(vjoyControls.Single(c => c.Id == "turret-yaw"));
        Assert.Equal(["X=-1", "reset"], stick.Events);
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
