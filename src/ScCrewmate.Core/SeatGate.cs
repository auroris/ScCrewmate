namespace ScCrewmate.Core;

/// <summary>
/// Reports whether the character sits in a turret. Turret features act only while it does.
/// </summary>
public interface ISeatGate
{
    bool InTurret { get; }

    event Action? Changed;
}

/// <summary>
/// A turret switch the user sets by hand. It stands in for the game's telemetry service,
/// which reports the seat on builds that expose it.
/// </summary>
public sealed class ManualSeatGate : ISeatGate
{
    private volatile bool _inTurret;

    public bool InTurret => _inTurret;

    public event Action? Changed;

    public void Set(bool inTurret)
    {
        if (_inTurret == inTurret)
        {
            return;
        }

        _inTurret = inTurret;
        Changed?.Invoke();
    }

    public void Toggle() => Set(!_inTurret);
}
