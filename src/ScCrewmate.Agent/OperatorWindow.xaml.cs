using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScCrewmate.Core;
using ScCrewmate.Windows;

namespace ScCrewmate.Agent;

internal enum OperatorPage { Hotkeys, Mapping, Binding }

public partial class OperatorWindow : Window
{
    private readonly VJoyConnection _connection;
    private readonly LocalAgentControls _controls;
    private readonly Action _stopRecording;
    private readonly Func<OutputBindings, ControlBindings> _save;
    private readonly Func<string> _activity;
    private readonly DispatcherTimer _refresh;
    private ControlBindings _profile;
    private VJoyDevice? _shownDevice;
    private readonly ComboBox _yaw = new(), _pitch = new(), _fire = new(), _walk = new(), _target = new(), _recenter = new();
    private CancellationTokenSource? _pulse;
    private BindingHelper? _helper;
    internal int? NextDevice { get; private set; }

    internal OperatorWindow(VJoyConnection connection, ControlBindings profile, bool startBinding, string diagnostics,
        Func<string> activity, LocalAgentControls controls, Action stopRecording, Func<OutputBindings, ControlBindings> save)
    {
        InitializeComponent();
        (_connection, _profile, _activity, _controls, _stopRecording, _save) = (connection, profile, activity, controls, stopRecording, save);
        Diagnostics.Text = diagnostics;
        Diagnostics.Visibility = diagnostics.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
#if DEBUG
        AppName.Text += "  ·  Debug";
#endif
        var inputs = profile.Inputs;
        AddHotkey(KeyName(inputs.ToggleWalk), "Toggle auto-walk", "Press once to walk forward and again to stop.");
        AddHotkey(KeyName(inputs.ToggleGunner), "Toggle turret gunner", "Track the selected target, fire on green and cycle unreachable targets.");
        AddHotkey(string.Join(" / ", inputs.MovementKeys.Select(KeyCatalog.FormatVirtualKey)), "Cancel auto-walk", "Press in Star Citizen to stop walking, including while typing in game chat.");
        if (inputs.DumpClip is { } clip) AddHotkey(KeyName(clip), "Record a diagnostic clip", "Capture ten seconds of HUD frames and detailed logs.");
        AddMapping("Turret yaw", _yaw);
        AddMapping("Turret pitch", _pitch);
        AddMapping("Weapon Preset – Fire", _fire);
        AddMapping("Walk forward", _walk);
        AddMapping("Target / cycle hostile", _target);
        AddMapping("Recenter turret", _recenter);
        Choices(DelayPicker, Enum.GetValues<BindingDelay>().Select(delay =>
            new Choice<BindingDelay>(delay, $"{(int)delay} seconds")), BindingDelay.None);
        Pages.SelectedIndex = (int)(startBinding ? OperatorPage.Binding : OperatorPage.Hotkeys);
        Refresh();
        Notice.Text = $"Connected to vJoy device #{connection.Device.Id}.";
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        Closed += (_, _) => { _refresh.Stop(); CancelPulse(); };
    }

    private static string KeyName(int? key) => key is { } vk ? KeyCatalog.FormatVirtualKey(vk) : "Unassigned";
    private static string AxisName(JoystickAxis axis) => axis switch
    {
        JoystickAxis.RotationX => "Rx", JoystickAxis.RotationY => "Ry", JoystickAxis.RotationZ => "Rz",
        JoystickAxis.Slider => "Sl0", JoystickAxis.Dial => "Sl1", _ => axis.ToString(),
    };

