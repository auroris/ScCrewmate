using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class AutorunControllerTests
{
    private readonly FakeKeyboard _keyboard = new();
    private readonly FakeForeground _foreground = new();
    private readonly AutorunController _autorun;

    public AutorunControllerTests()
    {
        _autorun = new AutorunController(_keyboard, _foreground, WindowMatcher.Parse("Star Citizen;*Moonlight*"));
        _autorun.SetActive(true);
    }

    private void Tap(int virtualKey)
    {
        _autorun.OnKey(new KeyEvent(virtualKey, IsDown: true));
        _autorun.OnKey(new KeyEvent(virtualKey, IsDown: false));
    }

    [Fact]
    public void UpArrowStartsAndStopsHoldingW()
    {
        Tap(VirtualKeys.Up);
        Assert.True(_autorun.Holding);
        Assert.Equal(["down 11"], _keyboard.Events);

        Tap(VirtualKeys.Up);
        Assert.False(_autorun.Holding);
        Assert.Equal(["down 11", "up 11"], _keyboard.Events);
    }

    [Fact]
    public void HeldUpArrowCountsOnce()
    {
        _autorun.OnKey(new KeyEvent(VirtualKeys.Up, IsDown: true));
        _autorun.OnKey(new KeyEvent(VirtualKeys.Up, IsDown: true));
        _autorun.OnKey(new KeyEvent(VirtualKeys.Up, IsDown: true));

        Assert.True(_autorun.Holding);
        Assert.Equal(["down 11"], _keyboard.Events);
    }

    [Fact]
    public void InjectedKeysAreIgnored()
    {
        _autorun.OnKey(new KeyEvent(VirtualKeys.Up, IsDown: true, IsInjected: true));

        Assert.False(_autorun.Holding);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void OtherWindowsAreLeftAlone()
    {
        _foreground.Title = "Untitled - Notepad";

        Tap(VirtualKeys.Up);

        Assert.False(_autorun.Holding);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void MoonlightWindowCounts()
    {
        _foreground.Title = "Desktop - Moonlight";

        Tap(VirtualKeys.Up);

        Assert.True(_autorun.Holding);
    }

    [Fact]
    public void SwitchedOffFeatureIgnoresUpArrow()
    {
        _autorun.SetActive(false);

        Tap(VirtualKeys.Up);

        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void LosingFocusReleasesW()
    {
        Tap(VirtualKeys.Up);
        _autorun.Tick();
        Assert.True(_autorun.Holding);

        _foreground.Title = "Untitled - Notepad";
        _autorun.Tick();

        Assert.False(_autorun.Holding);
        Assert.Equal(["down 11", "up 11"], _keyboard.Events);
    }

    [Fact]
    public void SwitchingOffReleasesW()
    {
        Tap(VirtualKeys.Up);

        _autorun.SetActive(false);

        Assert.False(_autorun.Holding);
        Assert.Equal(["down 11", "up 11"], _keyboard.Events);
    }

    [Fact]
    public void TappingWEndsTheHoldWithoutASecondRelease()
    {
        Tap(VirtualKeys.Up);

        Tap(VirtualKeys.W);

        Assert.False(_autorun.Holding);
        Assert.Equal(["down 11"], _keyboard.Events);
    }

    [Fact]
    public void PressingSReleasesW()
    {
        Tap(VirtualKeys.Up);

        _autorun.OnKey(new KeyEvent(VirtualKeys.S, IsDown: true));

        Assert.False(_autorun.Holding);
        Assert.Equal(["down 11", "up 11"], _keyboard.Events);
    }

    private (AutorunController Autorun, Action<int> Press) CreateWithChat()
    {
        var chat = new ChatTracker(_foreground, WindowMatcher.Parse("Star Citizen;*Moonlight*"));
        var autorun = new AutorunController(
            _keyboard, _foreground, WindowMatcher.Parse("Star Citizen;*Moonlight*"), chat, _ => Task.CompletedTask);
        autorun.SetActive(true);

        void Press(int virtualKey)
        {
            foreach (var isDown in new[] { true, false })
            {
                var key = new KeyEvent(virtualKey, isDown);
                chat.OnKey(key);
                autorun.OnKey(key);
            }
        }

        return (autorun, Press);
    }

    [Fact]
    public void UpArrowIsLeftToAnOpenChatBox()
    {
        var (autorun, press) = CreateWithChat();

        press(VirtualKeys.Enter);
        press(VirtualKeys.Up);

        Assert.False(autorun.Holding);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void TypingInChatKeepsTheHoldAndWIsPressedAgainWhenChatCloses()
    {
        var (autorun, press) = CreateWithChat();
        press(VirtualKeys.Up);

        press(VirtualKeys.Enter);
        press(VirtualKeys.W);
        press(VirtualKeys.S);
        press(VirtualKeys.Up);
        Assert.True(autorun.Holding);
        Assert.Equal(["down 11"], _keyboard.Events);

        press(VirtualKeys.Enter);

        Assert.True(autorun.Holding);
        Assert.Equal(["down 11", "down 11"], _keyboard.Events);
    }

    [Fact]
    public void ChatClosingLeavesAnIdleAutorunAlone()
    {
        var (autorun, press) = CreateWithChat();

        press(VirtualKeys.Enter);
        press(VirtualKeys.Enter);

        Assert.False(autorun.Holding);
        Assert.Empty(_keyboard.Events);
    }

    [Fact]
    public void ChatInAnotherWindowDoesNotAffectThisOne()
    {
        var (autorun, press) = CreateWithChat();
        _foreground.Title = "Desktop - Moonlight";
        press(VirtualKeys.Enter);

        _foreground.Title = "Star Citizen";
        press(VirtualKeys.Up);
        Assert.True(autorun.Holding);

        press(VirtualKeys.S);
        Assert.False(autorun.Holding);
    }

    [Fact]
    public void ChangedFiresWhenHoldingChanges()
    {
        var changes = 0;
        _autorun.Changed += () => changes++;

        Tap(VirtualKeys.Up);
        Tap(VirtualKeys.Up);

        Assert.Equal(2, changes);
    }
}
