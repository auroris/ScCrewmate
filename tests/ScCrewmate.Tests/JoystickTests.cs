using ScCrewmate.Core;

namespace ScCrewmate.Tests;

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

    [Theory]
    [InlineData(RemoteCommand.TargetNearest, "button 4 down,button 4 up")]
    [InlineData(RemoteCommand.TargetUnderCursor, "button 2 down,button 2 up")]
    [InlineData(RemoteCommand.Untarget, "button 3 down,button 3 up")]
    public async Task JoystickTargetingTapsTheMappedButton(RemoteCommand action, string expected)
    {
        var joystick = new FakeJoystick();

        await new JoystickTargeting(joystick, NoDelay).TapAsync(action);

        Assert.Equal(expected, string.Join(",", joystick.Events));
    }

    [Fact]
    public async Task ReceiverUsesWhicheverTargetingOutputItIsGiven()
    {
        var joystick = new FakeJoystick();
        var receiver = new KeyMirrorReceiver(
            new JoystickTargeting(joystick, NoDelay), new FakeForeground(), WindowMatcher.Parse("Star Citizen"))
        {
            Active = true,
        };

        Assert.True(await receiver.HandleAsync(RemoteCommand.Untarget));

        Assert.Equal(["button 3 down", "button 3 up"], joystick.Events);
    }

    [Fact]
    public void ControlMapGivesEachControlItsOwnAxisOrButton()
    {
        Assert.All(ControlMap.All, control => Assert.True(control.Axis is null != control.Button is null));
        Assert.Equal(ControlMap.All.Count, ControlMap.All.Select(control => control.Describe()).Distinct().Count());
        Assert.Equal(ControlMap.All.Count, ControlMap.All.Select(control => control.Id).Distinct().Count());
        Assert.Equal(5, ControlMap.ButtonCount);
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

    [Fact]
    public async Task BindingHelperHoldsAButtonThenResets()
    {
        var joystick = new FakeJoystick();
        var output = new StringWriter();
        var waits = new List<TimeSpan>();
        var helper = new BindingHelper(joystick, output, wait =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        await helper.PulseAsync(ControlMap.Fire);

        Assert.Equal(["button 1 down", "reset"], joystick.Events);
        Assert.Equal(6, waits.Count);
        Assert.Equal(BindingHelper.PulseLength, waits[^1]);
        Assert.Contains("moving in 5...", output.ToString());
    }

    [Fact]
    public async Task BindingHelperPushesAnAxisToItsEndThenResets()
    {
        var joystick = new FakeJoystick();

        await new BindingHelper(joystick, new StringWriter(), NoDelay).PulseAsync(ControlMap.TurretYaw);

        Assert.Equal(["X=1", "reset"], joystick.Events);
    }

    [Fact]
    public void BindingHelperListsEveryControl()
    {
        var output = new StringWriter();

        new BindingHelper(new FakeJoystick(), output).List();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ControlMap.All.Count, lines.Length);
        Assert.Contains("[6] Turret yaw (left / right)", lines[5]);
        Assert.EndsWith("X axis", lines[5]);
    }
}
