using StarCitizen.Crewmate.Core;

namespace StarCitizen.Crewmate.Tests;

internal sealed class FakeKeyboard : IKeyboardOutput, IMouseOutput
{
    public List<string> Events { get; } = [];

    public List<(int X, int Y)> Moves { get; } = [];
    public void MoveRelative(int dx, int dy) => Moves.Add((dx, dy));
    public void SetLeftButton(bool pressed) => Events.Add(pressed ? "left down" : "left up");

    public void KeyDown(ushort scanCode) => Events.Add($"down {scanCode:X2}");

    public void KeyUp(ushort scanCode) => Events.Add($"up {scanCode:X2}");
}

internal sealed class FakeForeground(string? title = "Star Citizen") : IForegroundWindow
{
    public string? Title { get; set; } = title;
}
