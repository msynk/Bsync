namespace Bsync.Client;

/// <summary>What one session tells the other sessions sharing its replica (E1).</summary>
public enum SyncPeerSignal
{
    /// <summary>This session committed a change to the shared replica; <see cref="SyncPeerMessage.Ids"/> lists the records.</summary>
    Changed = 0,

    /// <summary>A follower wrote locally and asks the session holding the replication lease to sync now.</summary>
    SyncRequested = 1,
}

/// <summary>One message between sessions sharing a replica.</summary>
/// <param name="Signal">What happened.</param>
/// <param name="Ids">For <see cref="SyncPeerSignal.Changed"/>, the ids of the changed records; otherwise empty.</param>
public sealed record SyncPeerMessage(SyncPeerSignal Signal, IReadOnlyList<string> Ids);

/// <summary>
/// Signals between sessions that share one replica, such as the tabs of one browser profile (E1). Messages are hints: a
/// lost message only delays a refresh until the next follower refresh, or a push until the next interval. A channel never
/// delivers a message back to the session that posted it.
/// </summary>
public interface ISyncPeerChannel : IAsyncDisposable
{
    /// <summary>Raised for each message from another session. May run on any thread; handlers must be quick.</summary>
    event Action<SyncPeerMessage>? Received;

    /// <summary>Sends <paramref name="message"/> to every other session on the channel. Never blocks and never throws.</summary>
    void Post(SyncPeerMessage message);
}
