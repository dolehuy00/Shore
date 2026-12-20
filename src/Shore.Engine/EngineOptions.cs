namespace Shore.Engine;

/// <summary>What this engine runs as; the app's defaults unless the host registers its own.</summary>
public sealed record EngineOptions
{
    /// <summary>
    /// A group server (<c>Shore.Server</c>, docs/23-group-server.md §5.1): announces only that, so it is not listed
    /// as a device and nobody sends it files, messages or audio.
    /// </summary>
    public bool IsGroupServer { get; init; }
}
