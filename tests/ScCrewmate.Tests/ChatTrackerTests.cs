using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class ChatTrackerTests
{
    private readonly FakeForeground _foreground = new();
    private readonly ChatTracker _chat;
    private int _changes;

    public ChatTrackerTests()
    {
        _chat = new ChatTracker(_foreground, WindowMatcher.Parse("Star Citizen;*Moonlight*"));
        _chat.Changed += () => _changes++;
    }

    private void Tap(int virtualKey, bool alt = false)
    {
        _chat.OnKey(new KeyEvent(virtualKey, IsDown: true, AltDown: alt));
        _chat.OnKey(new KeyEvent(virtualKey, IsDown: false, AltDown: alt));
    }

    [Fact]
    public void EnterOpensAndClosesChat()
    {
        Tap(VirtualKeys.Enter);
        Assert.True(_chat.IsOpenInForeground);

        Tap(VirtualKeys.Enter);
        Assert.False(_chat.IsOpenInForeground);
        Assert.Equal(2, _changes);
    }

    [Fact]
    public void EscapeClosesChatAndLeavesClosedChatClosed()
    {
        Tap(VirtualKeys.Escape);
        Assert.False(_chat.IsOpenInForeground);
        Assert.Equal(0, _changes);

        Tap(VirtualKeys.Enter);
        Tap(VirtualKeys.Escape);
        Assert.False(_chat.IsOpenInForeground);
    }

    [Fact]
    public void OtherWindowsAltEnterInjectedAndHeldEnterAreIgnored()
    {
        _foreground.Title = "Untitled - Notepad";
        Tap(VirtualKeys.Enter);
        Assert.False(_chat.IsOpenInForeground);

        _foreground.Title = "Star Citizen";
        Tap(VirtualKeys.Enter, alt: true);
        _chat.OnKey(new KeyEvent(VirtualKeys.Enter, IsDown: true, IsInjected: true));
        Assert.False(_chat.IsOpenInForeground);

        _chat.OnKey(new KeyEvent(VirtualKeys.Enter, IsDown: true));
        _chat.OnKey(new KeyEvent(VirtualKeys.Enter, IsDown: true));
        Assert.True(_chat.IsOpenInForeground);
    }

    [Fact]
    public void EachWindowKeepsItsOwnChatState()
    {
        Tap(VirtualKeys.Enter);

        _foreground.Title = "Desktop - Moonlight";
        Assert.False(_chat.IsOpenInForeground);
        Tap(VirtualKeys.Enter);
        Tap(VirtualKeys.Enter);

        _foreground.Title = "Star Citizen";
        Assert.True(_chat.IsOpenInForeground);
    }

    [Fact]
    public void ResetClosesChatEverywhere()
    {
        Tap(VirtualKeys.Enter);

        _chat.Reset();

        Assert.False(_chat.IsOpenInForeground);
        Assert.Equal(2, _changes);
    }
}
