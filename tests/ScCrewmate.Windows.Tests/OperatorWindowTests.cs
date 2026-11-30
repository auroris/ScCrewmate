using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using ScCrewmate.Agent;
using ScCrewmate.Core;
using ScCrewmate.Windows;

namespace ScCrewmate.Windows.Tests;

public sealed class OperatorWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PagesUseSelectedDeviceAndPersistLiveMapping(bool startBinding)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { ExerciseWindow(startBinding); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static void ExerciseWindow(bool startBinding)
    {
        var api = new VJoyDeviceTests.FakeVJoy { ExpectedId = 6, Buttons = 8 };
        for (uint usage = 0x30; usage <= 0x37; usage++) api.Ranges[usage] = (0, 32768);
#if DEBUG
        var profile = ControlBindings.Default;
#else
        var profile = ControlBindings.DefaultRelease;
#endif
        using var device = new VJoyConnection(api, 6, profile.RequiredVJoyAxes(), profile.RequiredVJoyButtonCount());
        var gunner = new TurretGunner(device, () => default, () => true);
        var local = new LocalAgentControls(device, gunner, () => true, bindings: profile);
        int clips = 0;
        local.ClipDumpRequested += () => clips++;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var window = new OperatorWindow(device, profile, startBinding, "", () => "Auto-walk off", local, () => { },
            outputs =>
            {
                var updated = profile with { Outputs = outputs };
                local.ChangeOutputs(outputs, () => device.SaveMapping(updated, path, false));
                return updated;
            });
        try
        {
            var pages = (ListBox)window.FindName("Pages");
            Assert.Equal(startBinding ? 2 : 0, pages.SelectedIndex);
            Assert.Contains("#6", ((TextBlock)window.FindName("DeviceName")).Text);
            foreach (int page in new[] { 0, 1, 2 })
            {
                pages.SelectedIndex = page;
                Tap(VirtualKeys.Up);
                Assert.True(local.Walking);
                Tap(VirtualKeys.W);
                Assert.False(local.Walking);
                Tap(VirtualKeys.Left);
                Assert.True(local.GunnerEnabled);
                Tap(VirtualKeys.Left);
                Assert.False(local.GunnerEnabled);
                Tap(VirtualKeys.Right);
                Assert.Equal(profile.Inputs.DumpClip.HasValue ? page + 1 : 0, clips);
            }
            pages.SelectedIndex = 0;
            Assert.Equal(profile.Inputs.DumpClip.HasValue ? 4 : 3, ((StackPanel)window.FindName("HotkeyRows")).Children.Count);
            pages.SelectedIndex = 1;
            var mappingRows = (StackPanel)window.FindName("MappingRows");
            var walk = mappingRows.Children.Cast<Grid>().SelectMany(r => r.Children.OfType<ComboBox>())
                .Single(b => AutomationProperties.GetName(b) == "Walk forward");
            walk.SelectedValue = ActionBinding.VJoyButton(8);
            var save = (Button)window.FindName("SaveButton");
            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(ActionBinding.VJoyButton(8), ControlBindings.LoadFile(path).Outputs.WalkForward);
            var fire = mappingRows.Children.Cast<Grid>().SelectMany(r => r.Children.OfType<ComboBox>())
                .Single(b => AutomationProperties.GetName(b) == "Weapon Preset – Fire");
            fire.SelectedValue = ActionBinding.VJoyAxis(JoystickAxis.X);
            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains("Multiple turret actions", ((TextBlock)window.FindName("SaveMessage")).Text);
            Assert.Equal(profile.Outputs.Fire, ControlBindings.LoadFile(path).Outputs.Fire);
            local.OnKey(new(VirtualKeys.Up, true));
            local.OnKey(new(VirtualKeys.Up, false));
            Assert.Equal("button 8 True", api.Calls.Last());

            pages.SelectedIndex = 2;
            Assert.True(local.Walking);
            var buttons = (UniformGrid)window.FindName("ButtonBank");
            Assert.Equal(Enumerable.Range(1, 8).Select(n => $"Button {n}"),
                buttons.Children.Cast<Button>().Select(AutomationProperties.GetName));
            var axes = (StackPanel)window.FindName("AxisRows");
            var names = axes.Children.Cast<DockPanel>().Select(r => r.Children.OfType<StackPanel>().First())
                .SelectMany(p => p.Children.OfType<Button>()).Select(AutomationProperties.GetName);
            Assert.Equal(new[] { "X", "Y", "Z", "Rx", "Ry", "Rz", "Sl0", "Sl1" }.SelectMany(a => new[] { a + " −", a + " +" }), names);
            var delay = (ComboBox)window.FindName("DelayPicker");
            Assert.Equal(BindingDelay.None, delay.SelectedValue);
            Assert.Equal(3, delay.Items.Count);
            var pulseButton = (Button)buttons.Children[7];
            var cancel = (Button)window.FindName("CancelButton");
            pulseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(local.Walking);
            Assert.Equal(["button 8 False", "button 8 True"], api.Calls.TakeLast(2));
            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("neutral", api.Calls.Last());
            foreach (var selection in new[] { BindingDelay.ThreeSeconds, BindingDelay.FiveSeconds })
            {
                delay.SelectedValue = selection;
                Assert.Equal(selection, delay.SelectedValue);
                int callsBeforePulse = api.Calls.Count;
                pulseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(delay.IsEnabled);
                cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(callsBeforePulse, api.Calls.Count);
            }
            pulseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(buttons.IsEnabled);
            Tap(VirtualKeys.Up);
            Assert.True(local.Walking);
            pages.SelectedIndex = 0;
            Assert.Equal("button 8 True", api.Calls.Last());
        }
        finally { local.Stop(); window.Close(); File.Delete(path); }

        void Tap(int key)
        {
            local.OnKey(new(key, true));
            local.OnKey(new(key, false));
        }
    }

}
