using System.Runtime.InteropServices;
using ScCrewmate.Core;
using ScCrewmate.Windows;

namespace ScCrewmate.Windows.Tests;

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
        Assert.Contains("Restart SC Crewmate", error.Message);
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

    private sealed class FakeVJoy : IVJoyInterface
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
        public int Status(uint id) => 1;
        public bool Acquire(uint id)
        {
            Calls.Add("acquire");
            return true;
        }
        public void Relinquish(uint id) => Calls.Add("relinquish");
        public int ButtonCount(uint id) => 128;
        public int AxisExists(uint id, uint usage) => Ranges.ContainsKey(usage) ? 1 : Absent;
        public bool TryGetRange(uint id, uint usage, out int min, out int max)
        {
            RangeRequests.Add(usage);
            (min, max) = Ranges[usage];
            return RangeReadable;
        }
        public bool WriteAxis(uint id, uint usage, int value)
        {
            Calls.Add($"axis {usage} {value}");
            return AcceptGameplay;
        }
        public bool WriteButton(uint id, byte button, bool pressed)
        {
            Calls.Add($"button {button} {pressed}");
            if (ButtonError is not null) throw ButtonError;
            return AcceptGameplay;
        }
        public bool WritePosition(uint id, VJoyPosition position)
        {
            Assert.Equal(id, (uint)position.Device);
            Reports.Add(MemoryMarshal.AsBytes(new ReadOnlySpan<VJoyPosition>(in position)).ToArray());
            Calls.Add("neutral");
            OnNeutral?.Invoke();
            return AcceptNeutral;
        }
    }
}
