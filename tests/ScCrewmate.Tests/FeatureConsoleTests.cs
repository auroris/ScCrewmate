using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class FeatureConsoleTests
{
    private readonly ManualSeatGate _turret = new();
    private readonly FeatureSet _features;
    private readonly StringWriter _output = new();
    private readonly FeatureConsole _console;

    public FeatureConsoleTests()
    {
        _features = new FeatureSet(
        [
            new Feature("auto-fire", '1', "Fire while the brace is green", requiresTurret: true),
            new Feature("position", '2', "Read position", implemented: true),
        ], _turret);
        _console = new FeatureConsole("Test console", _features, _output, _turret);
    }

    private string Rendered()
    {
        _output.GetStringBuilder().Clear();
        _console.Render();
        return _output.ToString();
    }

    [Fact]
    public void FeatureKeyTogglesTheFeature()
    {
        Assert.True(_console.HandleKey('2'));
        Assert.True(_features.IsActive("position"));

        Assert.True(_console.HandleKey('2'));
        Assert.False(_features.IsActive("position"));
    }

    [Fact]
    public void TurretKeyTogglesTheManualSwitch()
    {
        _console.HandleKey('1');
        Assert.Contains("on, waiting for turret", Rendered());

        _console.HandleKey('T');

        Assert.True(_turret.InTurret);
        Assert.True(_features.IsActive("auto-fire"));
        Assert.Contains("ON", Rendered());
    }

    [Fact]
    public void KillKeySwitchesEverythingOff()
    {
        _console.HandleKey('t');
        _console.HandleKey('1');
        _console.HandleKey('2');

        Assert.True(_console.HandleKey('k'));

        Assert.All(_features.Features, feature => Assert.False(feature.Enabled));
        Assert.Contains("Every feature is off.", Rendered());
    }

    [Fact]
    public void QuitKeyStopsFeaturesAndEndsTheLoop()
    {
        _console.HandleKey('2');

        Assert.False(_console.HandleKey('q'));
        Assert.False(_features.IsActive("position"));
    }

    [Fact]
    public async Task CancellationQuitsWithTheInputPipeStillOpen()
    {
        using var stop = new CancellationTokenSource();
        using var pipe = new BlockingInput();
        var console = Task.Run(() => _console.RunOnPipedInput(pipe, stop.Token));
        try
        {
            await pipe.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            stop.Cancel();
            await console.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { pipe.Key.SetResult('2'); }
        Assert.False(_features.IsActive("position"));
    }

    private sealed class BlockingInput : TextReader
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Key { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override int Read()
        {
            Reading.SetResult();
            return Key.Task.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void RenderMarksPlannedFeaturesAndUnassignedKeys()
    {
        _console.HandleKey('x');
        var text = Rendered();

        var fireLine = text.Split(Environment.NewLine).Single(line => line.Contains("[1]"));
        var positionLine = text.Split(Environment.NewLine).Single(line => line.Contains("[2]"));
        Assert.EndsWith("off  (planned)", fireLine);
        Assert.EndsWith("off", positionLine);
        Assert.Contains("'x' is not assigned.", text);
    }
}
