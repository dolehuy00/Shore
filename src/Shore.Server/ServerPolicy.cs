using Shore.Core.Platform;
using Shore.Core.Settings;

namespace Shore.Server;

/// <summary>
/// IT's policies, as for the app, but the server keeps its own HTTPS port (<see cref="EffectiveSettings.DefaultGroupServerPort"/>):
/// the <c>ApiPort</c> policy is for the app, which may run on the same computer.
/// </summary>
internal sealed class ServerPolicy(IPolicyProvider policy) : IPolicyProvider
{
    public string? GetString(string name) => policy.GetString(name);

    public int? GetInt32(string name) => name == PolicyNames.ApiPort ? EffectiveSettings.DefaultGroupServerPort : policy.GetInt32(name);

    public bool? GetBoolean(string name) => policy.GetBoolean(name);

    public IReadOnlyList<string>? GetStringList(string name) => policy.GetStringList(name);
}
