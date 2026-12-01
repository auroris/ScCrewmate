using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace StarCitizen.Crewmate.Core;

/// <summary>One destination kind for a remappable binary (hold or tap) game action.</summary>
public enum ActionOutputKind
{
    VJoyButton,
    VJoyAxis,
    Keyboard,
    MouseLeft,
    Unavailable,
}

/// <summary>
/// Maps a continuous turret axis (yaw or pitch) to a vJoy axis with optional inversion.
/// Config syntax: <c>vjoy:axis:X</c>, <c>vjoy:axis:Y-</c>, or <c>RotationZ+</c>.
/// </summary>
public readonly record struct AxisBinding(JoystickAxis Axis, bool Invert = false)
{
    public double Apply(double value) => value == 0 ? 0 : (Invert ? -value : value);

    public string ToConfigString() => $"vjoy:axis:{Axis}{(Invert ? "-" : "")}";

    public string Describe() => Invert ? $"vJoy {Axis} axis (inverted)" : $"vJoy {Axis} axis";

    public static AxisBinding Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Axis binding cannot be empty.");

        var span = text.Trim();
        if (span.StartsWith("vjoy:axis:", StringComparison.OrdinalIgnoreCase))
            span = span["vjoy:axis:".Length..];
        else if (span.StartsWith("axis:", StringComparison.OrdinalIgnoreCase))
            span = span["axis:".Length..];

        bool invert = false;
        if (span.EndsWith('-'))
        {
            invert = true;
            span = span[..^1];
        }
        else if (span.EndsWith('+'))
        {
            span = span[..^1];
        }

        if (!Enum.TryParse<JoystickAxis>(span, ignoreCase: true, out var axis) ||
            !string.Equals(span, Enum.GetName(axis), StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"Unknown vJoy axis '{text}'. Valid axes: {string.Join(", ", Enum.GetNames<JoystickAxis>())}.");

        return new AxisBinding(axis, invert);
    }
}

