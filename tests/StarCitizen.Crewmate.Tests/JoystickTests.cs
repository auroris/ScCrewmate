using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

internal sealed class FakeJoystick : IJoystickOutput
{
    public List<string> Events { get; } = [];

    public void SetAxis(JoystickAxis axis, double value) => Events.Add($"{axis}={value}");

    public void SetButton(int button, bool pressed) => Events.Add($"button {button} {(pressed ? "down" : "up")}");

    public void Reset() => Events.Add("reset");
}

public class JoystickTests
{
    private static readonly Func<TimeSpan, Task> NoDelay = _ => Task.CompletedTask;

    [Fact]
    public void ControlMapGivesEachControlItsOwnAxisOrButton()
    {
        Assert.All(ControlMap.All, control => Assert.True(control.Axis is null != control.Button is null));
        Assert.Equal(ControlMap.All.Count, ControlMap.All.Select(control => control.Describe()).Distinct().Count());
        Assert.Equal(ControlMap.All.Count, ControlMap.All.Select(control => control.Id).Distinct().Count());
        Assert.Equal(1, ControlMap.ButtonCount);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 16384)]
    [InlineData(1, 32768)]
    [InlineData(0.5, 24576)]
    [InlineData(7, 32768)]
    [InlineData(-7, 0)]
    [InlineData(double.NaN, 16384)]
    public void AxisPositionsMapOntoTheDriverRange(double value, int expected)
    {
        Assert.Equal(expected, JoystickMath.ToRaw(value, 0, 32768));
    }

    [Theory]
    [InlineData(BindingDelay.None, 0)]
    [InlineData(BindingDelay.ThreeSeconds, 3)]
    [InlineData(BindingDelay.FiveSeconds, 5)]
    public async Task BindingHelperWaitsForTheSelectedDelayThenHoldsForOneSecond(BindingDelay startDelay, int seconds)
    {
        var joystick = new FakeJoystick();
        var output = new StringWriter();
        TimeSpan beforePress = TimeSpan.Zero, held = TimeSpan.Zero;
        var helper = new BindingHelper(joystick, output, wait =>
        {
            if (joystick.Events.Count == 0) beforePress += wait;
            else held += wait;
            return Task.CompletedTask;
        }, startDelay);

        await helper.PulseAsync(ControlMap.Fire);

        Assert.Equal(["button 1 down", "reset"], joystick.Events);
        Assert.Equal(TimeSpan.FromSeconds(seconds), beforePress);
        Assert.Equal(TimeSpan.FromSeconds(1), held);
        var countdown = output.ToString().Split(Environment.NewLine).Where(line => line.Contains("moving in"));
        Assert.Equal(Enumerable.Range(1, seconds).Reverse().Select(n => $"  {ControlMap.Fire.Name}: moving in {n}..."), countdown);
    }

    [Fact]
    public async Task BindingHelperPushesAnAxisToItsEndThenResets()
    {
        var joystick = new FakeJoystick();

        await new BindingHelper(joystick, new StringWriter(), NoDelay).PulseAsync(ControlMap.TurretYaw);

        Assert.Equal(["X=1", "reset"], joystick.Events);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task CancellingAPulseReleasesOnlyIfHeldAndCannotResetNewOutput(int cancelDuringDelay)
    {
        using var stop = new CancellationTokenSource();
        var stick = new FakeJoystick();
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int delays = 0;
        var helper = new BindingHelper(stick, TextWriter.Null,
            _ => ++delays == cancelDuringDelay ? wait.Task : Task.CompletedTask, BindingDelay.FiveSeconds);
        var pulse = helper.PulseAsync(ControlMap.Fire, stop.Token);
        stop.Cancel();
        helper.Release();
        stick.SetAxis(JoystickAxis.X, 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pulse);
        Assert.Equal(cancelDuringDelay == 1 ? ["X=1"] : new[] { "button 1 down", "reset", "X=1" }, stick.Events);
        wait.SetResult();
    }
}
