namespace ScCrewmate.Core;

/// <summary>
/// One behaviour the user can switch on and off from the console.
/// </summary>
/// <param name="id">Stable identifier used by code, such as <c>auto-fire</c>.</param>
/// <param name="key">Console key that toggles the feature.</param>
/// <param name="name">Description shown in the console.</param>
/// <param name="requiresTurret">The feature acts only while the character sits in a turret.</param>
/// <param name="implemented">False while the feature is a planned placeholder.</param>
public sealed class Feature(string id, char? key, string name, bool requiresTurret = false, bool implemented = false)
{
    public string Id { get; } = id;

    public char? Key { get; } = key is { } value ? char.ToLowerInvariant(value) : null;

    public string Name { get; } = name;

    public bool RequiresTurret { get; } = requiresTurret;

    public bool Implemented { get; } = implemented;

    /// <summary>The user's switch. <see cref="FeatureSet.IsActive(Feature)"/> also applies the turret gate.</summary>
    public bool Enabled { get; internal set; }

    /// <summary>A short note from the implementation, such as "holding W". Set it with <see cref="FeatureSet.SetStatus"/>.</summary>
    public string? Status { get; internal set; }
}