/// <summary>
/// Maps a binary game action (fire, walk forward, target hostile, recenter turret) to either
/// a vJoy button, a vJoy axis direction, or a keyboard key.
/// Config syntax: <c>vjoy:button:1</c>, <c>vjoy:axis:Y+</c>, <c>vjoy:axis:Z-</c>, <c>key:5</c>, <c>key:C</c>, or <c>key:scan:0x2E</c>.
/// </summary>
public readonly record struct ActionBinding
{
    public ActionOutputKind Kind { get; init; }
    public int Button { get; init; }
    public JoystickAxis Axis { get; init; }
    public double AxisDirection { get; init; }
    public ushort ScanCode { get; init; }
    public string KeyName { get; init; }

    public bool IsVJoy => Kind is ActionOutputKind.VJoyButton or ActionOutputKind.VJoyAxis;
    public bool IsKeyboard => Kind == ActionOutputKind.Keyboard;

    public static ActionBinding MouseLeft => new() { Kind = ActionOutputKind.MouseLeft, KeyName = "" };

    public static ActionBinding VJoyButton(int button)
    {
        if (button is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(button), "vJoy button numbers must be between 1 and 128.");
        return new ActionBinding { Kind = ActionOutputKind.VJoyButton, Button = button, KeyName = "" };
    }

    public static ActionBinding VJoyAxis(JoystickAxis axis, double direction = 1)
    {
        double dir = direction < 0 ? -1 : 1;
        return new ActionBinding { Kind = ActionOutputKind.VJoyAxis, Axis = axis, AxisDirection = dir, KeyName = "" };
    }

    public static ActionBinding Keyboard(ushort scanCode, string? keyName = null)
    {
        if (scanCode == 0)
            throw new ArgumentOutOfRangeException(nameof(scanCode), "Keyboard scan code cannot be zero.");
        string label = string.IsNullOrWhiteSpace(keyName) ? KeyCatalog.FormatScanCode(scanCode) : keyName;
        return new ActionBinding { Kind = ActionOutputKind.Keyboard, ScanCode = scanCode, KeyName = label };
    }

    public string ToConfigString() => Kind switch
    {
        ActionOutputKind.VJoyButton => $"vjoy:button:{Button}",
        ActionOutputKind.VJoyAxis => $"vjoy:axis:{Axis}{(AxisDirection < 0 ? "-" : "+")}",
        ActionOutputKind.Keyboard => $"key:{KeyName}",
        ActionOutputKind.MouseLeft => "mouse:left",
        _ => throw new InvalidOperationException(),
    };

    public string Describe() => Kind switch
    {
        ActionOutputKind.VJoyButton => $"vJoy button {Button}",
        ActionOutputKind.VJoyAxis => $"vJoy {Axis} axis ({(AxisDirection < 0 ? "-" : "+")})",
        ActionOutputKind.Keyboard => $"key {KeyName}",
        ActionOutputKind.MouseLeft => "left mouse button",
        ActionOutputKind.Unavailable => "unavailable (fallback already bound)",
        _ => throw new InvalidOperationException(),
    };

    public static ActionBinding Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Action binding cannot be empty.");

        var trimmed = text.Trim();
        if (trimmed.StartsWith("vjoy:button:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("vjoy:btn:", StringComparison.OrdinalIgnoreCase))
        {
            var numberText = trimmed[(trimmed.LastIndexOf(':') + 1)..];
            if (!int.TryParse(numberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int button) || button is < 1 or > 128)
                throw new FormatException($"Invalid vJoy button '{text}'. Expected vjoy:button:<1..128>.");
            return VJoyButton(button);
        }

        if (trimmed.StartsWith("vjoy:axis:", StringComparison.OrdinalIgnoreCase))
        {
            var axis = AxisBinding.Parse(trimmed);
            return VJoyAxis(axis.Axis, axis.Apply(1));
        }

        if (trimmed.Equals("mouse:left", StringComparison.OrdinalIgnoreCase)) return MouseLeft;

        if (trimmed.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
        {
            var keyText = trimmed["key:".Length..];
            var (scanCode, canonical) = KeyCatalog.ParseScanCode(keyText);
            return Keyboard(scanCode, canonical);
        }

        throw new FormatException(
            $"Invalid output binding '{text}'. Use 'vjoy:button:<1..128>', 'vjoy:axis:<Axis>[+|-]', 'mouse:left', or 'key:<KeyName>'.");
    }
}

/// <summary>Routes remapped binary actions to either vJoy or the Windows keyboard sender.</summary>
public sealed class ActionOutput(IJoystickOutput? joystick, IKeyboardOutput? keyboard)
{
    public void Set(ActionBinding binding, bool active)
    {
        switch (binding.Kind)
        {
            case ActionOutputKind.VJoyButton:
                if (joystick is null) throw new InvalidOperationException($"vJoy output is required for {binding.Describe()}.");
                joystick.SetButton(binding.Button, active);
                break;
            case ActionOutputKind.VJoyAxis:
                if (joystick is null) throw new InvalidOperationException($"vJoy output is required for {binding.Describe()}.");
                joystick.SetAxis(binding.Axis, active ? binding.AxisDirection : 0);
                break;
            case ActionOutputKind.Unavailable:
                break;
            case ActionOutputKind.MouseLeft:
                if (keyboard is not IMouseOutput mouse) throw new InvalidOperationException("Mouse output is unavailable.");
                mouse.SetLeftButton(active);
                break;
            case ActionOutputKind.Keyboard:
                if (keyboard is null) throw new InvalidOperationException($"Keyboard output is required for {binding.Describe()}.");
                if (active) keyboard.KeyDown(binding.ScanCode);
                else keyboard.KeyUp(binding.ScanCode);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(binding));
        }
    }
}

/// <summary>Keyboard keys the agent listens for from the user.</summary>
public sealed record InputBindings
{
    public int? ToggleWalk { get; init; } = VirtualKeys.Up;
    public int? ToggleGunner { get; init; } = VirtualKeys.Left;
    public int? DumpClip { get; init; } = VirtualKeys.Right;
    public IReadOnlyList<int> WalkCancel { get; init; } = [VirtualKeys.W, VirtualKeys.A, VirtualKeys.S, VirtualKeys.D];
    public IEnumerable<int> MovementKeys => new[] { VirtualKeys.W, VirtualKeys.A, VirtualKeys.S, VirtualKeys.D }.Concat(WalkCancel).Distinct();
}

public sealed record OutputBindings
{
    public bool HasAimAxes(IReadOnlyCollection<JoystickAxis> axes) =>
        axes.Contains(TurretYaw.Axis) && axes.Contains(TurretPitch.Axis);

    // Resolve only the missing controls. Keep the saved joystick profile for reconnection.
    public OutputBindings WithFallbacks(IReadOnlyCollection<JoystickAxis> axes, int buttons)
    {
        ActionBinding Resolve(ActionBinding binding, ActionBinding fallback) => binding.Kind switch
        {
            ActionOutputKind.VJoyAxis when !axes.Contains(binding.Axis) => fallback,
            ActionOutputKind.VJoyButton when binding.Button > buttons => fallback,
            _ => binding,
        };
        // An automatic action must never press a key already assigned to a different turret action.
        ActionBinding TurretFallback(ActionBinding binding, ActionBinding fallback)
        {
            var resolved = Resolve(binding, fallback);
            if (binding == resolved) return resolved;
            bool OccupiesFallback(ActionBinding other) => other.Kind == fallback.Kind && other.ScanCode == fallback.ScanCode;
            if (OccupiesFallback(Fire) || OccupiesFallback(TargetHostile) || OccupiesFallback(RecenterTurret))
                return new ActionBinding { Kind = ActionOutputKind.Unavailable, KeyName = "" };
            return resolved;
        }
        return this with
        {
            Fire = TurretFallback(Fire, ActionBinding.MouseLeft),
            WalkForward = Resolve(WalkForward, ActionBinding.Keyboard(ScanCodes.W, "W")),
            TargetHostile = TurretFallback(TargetHostile, ActionBinding.Keyboard(ScanCodes.D5, "5")),
            RecenterTurret = TurretFallback(RecenterTurret, ActionBinding.Keyboard(ScanCodes.C, "C")),
        };
    }

    public AxisBinding TurretYaw { get; init; } = new(JoystickAxis.X);
    public AxisBinding TurretPitch { get; init; } = new(JoystickAxis.Y);
    public ActionBinding Fire { get; init; } = ActionBinding.VJoyButton(1);
    public ActionBinding WalkForward { get; init; } = ActionBinding.VJoyAxis(JoystickAxis.Y, +1);
    public ActionBinding TargetHostile { get; init; } = ActionBinding.Keyboard(ScanCodes.D5, "5");
    public ActionBinding RecenterTurret { get; init; } = ActionBinding.Keyboard(ScanCodes.C, "C");
}

/// <summary>Complete remappable input and output control profile for Star Citizen Crewmate.</summary>
public sealed record ControlBindings
{
    public InputBindings Inputs { get; init; } = new();
    public OutputBindings Outputs { get; init; } = new();

    public static ControlBindings Default { get; } = new();

    public static ControlBindings DefaultRelease { get; } = new()
    {
        Inputs = new InputBindings { DumpClip = null },
    };

    /// <summary>All vJoy axes referenced by the configured outputs, in deterministic order.</summary>
    public IReadOnlyList<JoystickAxis> RequiredVJoyAxes()
    {
        List<JoystickAxis> axes = [];
        void Add(JoystickAxis axis)
        {
            if (!axes.Contains(axis)) axes.Add(axis);
        }
        Add(Outputs.TurretYaw.Axis);
        Add(Outputs.TurretPitch.Axis);
        foreach (var action in AllActions())
        {
            if (action.Kind == ActionOutputKind.VJoyAxis) Add(action.Axis);
        }
        return axes;
    }

    /// <summary>Highest vJoy button number referenced by the configured outputs (0 if none).</summary>
    public int RequiredVJoyButtonCount() =>
        AllActions().Where(a => a.Kind == ActionOutputKind.VJoyButton).Select(a => a.Button).DefaultIfEmpty(0).Max();

    /// <summary>All keyboard scan codes referenced by the configured outputs.</summary>
    public IReadOnlyList<ushort> KeyboardScanCodes() =>
        [.. AllActions().Where(a => a.IsKeyboard).Select(a => a.ScanCode).Distinct()];

    /// <summary>Builds the list of vJoy controls for the interactive <see cref="BindingHelper"/>.</summary>
    public IReadOnlyList<GameControl> VJoyControlsForBindingHelper()
    {
        List<GameControl> controls = [];

        void AddAction(string id, string name, ActionBinding binding)
        {
            if (binding.Kind == ActionOutputKind.VJoyButton)
                controls.Add(new GameControl(id, name, Button: binding.Button));
            else if (binding.Kind == ActionOutputKind.VJoyAxis)
                controls.Add(new GameControl(id, name, Axis: binding.Axis, Direction: binding.AxisDirection));
        }

        AddAction("fire", "Weapon Preset - Fire", Outputs.Fire);
        controls.Add(new GameControl("turret-yaw", "Turret yaw (left / right)", Axis: Outputs.TurretYaw.Axis,
            Direction: Outputs.TurretYaw.Invert ? -1 : 1));
        controls.Add(new GameControl("turret-pitch", "Turret pitch (up / down)", Axis: Outputs.TurretPitch.Axis,
            Direction: Outputs.TurretPitch.Invert ? -1 : 1));

        AddAction("walk-forward", "On-foot Move Forward", Outputs.WalkForward);

        AddAction("target-hostile", "Target / cycle nearest hostile", Outputs.TargetHostile);
        AddAction("recenter-turret", "Recenter turret", Outputs.RecenterTurret);
        return controls;
    }

    private IEnumerable<ActionBinding> AllActions()
    {
        yield return Outputs.Fire;
        yield return Outputs.WalkForward;
        yield return Outputs.TargetHostile;
        yield return Outputs.RecenterTurret;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Loads control bindings from JSON, keeping defaults for any omitted fields.</summary>
    public static ControlBindings LoadJson(string json, bool allowDumpClip = true)
    {
        var dto = JsonSerializer.Deserialize<ControlBindingsDto>(json, JsonOptions)
            ?? throw new FormatException("Controls file is empty.");

        var defaults = allowDumpClip ? Default : DefaultRelease;
        var inputs = defaults.Inputs;
        if (dto.Inputs is { } i)
        {
            inputs = new InputBindings
            {
                ToggleWalk = i.HasToggleWalk ? ParseOptionalVirtualKey(i.ToggleWalk) : inputs.ToggleWalk,
                ToggleGunner = i.HasToggleGunner ? ParseOptionalVirtualKey(i.ToggleGunner) : inputs.ToggleGunner,
                DumpClip = allowDumpClip
                    ? (i.HasDumpClip ? ParseOptionalVirtualKey(i.DumpClip) : inputs.DumpClip)
                    : null,
                WalkCancel = i.WalkCancel is not null
                    ? [.. i.WalkCancel.Select(KeyCatalog.ParseVirtualKey)]
                    : inputs.WalkCancel,
            };
        }

        var outputs = defaults.Outputs;
        if (dto.Outputs is { } o)
        {
            outputs = new OutputBindings
            {
                TurretYaw = o.TurretYaw is not null ? AxisBinding.Parse(o.TurretYaw) : outputs.TurretYaw,
                TurretPitch = o.TurretPitch is not null ? AxisBinding.Parse(o.TurretPitch) : outputs.TurretPitch,
                Fire = o.Fire is not null ? ActionBinding.Parse(o.Fire) : outputs.Fire,
                WalkForward = o.WalkForward is not null ? ActionBinding.Parse(o.WalkForward) : outputs.WalkForward,
                TargetHostile = o.TargetHostile is not null ? ActionBinding.Parse(o.TargetHostile) : outputs.TargetHostile,
                RecenterTurret = o.RecenterTurret is not null ? ActionBinding.Parse(o.RecenterTurret) : outputs.RecenterTurret,
            };
        }

        ValidateOutputs(outputs);
        int?[] shortcuts = [inputs.ToggleWalk, inputs.ToggleGunner, inputs.DumpClip];
        var duplicate = shortcuts.OfType<int>().Concat(inputs.MovementKeys).GroupBy(k => k).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new FormatException($"Multiple input actions use {KeyCatalog.FormatVirtualKey(duplicate.Key)}. Assign each a separate key.");
        return new ControlBindings { Inputs = inputs, Outputs = outputs };
    }

    public static void ValidateOutputs(OutputBindings outputs)
    {
        // Walking and turret operation are mutually exclusive, so walking may share any turret output.
        ActionBinding[] turretOutputs = [ActionBinding.VJoyAxis(outputs.TurretYaw.Axis),
            ActionBinding.VJoyAxis(outputs.TurretPitch.Axis), outputs.Fire, outputs.TargetHostile, outputs.RecenterTurret];
        var shared = turretOutputs.GroupBy(b => (b.Kind, b.Axis, b.Button, b.ScanCode)).FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            throw new FormatException($"Multiple turret actions use {shared.First().Describe()}. Assign each a separate control.");
    }

    public static ControlBindings LoadFile(string path, bool allowDumpClip = true) =>
        LoadJson(File.ReadAllText(path), allowDumpClip);

    /// <summary>Replace the output mapping atomically, preserving inputs shared by Release and Debug.</summary>
    public void SaveOutputs(string path, bool debug)
    {
        ValidateOutputs(Outputs);
        var options = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        string json = ToJson(debug);
        if (File.Exists(path))
        {
            var document = JsonNode.Parse(File.ReadAllText(path), options,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new FormatException("The controls file must contain a JSON object.");
            document["outputs"] = JsonNode.Parse(json)!["outputs"]!.DeepClone();
            json = document.ToJsonString(JsonOptions);
        }
        LoadJson(json, debug);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json + Environment.NewLine);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Serializes this control profile to readable JSON.</summary>
    public string ToJson(bool includeDumpClip = true)
    {
        var payload = new Dictionary<string, object>
        {
            ["inputs"] = BuildInputMap(includeDumpClip),
            ["outputs"] = new Dictionary<string, string>
            {
                ["turretYaw"] = Outputs.TurretYaw.ToConfigString(),
                ["turretPitch"] = Outputs.TurretPitch.ToConfigString(),
                ["fire"] = Outputs.Fire.ToConfigString(),
                ["walkForward"] = Outputs.WalkForward.ToConfigString(),
                ["targetHostile"] = Outputs.TargetHostile.ToConfigString(),
                ["recenterTurret"] = Outputs.RecenterTurret.ToConfigString(),
            },
        };
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private Dictionary<string, object?> BuildInputMap(bool includeDumpClip)
    {
        var map = new Dictionary<string, object?>
        {
            ["toggleWalk"] = Inputs.ToggleWalk is { } tw ? KeyCatalog.FormatVirtualKey(tw) : null,
            ["toggleGunner"] = Inputs.ToggleGunner is { } tg ? KeyCatalog.FormatVirtualKey(tg) : null,
        };
        if (includeDumpClip)
            map["dumpClip"] = Inputs.DumpClip is { } dc ? KeyCatalog.FormatVirtualKey(dc) : null;
        map["walkCancel"] = Inputs.WalkCancel.Select(KeyCatalog.FormatVirtualKey).ToArray();

        return map;
    }

    private static int? ParseOptionalVirtualKey(string? text) =>
        string.IsNullOrWhiteSpace(text) || text.Equals("none", StringComparison.OrdinalIgnoreCase)
            ? null
            : KeyCatalog.ParseVirtualKey(text);

    private sealed class ControlBindingsDto
    {
        public InputBindingsDto? Inputs { get; set; }
        public OutputBindingsDto? Outputs { get; set; }
        // Accept retired fields in existing profiles. They have no runtime behavior.
        public JsonElement? Console { get; set; }
    }

    private sealed class InputBindingsDto
    {
        private string? _toggleWalk, _toggleGunner, _dumpClip;
        public bool HasToggleWalk { get; private set; }
        public bool HasToggleGunner { get; private set; }
        public bool HasDumpClip { get; private set; }

        public string? ToggleWalk { get => _toggleWalk; set { _toggleWalk = value; HasToggleWalk = true; } }
        public string? ToggleGunner { get => _toggleGunner; set { _toggleGunner = value; HasToggleGunner = true; } }
        public string? DumpClip { get => _dumpClip; set { _dumpClip = value; HasDumpClip = true; } }
        public string[]? WalkCancel { get; set; }
        public JsonElement? ChatToggle { get; set; }
        public JsonElement? ChatClose { get; set; }
    }

    private sealed class OutputBindingsDto
    {
        public string? TurretYaw { get; set; }
        public string? TurretPitch { get; set; }
        public string? Fire { get; set; }
        public string? WalkForward { get; set; }
        public string? TargetHostile { get; set; }
        public string? RecenterTurret { get; set; }
    }
}

/// <summary>Maps human-readable key names to Windows virtual-key codes and PS/2 Set 1 hardware scan codes.</summary>
public static class KeyCatalog
{
    private readonly record struct KeyEntry(string Name, int VirtualKey, ushort ScanCode, params string[] Aliases);

    private static readonly KeyEntry[] Entries =
    [
        // Letters
        new("A", 0x41, 0x1E), new("B", 0x42, 0x30), new("C", 0x43, 0x2E), new("D", 0x44, 0x20),
        new("E", 0x45, 0x12), new("F", 0x46, 0x21), new("G", 0x47, 0x22), new("H", 0x48, 0x23),
        new("I", 0x49, 0x17), new("J", 0x4A, 0x24), new("K", 0x4B, 0x25), new("L", 0x4C, 0x26),
        new("M", 0x4D, 0x32), new("N", 0x4E, 0x31), new("O", 0x4F, 0x18), new("P", 0x50, 0x19),
        new("Q", 0x51, 0x10), new("R", 0x52, 0x13), new("S", 0x53, 0x1F), new("T", 0x54, 0x14),
        new("U", 0x55, 0x16), new("V", 0x56, 0x2F), new("W", 0x57, 0x11), new("X", 0x58, 0x2D),
        new("Y", 0x59, 0x15), new("Z", 0x5A, 0x2C),
        // Top-row digits
        new("1", 0x31, 0x02, "D1"), new("2", 0x32, 0x03, "D2"), new("3", 0x33, 0x04, "D3"),
        new("4", 0x34, 0x05, "D4"), new("5", 0x35, 0x06, "D5"), new("6", 0x36, 0x07, "D6"),
        new("7", 0x37, 0x08, "D7"), new("8", 0x38, 0x09, "D8"), new("9", 0x39, 0x0A, "D9"),
        new("0", 0x30, 0x0B, "D0"),
        // Function keys
        new("F1", 0x70, 0x3B), new("F2", 0x71, 0x3C), new("F3", 0x72, 0x3D), new("F4", 0x73, 0x3E),
        new("F5", 0x74, 0x3F), new("F6", 0x75, 0x40), new("F7", 0x76, 0x41), new("F8", 0x77, 0x42),
        new("F9", 0x78, 0x43), new("F10", 0x79, 0x44), new("F11", 0x7A, 0x57), new("F12", 0x7B, 0x58),
        new("F13", 0x7C, 0x64), new("F14", 0x7D, 0x65), new("F15", 0x7E, 0x66), new("F16", 0x7F, 0x67),
        new("F17", 0x80, 0x68), new("F18", 0x81, 0x69), new("F19", 0x82, 0x6A), new("F20", 0x83, 0x6B),
        new("F21", 0x84, 0x6C), new("F22", 0x85, 0x6D), new("F23", 0x86, 0x6E), new("F24", 0x87, 0x6F),
        // Arrows (extended scan codes 0xE0xx)
        new("Up", 0x26, 0xE048, "UpArrow"),
        new("Down", 0x28, 0xE050, "DownArrow"),
        new("Left", 0x25, 0xE04B, "LeftArrow"),
        new("Right", 0x27, 0xE04D, "RightArrow"),
        // Control & navigation
        new("Enter", 0x0D, 0x1C, "Return"),
        new("Escape", 0x1B, 0x01, "Esc"),
        new("Space", 0x20, 0x39, "Spacebar"),
        new("Tab", 0x09, 0x0F),
        new("Backspace", 0x08, 0x0E, "Back"),
        new("Insert", 0x2D, 0xE052, "Ins"),
        new("Delete", 0x2E, 0xE053, "Del"),
        new("Home", 0x24, 0xE047),
        new("End", 0x23, 0xE04F),
        new("PageUp", 0x21, 0xE049, "PgUp"),
        new("PageDown", 0x22, 0xE051, "PgDn"),
        new("CapsLock", 0x14, 0x3A),
        // Modifiers
        new("LeftShift", 0xA0, 0x2A, "LShift"),
        new("RightShift", 0xA1, 0x36, "RShift"),
        new("LeftCtrl", 0xA2, 0x1D, "LCtrl", "LeftControl"),
        new("RightCtrl", 0xA3, 0xE01D, "RCtrl", "RightControl"),
        new("LeftAlt", 0xA4, 0x38, "LAlt"),
        new("RightAlt", 0xA5, 0xE038, "RAlt"),
        // Punctuation
        new("Minus", 0xBD, 0x0C, "-"),
        new("Equals", 0xBB, 0x0D, "="),
        new("LeftBracket", 0xDB, 0x1A, "["),
        new("RightBracket", 0xDD, 0x1B, "]"),
        new("Backslash", 0xDC, 0x2B, "\\"),
        new("Semicolon", 0xBA, 0x27, ";"),
        new("Quote", 0xDE, 0x28, "'"),
        new("Grave", 0xC0, 0x29, "Tilde", "`"),
        new("Comma", 0xBC, 0x33, ","),
        new("Period", 0xBE, 0x34, "."),
        new("Slash", 0xBF, 0x35, "/"),
        // Numpad
        new("Numpad0", 0x60, 0x52, "Num0"),
        new("Numpad1", 0x61, 0x4F, "Num1"),
        new("Numpad2", 0x62, 0x50, "Num2"),
        new("Numpad3", 0x63, 0x51, "Num3"),
        new("Numpad4", 0x64, 0x4B, "Num4"),
        new("Numpad5", 0x65, 0x4C, "Num5"),
        new("Numpad6", 0x66, 0x4D, "Num6"),
        new("Numpad7", 0x67, 0x47, "Num7"),
        new("Numpad8", 0x68, 0x48, "Num8"),
        new("Numpad9", 0x69, 0x49, "Num9"),
        new("NumpadMultiply", 0x6A, 0x37, "NumMultiply"),
        new("NumpadAdd", 0x6B, 0x4E, "NumAdd"),
        new("NumpadSubtract", 0x6D, 0x4A, "NumSubtract"),
        new("NumpadDecimal", 0x6E, 0x53, "NumDecimal"),
        new("NumpadDivide", 0x6F, 0xE035, "NumDivide"),
    ];

    private static readonly Dictionary<string, KeyEntry> ByName = BuildNameLookup();
    private static readonly Dictionary<int, string> NameByVk = Entries.ToDictionary(e => e.VirtualKey, e => e.Name);
    private static readonly Dictionary<ushort, string> NameByScan = Entries.ToDictionary(e => e.ScanCode, e => e.Name);

    private static Dictionary<string, KeyEntry> BuildNameLookup()
    {
        var map = new Dictionary<string, KeyEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries)
        {
            map[entry.Name] = entry;
            foreach (var alias in entry.Aliases)
                map[alias] = entry;
        }
        return map;
    }

    public static IEnumerable<ActionBinding> KeyboardOutputs => Entries.Select(entry => ActionBinding.Keyboard(entry.ScanCode, entry.Name));

    public static int ParseVirtualKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Key name cannot be empty.");
        var trimmed = text.Trim();
        if (ByName.TryGetValue(trimmed, out var entry))
            return entry.VirtualKey;
        if (TryParseHex(trimmed, "vk:", out int vk) && vk is >= 1 and <= 254)
            return vk;
        throw new FormatException($"Unknown key name '{text}'. Use a standard key name (e.g. Up, F8, Space) or 'vk:0x70'.");
    }

    public static (ushort ScanCode, string CanonicalName) ParseScanCode(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Key name cannot be empty.");
        var trimmed = text.Trim();
        if (ByName.TryGetValue(trimmed, out var entry))
            return (entry.ScanCode, entry.Name);
        if (TryParseHex(trimmed, "scan:", out int raw) && raw is >= 1 and <= 0xFFFF)
            return ((ushort)raw, $"scan:0x{raw:X2}");
        throw new FormatException($"Unknown key name '{text}'. Use a standard key name (e.g. 5, C, F8) or 'scan:0x2E'.");
    }

    public static string FormatVirtualKey(int virtualKey) =>
        NameByVk.TryGetValue(virtualKey, out var name) ? name : $"vk:0x{virtualKey:X2}";

    public static string FormatScanCode(ushort scanCode) =>
        NameByScan.TryGetValue(scanCode, out var name) ? name : $"scan:0x{scanCode:X2}";

    private static bool TryParseHex(string text, string prefix, out int value)
    {
        var span = text.AsSpan();
        if (span.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            span = span[prefix.Length..];
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(span[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        value = 0;
        return false;
    }
}
