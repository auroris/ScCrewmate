using System.Runtime.InteropServices;
using StarCitizen.Crewmate.Core;
using StarCitizen.Crewmate.Windows;

namespace StarCitizen.Crewmate.Windows.Tests;

public sealed class VJoyDeviceTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RejectedGameplayWriteOnlyAllowsOneNeutralReportAndRelinquish(bool button, bool acceptsNeutral)
    {
        var api = new FakeVJoy();
        using var device = new VJoyDevice(api);
        api.Calls.Clear();
        api.AcceptGameplay = false;
        api.AcceptNeutral = acceptsNeutral;

        var error = Assert.Throws<VJoyOutputException>(() =>
        {
            if (button) device.SetButton(1, true);
            else device.SetAxis(JoystickAxis.X, 1);
        });
        Assert.Contains(button ? "button 1" : "X axis", error.Message);
        Assert.Contains(acceptsNeutral ? "neutral report was accepted" : "neutral report was rejected", error.Message);
        Assert.Equal(error.Message, device.Failure);

        // The DLL has already cached the rejected change. A later write could replay it.
        api.AcceptGameplay = true;
        Assert.Throws<VJoyOutputException>(() => device.SetAxis(JoystickAxis.Y, -1));
        Assert.Throws<VJoyOutputException>(() => device.SetButton(1, false));
        device.Reset();
        device.Dispose();
        Assert.Equal([button ? "button 1 True" : "axis 48 300", "neutral", "relinquish"], api.Calls);
        Assert.Equal(api.Reports[0], api.Reports[1]);
    }

    [Fact]
    public void ResetSendsOneCompleteReportWithEveryConfiguredAxisAtItsMidpoint()
    {
        var api = new FakeVJoy();
        // Native report order includes the extended axes on a 16-axis vJoy device.
        uint[] usages = [0xBB, 0xBA, 0xB0, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0xC4, 0xC5, 0xC6, 0xC8];
        for (int i = 0; i < usages.Length; i++) api.Ranges[usages[i]] = (10 * i, 10 * i + 100);
        using var device = new VJoyDevice(api, deviceId: 7);
        device.SetAxis(JoystickAxis.Dial, 1);
        device.SetButton(128, true);
        device.Reset();
        device.Dispose();
        device.Dispose();

        Assert.Equal(["acquire", "neutral", "axis 55 200", "button 128 True", "neutral", "neutral", "relinquish"], api.Calls);
        Assert.Equal(3, api.Reports.Count);
        // Compare every byte of JOYSTICK_POSITION_V3, including all four zero button banks.
        Assert.Equal(124, Marshal.SizeOf<VJoyPosition>());
        byte[] expected = new byte[124];
        expected[0] = 7;
        for (int i = 0; i < usages.Length; i++)
            BitConverter.TryWriteBytes(expected.AsSpan(4 + 4 * i), 10 * i + 50);
        expected.AsSpan(80, 16).Fill(0xff);
        Assert.All(api.Reports, report => Assert.Equal(expected, report));
        Assert.Throws<ObjectDisposedException>(() => device.SetButton(1, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedResetRelinquishesWithoutRetryEvenDuringDisposal(bool dispose)
    {
        var api = new FakeVJoy();
        using var device = new VJoyDevice(api);
        device.SetButton(1, true);
        api.Calls.Clear();
        api.AcceptNeutral = false;

        var error = Assert.Throws<VJoyOutputException>(() =>
        {
            if (dispose) device.Dispose();
            else device.Reset();
        });
        Assert.Contains("neutral report was rejected", error.Message);
        Assert.Throws<VJoyOutputException>(() => device.SetAxis(JoystickAxis.Y, 0));
        device.Reset();
        device.Dispose();
        Assert.Equal(["neutral", "relinquish"], api.Calls);
    }

    [Fact]
    public void RejectedStartupResetRelinquishesExactlyOnce()
    {
        var api = new FakeVJoy { AcceptNeutral = false };
        Assert.Throws<VJoyOutputException>(() => new VJoyDevice(api));
        Assert.Equal(["acquire", "neutral", "relinquish"], api.Calls);
    }

    [Fact]
    public void ThrowingWritesStillReleaseOwnershipAndPreserveTheOriginalFailure()
    {
        var api = new FakeVJoy();
        using var device = new VJoyDevice(api);
        api.ButtonError = new IOException("button write failed");
        api.OnNeutral = () => throw new IOException("device disconnected");
        var error = Assert.Throws<VJoyOutputException>(() => device.SetButton(1, true));
        Assert.Same(api.ButtonError, error.InnerException);
        Assert.Contains("device disconnected", error.Message);
        Assert.Throws<VJoyOutputException>(() => device.SetAxis(JoystickAxis.X, 1));
        device.Dispose();
        Assert.Equal(["acquire", "neutral", "button 1 True", "neutral", "relinquish"], api.Calls);
    }

    [Fact]
    public async Task WriterArrivingDuringDisposalCannotSendAfterTheFinalNeutralReport()
    {
        var api = new FakeVJoy();
        using var device = new VJoyDevice(api);
        var resetting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finishReset = new ManualResetEventSlim();
        api.OnNeutral = () =>
        {
            resetting.SetResult();
            if (!finishReset.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        var dispose = Task.Run(device.Dispose);
        try
        {
            await resetting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var write = Task.Run(() =>
            {
                writerReady.SetResult();
                Assert.Throws<ObjectDisposedException>(() => device.SetButton(1, true));
            });
            await writerReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            finishReset.Set();
            await write;
        }
        finally
        {
            finishReset.Set();
            await dispose;
        }
        Assert.Equal(["acquire", "neutral", "neutral", "relinquish"], api.Calls);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(0)]
    [InlineData(2)]
    public void OnlyOneMeansAnAxisExists(int absent)
    {
        var api = new FakeVJoy { Absent = absent };
        var error = Assert.Throws<InvalidOperationException>(() =>
            new VJoyDevice(api, requiredAxes: [JoystickAxis.Z]));
        Assert.Contains("lacks the Z axis", error.Message);
        Assert.Equal([0x30u, 0x31u], api.RangeRequests);
        Assert.Equal(["acquire", "relinquish"], api.Calls);
    }

    [Fact]
    public void UnreadableRangeRelinquishesBeforeSendingAnIncompleteReport()
    {
        var api = new FakeVJoy { RangeReadable = false };
        Assert.Throws<InvalidOperationException>(() => new VJoyDevice(api));
        Assert.Equal(["acquire", "relinquish"], api.Calls);
    }

    [Fact]
    public async Task BindingHelperDoesNotRetryARejectedPulseInItsFinallyBlock()
    {
        var api = new FakeVJoy { AcceptGameplay = false };
        using var device = new VJoyDevice(api);
        var helper = new BindingHelper(device, TextWriter.Null, _ => Task.CompletedTask);
        await Assert.ThrowsAsync<VJoyOutputException>(() => helper.PulseAsync(ControlMap.Fire));
        Assert.Equal(["acquire", "neutral", "button 1 True", "neutral", "relinquish"], api.Calls);
    }

    [Fact]
    public void GunnerCleanupCannotReplayARejectedPressOnTheNextSteeringUpdate()
    {
        var api = new FakeVJoy();
        using var device = new VJoyDevice(api);
        var sight = new TurretSight(TargetCue.DirectionArrow, 1, 0, AimRing.Idle);
        var gunner = new TurretGunner(device, () => sight, () => true);
        gunner.SetModes(true, true);
        gunner.Update();
        api.Calls.Clear();
        sight = new TurretSight(TargetCue.Brackets, 1, 0, AimRing.Green);
        api.AcceptGameplay = false;
        Assert.Throws<VJoyOutputException>(() => gunner.Update());
        api.AcceptGameplay = true;
        sight = new TurretSight(TargetCue.DirectionArrow, -1, 0, AimRing.Idle);
        Assert.Throws<VJoyOutputException>(() => gunner.Update());
        Assert.Equal(["button 1 True", "neutral", "relinquish"], api.Calls);
    }

    [Fact]
    public async Task ReconnectWaitsForTheSameFreeDeviceAndValidatesItsNewCapabilitiesAndNeutralReport()
    {
        var api = new FakeVJoy { ExpectedId = 7 };
        using var connection = new VJoyConnection(api, 7, [JoystickAxis.X, JoystickAxis.Y], 65);
        var previous = connection.Device;
        api.AcceptGameplay = false;
        Assert.Throws<VJoyOutputException>(() => connection.SetButton(65, true));
        api.Calls.Clear();
        List<int> delays = [];
        List<string> messages = [];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int suspended = 0, resumed = 0;
        await connection.MonitorAsync(() => suspended++, () => { resumed++; stop.Cancel(); },
            messages.Add, stop.Token, (delay, _) =>
            {
                Assert.False(connection.Connected);
                delays.Add((int)delay.TotalSeconds);
                switch (delays.Count)
                {
                    case 1: api.DeviceStatus = 3; break; // missing
                    case 2: api.DeviceStatus = 2; break; // busy
                    case 3: api.DeviceStatus = 0; break; // stale ownership
                    case 4: api.DeviceStatus = 1; api.CanAcquire = false; break;
                    case 5: api.CanAcquire = true; api.Ranges.Remove(0x31); break;
                    case 6: api.Ranges[0x31] = (10, 90); api.Buttons = 64; break;
                    case 7: api.Buttons = 65; api.AcceptNeutral = false; break;
                    case 8: api.AcceptNeutral = true; break;
                    default: throw new InvalidDataException("Unexpected retry");
                }
                return Task.CompletedTask;
            }, TimeSpan.FromHours(1));

        Assert.Equal(1, suspended);
        Assert.Equal(1, resumed);
        Assert.Equal([1, 2, 4, 5, 5, 5, 5, 5], delays);
        Assert.All(api.StatusIds, id => Assert.Equal(7u, id));
        Assert.Equal(["acquire", "acquire", "relinquish", "acquire", "relinquish",
            "acquire", "neutral", "relinquish", "acquire", "neutral"], api.Calls);
        Assert.Contains(messages, m => m.Contains("lacks the Y axis"));
        Assert.Contains(messages, m => m.Contains("64 button(s)"));
        Assert.Contains(messages, m => m.Contains("neutral report was rejected"));
        Assert.Equal("Connected to vJoy device 7.", messages.Last());
        Assert.Equal(50, BitConverter.ToInt32(api.Reports.Last(), 20)); // new Y midpoint
        Assert.True(connection.Connected);
        Assert.NotSame(previous, connection.Device);
        Assert.Throws<VJoyOutputException>(() => previous.SetButton(65, true));
        api.AcceptGameplay = true;
        connection.SetAxis(JoystickAxis.Y, 1);
        Assert.Equal("axis 49 90", api.Calls.Last());
    }

    [Fact]
    public async Task OwnershipLossDisarmsHeldOutputsAndRequiresAFreshHotkey()
    {
        var api = new FakeVJoy();
        using var connection = new VJoyConnection(api, 1, [JoystickAxis.X, JoystickAxis.Y], 1);
        var keyboard = new RecordingKeyboard();
        var bindings = ControlBindings.Default with
        {
            Outputs = ControlBindings.Default.Outputs with { Fire = ActionBinding.Keyboard(ScanCodes.C, "C") },
        };
        var sight = new TurretSight(TargetCue.Brackets, 1, 0, AimRing.Green);
        var gunner = new TurretGunner(connection, () => sight, () => true, outputs: bindings.Outputs, keyboard: keyboard);
        var local = new LocalAgentControls(connection, gunner, () => true, bindings: bindings,
            keyboard: keyboard, connected: () => connection.Connected);
        local.OnKey(new(VirtualKeys.Left, true));
        Assert.True(gunner.Update().Firing);
        Assert.Equal(["down"], keyboard.Events);

        api.Calls.Clear();
        api.DeviceStatus = 3;
        var queuedWalkPress = new KeyEvent(VirtualKeys.Up, true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await connection.MonitorAsync(local.Suspend, () => { local.Resume(); stop.Cancel(); },
            _ => { }, stop.Token, (_, _) =>
            {
                Assert.False(local.GunnerEnabled);
                local.OnKey(new(VirtualKeys.Left, true));
                Assert.False(local.Walking);
                api.DeviceStatus = 1;
                return Task.CompletedTask;
            }, TimeSpan.FromMilliseconds(1));

        Assert.Equal(["up"], keyboard.Events.Skip(1));
        local.OnKey(new(VirtualKeys.Left, true)); // auto-repeat
        local.OnKey(queuedWalkPress);            // dispatched after reconnect
        local.OnKey(new(VirtualKeys.Up, true));  // repeat of the stale walk key
        local.Tick();
        Assert.False(gunner.Update().Firing);
        Assert.False(local.GunnerEnabled);
        Assert.False(local.Walking);
        // Ownership was already lost. The only neutral report belongs to the new session.
        Assert.Equal(["relinquish", "acquire", "neutral"], api.Calls);
        local.OnKey(new(VirtualKeys.Up, false));
        local.OnKey(new(VirtualKeys.Up, true));
        Assert.True(local.Walking);
        Assert.Equal("axis 49 50", api.Calls.Last());
    }

    [Fact]
    public async Task QuittingDuringBackoffPreventsAnotherAcquire()
    {
        var api = new FakeVJoy { AcceptGameplay = false };
        using var connection = new VJoyConnection(api, 1, [], 1);
        Assert.Throws<VJoyOutputException>(() => connection.SetButton(1, true));
        api.Calls.Clear();
        using var stop = new CancellationTokenSource();
        await connection.MonitorAsync(() => { }, () => Assert.Fail("Unexpected reconnect"), _ => { },
            stop.Token, (_, token) =>
            {
                stop.Cancel();
                return Task.FromCanceled(token);
            }, TimeSpan.FromHours(1));
        connection.Dispose();
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task SecondDisconnectDisarmsWalkingAndNeverContinuesAnOldBindingCountdown()
    {
        var api = new FakeVJoy();
        using var connection = new VJoyConnection(api, 1, [JoystickAxis.X, JoystickAxis.Y], 1);
        var local = new LocalAgentControls(connection, new TurretGunner(connection, () => default, () => true),
            () => true, connected: () => connection.Connected);
        local.OnKey(new(VirtualKeys.Up, true));
        Assert.True(local.Walking);
        var countdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helper = new BindingHelper(connection.Device, TextWriter.Null, _ => countdown.Task, BindingDelay.ThreeSeconds);
        var pendingPulse = helper.PulseAsync(ControlMap.Fire);

        api.AcceptGameplay = false;
        Assert.Throws<VJoyOutputException>(() => connection.SetButton(1, true));
        api.Calls.Clear();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        List<TimeSpan> delays = [];
        int resumes = 0;
        await connection.MonitorAsync(local.Suspend, () =>
        {
            local.Resume();
            Assert.False(local.Walking);
            local.OnKey(new(VirtualKeys.Up, true));
            Assert.False(local.Walking);
            if (++resumes == 1)
            {
                // Losing the replacement must start a new recovery cycle.
                Assert.Throws<VJoyOutputException>(() => connection.SetAxis(JoystickAxis.X, 1));
            }
            else stop.Cancel();
        }, _ => { }, stop.Token, (delay, _) => { delays.Add(delay); return Task.CompletedTask; }, TimeSpan.FromHours(1));
        api.AcceptGameplay = true;
        countdown.SetResult();
        await Assert.ThrowsAsync<VJoyOutputException>(() => pendingPulse);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], delays);
        Assert.Equal(["acquire", "neutral", "axis 48 300", "neutral", "relinquish", "acquire", "neutral"], api.Calls);
    }

    [Fact]
    public async Task CancellationDuringTheNeutralHandshakeReleasesTheCandidateWithoutResuming()
    {
        var api = new FakeVJoy { AcceptGameplay = false };
        using var connection = new VJoyConnection(api, 1, [], 1);
        Assert.Throws<VJoyOutputException>(() => connection.SetButton(1, true));
        var old = connection.Device;
        using var stop = new CancellationTokenSource();
        api.OnNeutral = stop.Cancel;
        api.Calls.Clear();
        await connection.MonitorAsync(() => { }, () => Assert.Fail("Unexpected reconnect"), _ => { },
            stop.Token, (_, _) => Task.CompletedTask, TimeSpan.FromHours(1));
        Assert.Same(old, connection.Device);
        Assert.Equal(["acquire", "neutral", "neutral", "relinquish"], api.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void UnavailableSelectionNeverAcquiresWritesOrReleasesAnyDevice(int status)
    {
        var api = new FakeVJoy { DeviceStatus = status };
        Assert.Throws<InvalidOperationException>(() => new VJoyConnection(api, 9, [], 1));
        Assert.Equal([9u], api.StatusIds);
        Assert.Empty(api.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LosingOwnershipBetweenPollsSkipsTheCleanupWrite(bool closing)
    {
        var api = new FakeVJoy { ExpectedId = 4 };
        using var device = new VJoyDevice(api, deviceId: 4);
        api.Calls.Clear();
        api.DeviceStatus = 2;
        api.AcceptGameplay = false;
        var error = Assert.Throws<VJoyOutputException>(() =>
        {
            if (closing) device.Dispose();
            else device.SetButton(1, true);
        });
        Assert.Contains("ownership was lost", error.Message);
        Assert.Equal(closing ? ["relinquish"] : new[] { "button 1 True", "relinquish" }, api.Calls);
    }

    [Fact]
    public async Task ReconnectingRequiresTheButtonsFromTheLastSavedMapping()
    {
        var api = new FakeVJoy { ExpectedId = 6, Buttons = 8 };
        var profile = ControlBindings.DefaultRelease;
        using var connection = new VJoyConnection(api, 6, profile.RequiredVJoyAxes(), 1);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var updated = profile with { Outputs = profile.Outputs with { Fire = ActionBinding.VJoyButton(8) } };
            connection.SaveMapping(updated, path, false);
            api.AcceptGameplay = false;
            Assert.Throws<VJoyOutputException>(() => connection.SetButton(8, true));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int attempts = 0;
            List<string> messages = [];
            await connection.MonitorAsync(() => { }, stop.Cancel, messages.Add, stop.Token, (_, _) =>
            {
                api.Buttons = ++attempts == 1 ? 7 : 8;
                return Task.CompletedTask;
            }, TimeSpan.FromHours(1));
            Assert.Equal(2, attempts);
            Assert.Contains(messages, m => m.Contains("at least 8 button(s)"));
            Assert.Equal(8, connection.Device.ButtonCount);
        }
        finally { File.Delete(path); }
    }

    private sealed class RecordingKeyboard : IKeyboardOutput
    {
        public List<string> Events { get; } = [];
        public void KeyDown(ushort scanCode) => Events.Add("down");
        public void KeyUp(ushort scanCode) => Events.Add("up");
    }

    internal sealed class FakeVJoy : IVJoyInterface
    {
        public List<string> Calls { get; } = [];
        public List<uint> RangeRequests { get; } = [];
        public List<byte[]> Reports { get; } = [];
        public Dictionary<uint, (int Min, int Max)> Ranges { get; } = new()
        {
            [0x30] = (100, 300),
            [0x31] = (-50, 50),
        };
        public bool AcceptGameplay { get; set; } = true;
        public bool AcceptNeutral { get; set; } = true;
        public Action? OnNeutral { get; set; }
        public Exception? ButtonError { get; set; }
        public int Absent { get; init; } = -10;
        public bool RangeReadable { get; init; } = true;
        public bool Enabled() => true;
        public int DeviceStatus { get; set; } = 1;
        public List<uint> StatusIds { get; } = [];
        public int Buttons { get; set; } = 128;
        public bool CanAcquire { get; set; } = true;
        public uint? ExpectedId { get; init; }
        private uint Check(uint id)
        {
            if (ExpectedId.HasValue) Assert.Equal(ExpectedId.Value, id);
            return id;
        }
        public int Status(uint id)
        {
            StatusIds.Add(Check(id));
            return DeviceStatus;
        }
        public bool Acquire(uint id)
        {
            Check(id);
            Calls.Add("acquire");
            if (CanAcquire) DeviceStatus = 0;
            return CanAcquire;
        }
        public void Relinquish(uint id)
        {
            Check(id);
            Calls.Add("relinquish");
            if (DeviceStatus == 0) DeviceStatus = 1;
        }
        public int ButtonCount(uint id) { Check(id); return Buttons; }
        public int AxisExists(uint id, uint usage) { Check(id); return Ranges.ContainsKey(usage) ? 1 : Absent; }
        public bool TryGetRange(uint id, uint usage, out int min, out int max)
        {
            Check(id);
            RangeRequests.Add(usage);
            (min, max) = Ranges[usage];
            return RangeReadable;
        }
        public bool WriteAxis(uint id, uint usage, int value)
        {
            Check(id);
            Calls.Add($"axis {usage} {value}");
            return AcceptGameplay;
        }
        public bool WriteButton(uint id, byte button, bool pressed)
        {
            Check(id);
            Calls.Add($"button {button} {pressed}");
            if (ButtonError is not null) throw ButtonError;
            return AcceptGameplay;
        }
        public bool WritePosition(uint id, VJoyPosition position)
        {
            Check(id);
            Assert.Equal(id, (uint)position.Device);
            Reports.Add(MemoryMarshal.AsBytes(new ReadOnlySpan<VJoyPosition>(in position)).ToArray());
            Calls.Add("neutral");
            OnNeutral?.Invoke();
            return AcceptNeutral;
        }
    }
}
