using Microsoft.Extensions.Configuration;
using Sa.Classes;
using Sa.Configuration.PostProcessing;

namespace Sa.Configuration.Clients;

/// <summary>
/// Rewrites one client's rows through the transform chain the core pass runs, and creates the
/// provider that holds the resulting overlay.
/// </summary>
/// <remarks>
/// Split from <see cref="ClientConfigurations"/> so the registry keeps entry lifecycle and change
/// tokens while this type keeps the transform pipeline. The factory has no mutable state beyond the
/// transform callback: every call produces a fresh dictionary, so concurrent reloads cannot observe
/// a half-built overlay.
/// </remarks>
internal sealed class ClientOverlayFactory(IConfiguration core)
{
    private Func<IReadOnlyList<ISaConfigurationTransform>>? _transforms = FindTransforms(core);

    /// <summary>
    /// Points the factory at the transform chain the core pass runs, so a client overlay is
    /// rewritten by the same rules.
    /// </summary>
    public void SetTransforms(Func<IReadOnlyList<ISaConfigurationTransform>> transforms)
    {
        ArgumentNullException.ThrowIfNull(transforms);
        _transforms = transforms;
    }

    public IReadOnlyList<ISaConfigurationTransform>? ActiveTransforms() => _transforms?.Invoke();

    public ClientValuesProvider CreateProvider(
        IReadOnlyDictionary<string, string?> rows,
        IReadOnlyList<ISaConfigurationTransform>? transforms,
        string clientId)
        => new(BuildData(rows, transforms, clientId));

    /// <summary>
    /// Rewrites one client's rows through the transform chain the core pass runs: placeholders are
    /// substituted and key aliases are resolved against the client's own values first and the core
    /// values second.
    /// </summary>
    /// <remarks>
    /// A derived value is kept only when it differs from the core, so the overlay holds what is
    /// specific to the client and everything else keeps reading the core live instead of freezing a
    /// snapshot of it. A value the pass blanked (an unresolved placeholder) stays local to the
    /// client, because <c>null</c> in the overlay would silently fall back to the core value.
    /// </remarks>
    public Dictionary<string, string?> BuildData(
        IReadOnlyDictionary<string, string?> rows,
        IReadOnlyList<ISaConfigurationTransform>? transforms,
        string clientId)
    {
        Dictionary<string, string?> data = new(rows, StringComparer.OrdinalIgnoreCase);

        if (transforms is not { Count: > 0 })
            return data;

        ClientTransformView view = new(
            new Dictionary<string, string?>(rows, StringComparer.OrdinalIgnoreCase),
            core,
            clientId);

        // Values derived for keys the client does not own are kept aside until the whole chain has
        // run. An earlier transform can produce an intermediate value which a later transform
        // replaces with the core value; writing it straight into `data` would leave the intermediate
        // frozen in the overlay when the final value is then skipped as "same as core".
        Dictionary<string, string?> derived = new(StringComparer.OrdinalIgnoreCase);

        foreach (ISaConfigurationTransform transform in transforms)
        {
            // Snapshot: writing to the view is how the next transform sees this one's output.
            foreach (TransformChange change in TransformChanges.Apply(transform, view).ToArray())
            {
                ApplyChange(change, view, rows, data, derived);
            }
        }

        FlushDerived(derived, data);

        return data;
    }

    /// <summary>
    /// Applies one transform change to the overlay data, the view and the derived values.
    /// </summary>
    private static void ApplyChange(
        TransformChange change,
        ClientTransformView view,
        IReadOnlyDictionary<string, string?> rows,
        Dictionary<string, string?> data,
        Dictionary<string, string?> derived)
    {
        string key = ConfigurationKey.Normalize(change.Key);
        bool own = rows.ContainsKey(key);

        if (change.IsCoreFallback)
        {
            // A core-derived value belongs to the core pass: do not freeze it into the
            // overlay and do not let it override the client's own value. It stays visible
            // to later transforms (with IsCoreFallback set), so a context rule can opt in;
            // the simple per-key overload skips it.
            derived.Remove(key);

            if (!own)
            {
                data.Remove(key);
                view.Set(key, change.Value);
                view.SetOrigin(key, true);
            }

            return;
        }

        view.Set(key, change.Value);
        view.SetOrigin(key, false);

        if (own)
        {
            // An unresolved placeholder must not leak as a literal, and it must not fall
            // through to the core value either: the client's blank stays the client's.
            data[key] = change.Value ?? string.Empty;
            return;
        }

        if (change.Value is null)
        {
            derived.Remove(key);
            data.Remove(key);
            return;
        }

        derived[key] = change.Value;
    }

    /// <summary>
    /// Writes the values derived for keys the client does not own once the chain has run.
    /// </summary>
    private void FlushDerived(Dictionary<string, string?> derived, Dictionary<string, string?> data)
    {
        foreach (KeyValuePair<string, string?> pair in derived)
        {
            // Only a real deviation from the core is worth storing; an equal value keeps the client
            // reading the core live instead of freezing a copy of it.
            if (string.Equals(core[pair.Key], pair.Value, StringComparison.Ordinal))
                data.Remove(pair.Key);
            else
                data[pair.Key] = pair.Value;
        }
    }

    /// <summary>
    /// Finds the core pass on the builder the client registry was registered with, so the transforms
    /// apply even when no runtime is registered. The runtime attaches them otherwise.
    /// </summary>
    private static Func<IReadOnlyList<ISaConfigurationTransform>>? FindTransforms(IConfiguration core)
        => core is IConfigurationBuilder builder && SaConfigurationState.Find(builder) is { } state
            ? state.BuildTransforms
            : null;
}
