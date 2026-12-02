using Microsoft.Extensions.Configuration;

namespace Sa.Configuration.Clients;

/// <summary>
/// Holds one client's grouped rows. The registry pushes a fresh snapshot on every reload, so a
/// client view reads current values without rebuilding the root.
/// </summary>
internal sealed class ClientValuesProvider : ConfigurationProvider
{
    public ClientValuesProvider(IReadOnlyDictionary<string, string?> values) => Replace(values);

    public void Replace(IReadOnlyDictionary<string, string?> values)
        => Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);

    // The registry owns the data; a provider reload must not read anything on its own.
    public override void Load()
    {
    }
}
