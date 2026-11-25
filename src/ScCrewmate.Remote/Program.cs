using System.Net.Sockets;
using ScCrewmate.Core;
using ScCrewmate.Windows;

// The remote runs on the main PC, beside the primary game client and the keyboard.
var options = new CommandLine(args);
var gameWindowPatterns = options.Get("game-window", "Star Citizen");
var autorunWindowPatterns = options.Get("autorun-windows", "Star Citizen;*Moonlight*");
var gameWindow = WindowMatcher.Parse(gameWindowPatterns);
var autorunWindows = WindowMatcher.Parse(autorunWindowPatterns);
var agentAddress = options.Get("agent");

var keyMirror = new Feature("key-mirror", '1', "Send 5, T and Alt+T to the alt PC", implemented: true);
var autorunFeature = new Feature("autorun", '2', "Up arrow toggles holding W", implemented: true);
var attentionMouseButton = options.Get("attention-button", 5);
var attentionFeature = new Feature("attention", '4', $"Mouse button {attentionMouseButton} is the alt's attention button", implemented: true);
var features = new FeatureSet(
[
    keyMirror,
    autorunFeature,
    new Feature("store-scrape", '3', "Record store terminal contents"),
    attentionFeature,
]);

var foreground = new ForegroundWindow();
var chat = new ChatTracker(foreground, WindowMatcher.Parse($"{gameWindowPatterns};{autorunWindowPatterns}"));

var autorun = new AutorunController(new SendInputKeyboard(), foreground, autorunWindows, chat);
autorun.Changed += () => features.SetStatus(autorunFeature, autorun.Holding ? "holding W" : null);

MirrorSender? link = null;
if (agentAddress is null)
{
    features.SetStatus(keyMirror, "start with --agent <alt PC name or address>");
}
else
{
    try
    {
        link = new MirrorSender(agentAddress);
        features.SetStatus(keyMirror, $"sending to {agentAddress}");
    }
    catch (SocketException error)
    {
        features.SetStatus(keyMirror, $"cannot reach {agentAddress}: {error.Message}");
    }
}

var sent = 0;
var mirror = new KeyMirrorSender(foreground, gameWindow, action =>
{
    if (link is null)
    {
        return;
    }

    try
    {
        link.Send(action);
        features.SetStatus(keyMirror, $"sent {++sent} to {agentAddress}, last {MirrorProtocol.Name(action)}");
    }
    catch (SocketException error)
    {
        features.SetStatus(keyMirror, $"send to {agentAddress} failed: {error.Message}");
    }
}, chat);

var attentionsSent = 0;
var attentionButton = new AttentionButton(
    foreground,
    WindowMatcher.Parse($"{gameWindowPatterns};{autorunWindowPatterns}"),
    () =>
    {
        if (link is null)
        {
            features.SetStatus(attentionFeature, "start with --agent <alt PC name or address>");
            return;
        }

        try
        {
            link.Send(RemoteCommand.Attention);
            features.SetStatus(attentionFeature, $"sent {++attentionsSent}");
        }
        catch (SocketException error)
        {
            features.SetStatus(attentionFeature, $"send to {agentAddress} failed: {error.Message}");
        }
    },
    attentionMouseButton);

chat.Changed += () =>
{
    if (link is not null && gameWindow.Matches(foreground.Title))
    {
        features.SetStatus(keyMirror, chat.IsOpenInForeground ? "chat open, keys held back" : $"sending to {agentAddress}");
    }
};

features.ActiveChanged += (feature, active) =>
{
    if (feature == autorunFeature)
    {
        autorun.SetActive(active);
    }
    else if (feature == keyMirror)
    {
        mirror.Active = active;
    }
    else if (feature == attentionFeature)
    {
        attentionButton.Active = active;
    }

    // Switching either feature off is the way to resynchronise chat tracking with the game.
    if (!active && (feature == autorunFeature || feature == keyMirror))
    {
        chat.Reset();
    }
};

using var hook = new KeyboardHook();
hook.KeyChanged += key =>
{
    chat.OnKey(key);
    autorun.OnKey(key);
    mirror.OnKey(key);
};
hook.HandlerFailed += error => features.SetStatus(autorunFeature, $"failed: {error.Message}");

using var mouse = new RawMouseButtons();
mouse.ButtonDown += attentionButton.OnMouseButtonDown;
mouse.HandlerFailed += error => features.SetStatus(attentionFeature, $"failed: {error.Message}");

// Releases W when focus leaves the game window.
using var focusTimer = new Timer(_ => autorun.Tick(), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

new FeatureConsole("ScCrewmate remote (main PC)", features, Console.Out).RunOnSystemConsole();
autorun.SetActive(false);
link?.Dispose();
