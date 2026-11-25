using ScCrewmate.Core;

namespace ScCrewmate.Tests;

internal sealed class FakeKeyboard : IKeyboardOutput
{
    public List<string> Events { get; } = [];

    public void KeyDown(ushort scanCode) => Events.Add($"down {scanCode:X2}");

    public void KeyUp(ushort scanCode) => Events.Add($"up {scanCode:X2}");
}

internal sealed class FakeForeground(string? title = "Star Citizen") : IForegroundWindow
{
    public string? Title { get; set; } = title;
}
