using ScCrewmate.Core;

namespace ScCrewmate.Tests;

public class FeatureSetTests
{
    private static (FeatureSet Set, ManualSeatGate Turret, Feature Fire, Feature Position) Create()
    {
        var turret = new ManualSeatGate();
        var fire = new Feature("auto-fire", '1', "Fire", requiresTurret: true);
        var position = new Feature("position", '2', "Position");
        return (new FeatureSet([fire, position], turret), turret, fire, position);
    }

    [Fact]
    public void TurretFeatureActsOnlyWhileInTurret()
    {
        var (set, turret, fire, _) = Create();

        set.SetEnabled(fire, true);
        Assert.False(set.IsActive(fire));

        turret.Set(true);
        Assert.True(set.IsActive(fire));

        turret.Set(false);
        Assert.False(set.IsActive(fire));
    }

    [Fact]
    public void OtherFeaturesActWheneverEnabled()
    {
        var (set, _, _, position) = Create();

        set.SetEnabled(position, true);

        Assert.True(set.IsActive("position"));
    }

    [Fact]
    public void ActiveChangedReportsSwitchAndGateChanges()
    {
        var (set, turret, fire, position) = Create();
        var events = new List<string>();
        set.ActiveChanged += (feature, active) => events.Add($"{feature.Id}:{active}");

        set.SetEnabled(fire, true);
        set.SetEnabled(position, true);
        turret.Set(true);
        turret.Set(false);
        set.DisableAll();

        Assert.Equal(["position:True", "auto-fire:True", "auto-fire:False", "position:False"], events);
    }

    [Fact]
    public void DisableAllSwitchesEveryFeatureOff()
    {
        var (set, turret, fire, position) = Create();
        turret.Set(true);
        set.SetEnabled(fire, true);
        set.SetEnabled(position, true);

        set.DisableAll();

        Assert.All(set.Features, feature => Assert.False(feature.Enabled));
        Assert.True(turret.InTurret);
    }

    [Fact]
    public void DuplicateKeysAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new FeatureSet(
        [
            new Feature("a", '1', "A"),
            new Feature("b", '1', "B"),
        ]));
    }
}
