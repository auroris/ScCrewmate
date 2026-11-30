namespace ScCrewmate.Core;

/// <summary>
/// The features one role offers, with their switches and the turret gate that applies to
/// them. A feature is active when its switch is on and, for a turret feature, the gate
/// reports a turret seat.
/// </summary>
public sealed class FeatureSet
{
    private readonly ISeatGate? _gate;
    private readonly Dictionary<Feature, bool> _active = [];
    private readonly Lock _sync = new();

    public FeatureSet(IEnumerable<Feature> features, ISeatGate? gate = null)
    {
        Features = [.. features];

        var duplicateId = Features.GroupBy(f => f.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicateId is not null)
        {
            throw new ArgumentException($"More than one feature has the id '{duplicateId.Key}'.", nameof(features));
        }

        var duplicateKey = Features.Where(f => f.Key.HasValue).GroupBy(f => f.Key).FirstOrDefault(g => g.Count() > 1);
        if (duplicateKey is not null)
        {
            throw new ArgumentException($"More than one feature uses the key '{duplicateKey.Key}'.", nameof(features));
        }

        foreach (var feature in Features)
        {
            _active[feature] = false;
        }

        _gate = gate;
        if (_gate is not null)
        {
            _gate.Changed += Refresh;
        }
    }

    public IReadOnlyList<Feature> Features { get; }

    public bool InTurret => _gate?.InTurret ?? false;

    /// <summary>
    /// Raised when a feature starts or stops acting, whether the user switched it or the
    /// turret gate changed. Feature implementations start and stop their work from here.
    /// </summary>
    public event Action<Feature, bool>? ActiveChanged;

    public Feature? Find(char key) => Features.FirstOrDefault(f => f.Key == char.ToLowerInvariant(key));

    public Feature Get(string id) =>
        Features.FirstOrDefault(f => f.Id == id) ?? throw new KeyNotFoundException($"No feature has the id '{id}'.");

    public bool IsActive(Feature feature) => feature.Enabled && (!feature.RequiresTurret || InTurret);

    public bool IsActive(string id) => IsActive(Get(id));

    public void SetEnabled(Feature feature, bool enabled)
    {
        feature.Enabled = enabled;
        Refresh();
    }

    public void Toggle(Feature feature) => SetEnabled(feature, !feature.Enabled);

    /// <summary>Raised when a feature's status note changes.</summary>
    public event Action? StatusChanged;

    /// <summary>Sets the note the console shows beside the feature.</summary>
    public void SetStatus(Feature feature, string? status)
    {
        if (feature.Status == status)
        {
            return;
        }

        feature.Status = status;
        StatusChanged?.Invoke();
    }

    /// <summary>Switches every feature off. This is the kill switch.</summary>
    public void DisableAll()
    {
        foreach (var feature in Features)
        {
            feature.Enabled = false;
        }

        Refresh();
    }

    private void Refresh()
    {
        List<(Feature Feature, bool Active)> changes = [];
        lock (_sync)
        {
            foreach (var feature in Features)
            {
                var active = IsActive(feature);
                if (_active[feature] != active)
                {
                    _active[feature] = active;
                    changes.Add((feature, active));
                }
            }
        }

        foreach (var (feature, active) in changes)
        {
            ActiveChanged?.Invoke(feature, active);
        }
    }
}