    private static TextBlock Label(string text, double size = 14) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
    };

    private void AddHotkey(string key, string name, string detail)
    {
        var row = Row(138);
        var keyLabel = Label(key);
        keyLabel.Foreground = (Brush)FindResource("Accent");
        keyLabel.FontFamily = new FontFamily("Consolas");
        row.Children.Add(keyLabel);
        var description = new StackPanel();
        var heading = Label(name, 16);
        heading.FontWeight = FontWeights.SemiBold;
        description.Children.Add(heading);
        var note = Label(detail, 13);
        note.Foreground = (Brush)FindResource("Muted");
        description.Children.Add(note);
        Grid.SetColumn(description, 1);
        row.Children.Add(description);
        HotkeyRows.Children.Add(row);
    }

    private static Grid Row(double labelWidth)
    {
        var row = new Grid { Margin = new Thickness(0, 5, 0, 7) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        return row;
    }

    private void AddMapping(string name, ComboBox combo)
    {
        var row = Row(170);
        row.Children.Add(Label(name));
        Grid.SetColumn(combo, 1);
        System.Windows.Automation.AutomationProperties.SetName(combo, name);
        row.Children.Add(combo);
        MappingRows.Children.Add(row);
    }

    private sealed record Choice<T>(T Value, string Label);
    private static void Choices<T>(ComboBox box, IEnumerable<Choice<T>> choices, T selected)
    {
        box.DisplayMemberPath = "Label";
        box.SelectedValuePath = "Value";
        box.ItemsSource = choices.ToArray();
        box.SelectedValue = selected;
    }

    private void Refresh()
    {
        var device = _connection.Device;
        if (!ReferenceEquals(device, _shownDevice))
        {
            CancelPulse();
            _shownDevice = device;
            DeviceName.Text = $"SC Crewmate  ·  vJoy #{device.Id}";
            FillMappings(device);
            DrawDevice(device);
        }
        bool connected = _connection.Connected;
        SaveButton.IsEnabled = connected;
        MappingRows.IsEnabled = connected;
        DelayPicker.IsEnabled = AxisRows.IsEnabled = ButtonBank.IsEnabled = connected && _pulse is null;
        CancelButton.Visibility = _pulse is not null ? Visibility.Visible : Visibility.Collapsed;
        DeviceLight.Fill = connected ? (Brush)FindResource("Accent") : Brushes.DarkOrange;
        Activity.Text = _activity();
    }

    private void FillMappings(VJoyDevice device)
    {
        var axes = device.Axes.Order().ToArray();
        var steering = axes.SelectMany(a => new[] { new Choice<AxisBinding>(new(a), AxisName(a)),
            new Choice<AxisBinding>(new(a, true), $"{AxisName(a)}  ·  inverted") }).ToArray();
        var o = _profile.Outputs;
        Choices(_yaw, steering, o.TurretYaw);
        Choices(_pitch, steering, o.TurretPitch);
        var actions = Enumerable.Range(1, device.ButtonCount)
            .Select(b => new Choice<ActionBinding>(ActionBinding.VJoyButton(b), $"Button {b}"))
            .Concat(axes.SelectMany(a => new[] { new Choice<ActionBinding>(ActionBinding.VJoyAxis(a, -1), $"{AxisName(a)} −"),
                new Choice<ActionBinding>(ActionBinding.VJoyAxis(a), $"{AxisName(a)} +") }))
            .Concat(KeyCatalog.KeyboardOutputs.Concat(new[] { o.Fire, o.WalkForward, o.TargetHostile, o.RecenterTurret }.Where(b => b.IsKeyboard))
                .Distinct().Select(b => new Choice<ActionBinding>(b, $"Keyboard  ·  {b.KeyName}"))).ToArray();
        Choices(_fire, actions, o.Fire);
        Choices(_walk, actions, o.WalkForward);
        Choices(_target, actions, o.TargetHostile);
        Choices(_recenter, actions, o.RecenterTurret);
    }

    private void SaveMapping(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_yaw.SelectedValue is not AxisBinding || _pitch.SelectedValue is not AxisBinding ||
                _fire.SelectedValue is not ActionBinding || _walk.SelectedValue is not ActionBinding ||
                _target.SelectedValue is not ActionBinding || _recenter.SelectedValue is not ActionBinding)
                throw new FormatException("Choose an output for each action.");
            var outputs = new OutputBindings
            {
                TurretYaw = (AxisBinding)_yaw.SelectedValue, TurretPitch = (AxisBinding)_pitch.SelectedValue,
                Fire = (ActionBinding)_fire.SelectedValue, WalkForward = (ActionBinding)_walk.SelectedValue,
                TargetHostile = (ActionBinding)_target.SelectedValue, RecenterTurret = (ActionBinding)_recenter.SelectedValue,
            };
            ControlBindings.ValidateOutputs(outputs);
            _profile = _save(outputs);
            DrawDevice(_connection.Device);
            SaveMessage.Text = "Saved and applied.";
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            SaveMessage.Text = error.Message;
        }
    }

    private void DrawDevice(VJoyDevice device)
    {
        AxisRows.Children.Clear();
        ButtonBank.Children.Clear();
        ButtonLegend.Children.Clear();
        var assigned = _profile.VJoyControlsForBindingHelper();
        foreach (var axis in device.Axes.Order())
        {
            var panel = new DockPanel { Margin = new Thickness(0, 2, 0, 3) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var name = AxisName(axis);
            buttons.Children.Add(PulseButton("−", new GameControl(name, $"{name} −", Axis: axis, Direction: -1)));
            var travel = new Grid { Width = 42, Margin = new Thickness(3, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
            travel.Children.Add(new Border { Background = (Brush)FindResource("Muted"), Height = 1, VerticalAlignment = VerticalAlignment.Center });
            travel.Children.Add(new Border { Background = (Brush)FindResource("Accent"), Width = 3, Height = 9 });
            buttons.Children.Add(travel);
            buttons.Children.Add(PulseButton("+", new GameControl(name, $"{name} +", Axis: axis)));
            DockPanel.SetDock(buttons, Dock.Right);
            panel.Children.Add(buttons);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(Label(name));
            var mappings = assigned.Where(c => c.Axis == axis).Select(c => c.Id switch
            {
                "turret-yaw" => "Turret yaw", "turret-pitch" => "Turret pitch",
                _ => $"{c.Name} {(c.Direction < 0 ? "−" : "+")}",
            });
            var annotation = string.Join(" / ", mappings);
            if (annotation.Length > 0) labels.Children.Add(SmallLabel(annotation));
            panel.Children.Add(labels);
            AxisRows.Children.Add(panel);
        }
        for (int b = 1; b <= device.ButtonCount; b++)
        {
            var control = new GameControl($"button-{b}", $"Button {b}", Button: b);
            ButtonBank.Children.Add(PulseButton(b.ToString(), control));
            var names = assigned.Where(c => c.Button == b).Select(c => c.Name);
            var annotation = string.Join(" / ", names);
            if (annotation.Length > 0) ButtonLegend.Children.Add(SmallLabel($"{b}   {annotation}"));
        }
    }

    private TextBlock SmallLabel(string text)
    {
        var label = Label(text, 12);
        label.Foreground = (Brush)FindResource("Muted");
        return label;
    }

    private Button PulseButton(string caption, GameControl control)
    {
        var button = new Button { Content = caption, MinWidth = 35, Margin = new Thickness(2), ToolTip = control.Name };
        System.Windows.Automation.AutomationProperties.SetName(button, control.Name);
        button.Click += async (_, _) => await PulseAsync(control);
        return button;
    }

    private async Task PulseAsync(GameControl control)
    {
        if (_pulse is not null || !_connection.Connected || Pages.SelectedIndex != (int)OperatorPage.Binding) return;
        using var cancellation = new CancellationTokenSource();
        _pulse = cancellation;
        var device = _connection.Device;
        var startDelay = (BindingDelay)DelayPicker.SelectedValue;
        var helper = new BindingHelper(device, new StatusWriter(message =>
            Dispatcher.InvokeAsync(() => { if (_pulse == cancellation) PulseMessage.Text = message.Trim(); })),
            startDelay: startDelay);
        _helper = helper;
        Refresh();
        try
        {
            _stopRecording();
            var pulse = _controls.SendBindingPulseAsync(helper, control, cancellation);
            if (await Task.WhenAny(device.Disconnected, pulse) == device.Disconnected) cancellation.Cancel();
            await pulse;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is VJoyOutputException or ObjectDisposedException) { Notice.Text = error.Message; }
        finally
        {
            if (_pulse == cancellation)
            {
                _pulse = null;
                _helper = null;
                PulseMessage.Text = cancellation.IsCancellationRequested ? "Binding cancelled." : $"{control.Name} finished.";
                Refresh();
            }
        }
    }

    private sealed class StatusWriter(Action<string> report) : StringWriter
    {
        public override void WriteLine(string? value) => report(value ?? "");
    }

    private void CancelBinding(object sender, RoutedEventArgs e)
    {
        CancelPulse();
        PulseMessage.Text = "Binding cancelled.";
        Refresh();
    }

    private void CancelPulse()
    {
        var pulse = _pulse;
        _pulse = null;
        pulse?.Cancel();
        try { _helper?.Release(); }
        catch (VJoyOutputException error) { Notice.Text = error.Message; }
        _helper = null;
        PulseMessage.Text = "";
    }

    internal void Report(string message) => Dispatcher.InvokeAsync(() => Notice.Text = message);

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Pages || Pages.SelectedIndex < 0) return;
        var page = (OperatorPage)Pages.SelectedIndex;
        CancelPulse();
        Hotkeys.Visibility = page == OperatorPage.Hotkeys ? Visibility.Visible : Visibility.Collapsed;
        Mapping.Visibility = page == OperatorPage.Mapping ? Visibility.Visible : Visibility.Collapsed;
        Binding.Visibility = page == OperatorPage.Binding ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    private void OnPageKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        int page = e.Key switch { Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1, Key.D3 or Key.NumPad3 => 2, _ => -1 };
        if (page < 0) return;
        Pages.SelectedIndex = page;
        e.Handled = true;
    }

    private void StopAll(object sender, RoutedEventArgs e)
    {
        try { _controls.Disarm(); _stopRecording(); }
        catch (VJoyOutputException error) { Notice.Text = error.Message; }
    }

    private void ChangeDevice(object sender, RoutedEventArgs e)
    {
        CancelPulse();
        try { _controls.SetChoosingDevice(true); _stopRecording(); }
        catch (VJoyOutputException error) { Notice.Text = error.Message; }
        var selected = DevicePicker.Choose(_connection.Device.Id, this);
        if (selected.HasValue && selected != _connection.Device.Id)
        {
            NextDevice = selected;
            Close();
        }
        else _controls.SetChoosingDevice(false);
    }
}
