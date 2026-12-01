using StarCitizen.Crewmate.Windows;

namespace StarCitizen.Crewmate.Windows.Tests;

public class VJoyDriverTests
{
    [Fact]
    public async Task MissingDeviceUsesTheBundledInstallerThenOnlyTogglesTheInstalledInstance()
    {
        const string id = @"ROOT\HIDCLASS\0099";
        VJoyDriverNode[] nodes = [];
        List<string> calls = [];
        Task<int> Run(string path, string[] args)
        {
            calls.Add(Path.GetFileName(path));
            if (calls.Count == 1)
            {
                Assert.Equal(VJoyDriver.InstallerName, Path.GetFileName(path));
                Assert.Contains("/NORESTART", args);
                nodes = [new(id, false)];
            }
            else
            {
                Assert.Equal(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), path);
                bool disable = calls.Count == 2;
                Assert.Equal([disable ? "/disable-device" : "/enable-device", id], args);
                nodes = [new(id, disable)];
            }
            return Task.FromResult(0);
        }

        foreach (var action in new[] { VJoyDriverAction.Enable, VJoyDriverAction.Disable, VJoyDriverAction.Enable })
            await VJoyDriver.ChangeAsync(action, () => nodes, Run, AppContext.BaseDirectory);
        Assert.Equal([VJoyDriver.InstallerName, "pnputil.exe", "pnputil.exe"], calls);
        Assert.False(Assert.Single(nodes).Disabled);
    }

    [Fact]
    public async Task NoDeviceToDisableDoesNotRequestElevation()
    {
        var status = await VJoyDriver.ChangeAsync(VJoyDriverAction.Disable, () => [],
            (_, _) => throw new InvalidOperationException("Unexpected elevation"), AppContext.BaseDirectory);
        Assert.Contains("not installed", status);
    }

    [Fact]
    public async Task ReportedSuccessRequiresWindowsToConfirmTheNewState()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => VJoyDriver.ChangeAsync(VJoyDriverAction.Enable,
            () => [new("device", true)], (_, _) => Task.FromResult(0), AppContext.BaseDirectory));
    }

    [Fact]
    public void DisabledDeviceIsNeverOpenedAndAnIncompleteJoystickCanReconnect()
    {
        var api = new VJoyDeviceTests.FakeVJoy();
        api.Ranges.Remove(0x31);
        bool enabled = false;
        using var connection = new VJoyConnection(api, 1, [], 0, () => enabled);
        Assert.Null(connection.Current);
        Assert.Empty(api.Calls);
        connection.PauseAcquisition();
        enabled = true;
        connection.ResumeAcquisition();
        Assert.True(connection.Connected);
        Assert.DoesNotContain(StarCitizen.Crewmate.Core.JoystickAxis.Y, connection.Device.Axes);
        connection.PauseAcquisition();
        Assert.Null(connection.Current);
        Assert.Equal("relinquish", api.Calls.Last());
    }
}
