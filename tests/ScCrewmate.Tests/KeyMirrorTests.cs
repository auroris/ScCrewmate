using System.Net.Sockets;
using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class KeyMirrorTests
{
    private readonly FakeForeground _foreground = new();
    private readonly List<RemoteCommand> _sent = [];
    private readonly KeyMirrorSender _sender;

    public KeyMirrorTests()
    {
        _sender = new KeyMirrorSender(_foreground, WindowMatcher.Parse("Star Citizen"), _sent.Add) { Active = true };
    }

    private void Tap(int virtualKey, bool alt = false)
    {
        _sender.OnKey(new KeyEvent(virtualKey, IsDown: true, AltDown: alt));
        _sender.OnKey(new KeyEvent(virtualKey, IsDown: false, AltDown: alt));
    }

    [Fact]
    public void SenderMapsTheThreeTargetingKeys()
    {
        Tap(VirtualKeys.D5);
        Tap(VirtualKeys.T);
        Tap(VirtualKeys.T, alt: true);

        Assert.Equal([RemoteCommand.TargetNearest, RemoteCommand.TargetUnderCursor, RemoteCommand.Untarget], _sent);
    }

    [Fact]
    public void SenderSendsAHeldKeyOnce()
    {
        _sender.OnKey(new KeyEvent(VirtualKeys.T, IsDown: true));
        _sender.OnKey(new KeyEvent(VirtualKeys.T, IsDown: true));
        _sender.OnKey(new KeyEvent(VirtualKeys.T, IsDown: false));
        Tap(VirtualKeys.T);

        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public void SenderSkipsOtherKeysModifiersAndInjectedInput()
    {
        Tap(VirtualKeys.W);
        Tap(VirtualKeys.D5, alt: true);
        _sender.OnKey(new KeyEvent(VirtualKeys.T, IsDown: true, IsInjected: true));

        _sender.OnKey(new KeyEvent(VirtualKeys.LeftShift, IsDown: true));
        Tap(VirtualKeys.T);
        _sender.OnKey(new KeyEvent(VirtualKeys.LeftShift, IsDown: false));

        _sender.OnKey(new KeyEvent(VirtualKeys.RightControl, IsDown: true));
        Tap(VirtualKeys.D5);
        _sender.OnKey(new KeyEvent(VirtualKeys.RightControl, IsDown: false));

        Assert.Empty(_sent);
    }

    [Fact]
    public void SenderActsOnlyInTheGameWindowWhileActive()
    {
        _foreground.Title = "Desktop - Moonlight";
        Tap(VirtualKeys.T);

        _foreground.Title = "Star Citizen";
        _sender.Active = false;
        Tap(VirtualKeys.T);

        Assert.Empty(_sent);
    }

    [Fact]
    public void SenderHoldsKeysBackWhileChatIsOpen()
    {
        var chat = new ChatTracker(_foreground, WindowMatcher.Parse("Star Citizen"));
        var sender = new KeyMirrorSender(_foreground, WindowMatcher.Parse("Star Citizen"), _sent.Add, chat) { Active = true };

        void Press(int virtualKey)
        {
            foreach (var isDown in new[] { true, false })
            {
                var key = new KeyEvent(virtualKey, isDown);
                chat.OnKey(key);
                sender.OnKey(key);
            }
        }

        Press(VirtualKeys.Enter);
        Press(VirtualKeys.T);
        Press(VirtualKeys.D5);
        Assert.Empty(_sent);

        Press(VirtualKeys.Enter);
        Press(VirtualKeys.T);

        Assert.Equal([RemoteCommand.TargetUnderCursor], _sent);
    }

    [Theory]
    [InlineData(RemoteCommand.TargetNearest, "down 06,up 06")]
    [InlineData(RemoteCommand.TargetUnderCursor, "down 14,up 14")]
    [InlineData(RemoteCommand.Untarget, "down 38,down 14,up 14,up 38")]
    public async Task ReceiverTapsTheKeyForEachAction(RemoteCommand action, string expected)
    {
        var keyboard = new FakeKeyboard();
        var receiver = new KeyMirrorReceiver(new KeyboardTargeting(keyboard, _ => Task.CompletedTask), _foreground, WindowMatcher.Parse("Star Citizen"))
        {
            Active = true,
        };

        Assert.True(await receiver.HandleAsync(action));

        Assert.Equal(expected, string.Join(",", keyboard.Events));
    }

    [Fact]
    public async Task ReceiverSkipsWhenInactiveOrGameUnfocused()
    {
        var keyboard = new FakeKeyboard();
        var receiver = new KeyMirrorReceiver(new KeyboardTargeting(keyboard, _ => Task.CompletedTask), _foreground, WindowMatcher.Parse("Star Citizen"));

        Assert.False(await receiver.HandleAsync(RemoteCommand.TargetNearest));

        receiver.Active = true;
        _foreground.Title = "Untitled - Notepad";
        Assert.False(await receiver.HandleAsync(RemoteCommand.TargetNearest));

        Assert.Empty(keyboard.Events);
    }

    [Fact]
    public void ProtocolRoundTripsEveryActionAndRejectsOtherData()
    {
        foreach (var action in Enum.GetValues<RemoteCommand>())
        {
            Assert.Equal(action, MirrorProtocol.Decode(MirrorProtocol.Encode(action)));
        }

        Assert.Null(MirrorProtocol.Decode("SCCM1 press-enter"u8));
        Assert.Null(MirrorProtocol.Decode("untarget"u8));
        Assert.Null(MirrorProtocol.Decode(new byte[500]));
    }

    [Fact]
    public async Task ListenerReceivesWhatTheSenderSends()
    {
        using var listener = new MirrorListener(port: 0);
        var received = new TaskCompletionSource<RemoteCommand>();
        listener.Received += action => received.TrySetResult(action);
        listener.Start();

        // An unrelated datagram first: the listener drops it and keeps listening.
        using (var stray = new UdpClient("127.0.0.1", listener.Port))
        {
            stray.Send("hello"u8);
        }

        using var sender = new MirrorSender($"127.0.0.1:{listener.Port}");
        sender.Send(RemoteCommand.Untarget);

        Assert.Equal(RemoteCommand.Untarget, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("altpc", "altpc", MirrorProtocol.DefaultPort)]
    [InlineData("192.168.1.20:5000", "192.168.1.20", 5000)]
    public void SenderAddressTakesAnOptionalPort(string address, string host, int port)
    {
        Assert.Equal((host, port), MirrorSender.ParseAddress(address));
    }

    [Theory]
    [InlineData("Star Citizen", "star citizen", true)]
    [InlineData("Star Citizen", "Star Citizen - Wiki - Firefox", false)]
    [InlineData("*Moonlight*", "Desktop - Moonlight", true)]
    [InlineData("Moon*", "Moonlight", true)]
    [InlineData("*light", "Moonlight", true)]
    [InlineData("*Moonlight*", null, false)]
    public void WindowPatternsMatchWholeTitlesUnlessStarred(string pattern, string? title, bool expected)
    {
        Assert.Equal(expected, WindowMatcher.Parse(pattern).Matches(title));
    }
}
