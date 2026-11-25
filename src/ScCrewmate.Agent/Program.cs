using System.Net.Sockets;
using ScCrewmate.Core;
using ScCrewmate.Windows;

// The agent runs on the alt PC, beside the game client that sits in the turret.
var bindMode = args.Contains("--bind");
var options = new CommandLine([.. args.Where(arg => arg != "--bind")]);
var gameWindow = WindowMatcher.Parse(options.Get("game-window", "Star Citizen"));
var port = options.Get("port", MirrorProtocol.DefaultPort);
var controls = options.Get("controls", bindMode ? "vjoy" : "keyboard").ToLowerInvariant();

VJoyDevice? joystick = null;
ITargetingOutput targeting;
switch (controls)
{
    case "keyboard":
        targeting = new KeyboardTargeting(new SendInputKeyboard());
        break;
    case "vjoy":
        try
        {
            joystick = new VJoyDevice((uint)options.Get("vjoy-device", 1));
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        targeting = new JoystickTargeting(joystick);
        break;
    default:
        Console.Error.WriteLine($"--controls takes 'keyboard' or 'vjoy', not '{controls}'.");
        return 1;
}

using var joystickLifetime = joystick;

if (bindMode)
{
    if (joystick is null)
    {
        Console.Error.WriteLine("--bind works with --controls vjoy.");
        return 1;
    }

    await RunBindingHelperAsync(new BindingHelper(joystick, Console.Out));
    return 0;
}

var turret = new ManualSeatGate();
var keyMirror = new Feature("key-mirror", '4', "Repeat 5, T and Alt+T from the main PC", requiresTurret: true, implemented: true);
var attention = new Feature("attention", '6', "Attention button engages or stops fire", requiresTurret: true, implemented: joystick is not null);
var features = new FeatureSet(
[
    new Feature("auto-fire", '1', "Fire while the targeting brace is green", requiresTurret: true),
    new Feature("track", '2', "Follow the target reticle", requiresTurret: true),
    new Feature("recenter", '3', "Hold C to recenter when there is no target", requiresTurret: true),
    keyMirror,
    new Feature("position", '5', "Read position from the screen"),
    attention,
], turret);

var foreground = new ForegroundWindow();
var receiver = new KeyMirrorReceiver(targeting, foreground, gameWindow);

// Engaging holds the joystick's fire button, so the attention button needs --controls vjoy.
var engagement = joystick is null ? null : new EngagementController(joystick, new AssumedTarget(), foreground, gameWindow);
if (engagement is null)
{
    features.SetStatus(attention, "needs --controls vjoy");
}
else
{
    engagement.Changed += () => features.SetStatus(attention, engagement.Firing ? "FIRING" : "holding fire");
}

features.ActiveChanged += (feature, active) =>
{
    if (feature == keyMirror)
    {
        receiver.Active = active;
    }
    else if (feature == attention)
    {
        engagement?.SetActive(active);
    }
};

var pressed = 0;
var skipped = 0;
MirrorListener? listener = null;
try
{
    listener = new MirrorListener(port);
    listener.Received += command =>
    {
        if (command == RemoteCommand.Attention)
        {
            OnAttention();
        }
        else
        {
            _ = PressAsync(command);
        }
    };
    listener.Start();
    features.SetStatus(keyMirror, $"listening on UDP port {listener.Port}");
}
catch (SocketException error)
{
    features.SetStatus(keyMirror, $"cannot listen on UDP port {port}: {error.Message}");
}

var title = $"ScCrewmate agent (alt PC), controls: {(joystick is null ? "keyboard" : "vJoy")}";
new FeatureConsole(title, features, Console.Out, turret).RunOnSystemConsole();
engagement?.SetActive(false);
listener?.Dispose();
return 0;

void OnAttention()
{
    if (engagement is null)
    {
        return;
    }

    try
    {
        var note = engagement.Attention() switch
        {
            AttentionResult.Engaged => "FIRING",
            AttentionResult.Stopped => "holding fire",
            AttentionResult.NoTarget => "pressed, no target",
            AttentionResult.GameNotFocused => "pressed, game window not focused",
            _ => "pressed while off",
        };
        features.SetStatus(attention, note);
    }
    catch (Exception error)
    {
        features.SetStatus(attention, $"failed: {error.Message}");
    }
}

async Task PressAsync(RemoteCommand command)
{
    try
    {
        if (await receiver.HandleAsync(command))
        {
            Interlocked.Increment(ref pressed);
        }
        else
        {
            Interlocked.Increment(ref skipped);
        }

        features.SetStatus(keyMirror, $"pressed {pressed}, skipped {skipped}, last {MirrorProtocol.Name(command)}");
    }
    catch (Exception error)
    {
        features.SetStatus(keyMirror, $"failed: {error.Message}");
    }
}

static async Task RunBindingHelperAsync(BindingHelper helper)
{
    while (true)
    {
        Console.WriteLine();
        Console.WriteLine("Bind the virtual joystick in Star Citizen");
        Console.WriteLine();
        helper.List();
        Console.WriteLine();
        Console.WriteLine("  Type a number, then select that binding in the game before the countdown ends.");
        Console.WriteLine("  [Q] Quit");

        var key = Console.IsInputRedirected ? (char)Math.Max(Console.Read(), 0) : Console.ReadKey(intercept: true).KeyChar;
        if (key is 'q' or 'Q' or '\0')
        {
            return;
        }

        var index = key - '1';
        if (index >= 0 && index < ControlMap.All.Count)
        {
            await helper.PulseAsync(ControlMap.All[index]);
        }
    }
}
