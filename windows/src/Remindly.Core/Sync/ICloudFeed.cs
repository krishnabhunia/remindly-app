namespace Remindly.Core.Sync;

/// <summary>A complete copy of what the cloud holds for this account, as a live listener keeps it.</summary>
public sealed class CloudSnapshot
{
    /// <summary>collection ("items", "calls", "places", "shops") → document id → document.</summary>
    public Dictionary<string, Dictionary<string, CloudDocument>> Collections { get; init; } = new();
    /// <summary>The settings/app document; null when the account has none yet.</summary>
    public CloudDocument? Settings { get; init; }
    /// <summary>Goes up whenever the copy changes, so a reader can tell "nothing new" cheaply.</summary>
    public long Version { get; init; }
}

/// <summary>
/// A live view of the account's Firestore documents. The sync engine reads the cloud through this instead of
/// asking "what changed after timestamp X": every change arrives, whatever stamp the writing device gave it.
/// </summary>
public interface ICloudFeed : IDisposable
{
    /// <summary>Raised on any thread when the copy changed or the connection state flipped.</summary>
    event Action? Changed;

    /// <summary>True while the copy is complete and up to date with the server on the current connection.</summary>
    bool IsLive { get; }

    /// <summary>Why the feed is not live (the last connection error); null while live or not started.</summary>
    string? LastError { get; }

    /// <summary>Connect for the signed-in user and keep reconnecting. Safe to call again.</summary>
    void Start();

    /// <summary>Disconnect and forget the copy (sign-out, account switch, sync switched off).</summary>
    void Stop();

    /// <summary>A copy the caller may keep and change; null unless <see cref="IsLive"/>.</summary>
    CloudSnapshot? Snapshot();
}
