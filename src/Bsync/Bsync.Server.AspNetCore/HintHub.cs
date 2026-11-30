using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Bsync.Server;

namespace Bsync.Server.AspNetCore;

/// <summary>
/// The hint streams of one commit notifier, keyed by scope (P3). The hub subscribes to the notifier once, so a commit
/// wakes only the streams of its own scope, instead of every stream running its own handler on every commit, and opening
/// or closing a stream costs O(1) instead of copying the notifier's whole handler list.
/// </summary>
internal sealed class HintHub
{
    private static readonly ConditionalWeakTable<ISyncCommitNotifier, HintHub> Hubs = new();

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, Action>> _scopes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _next;

    private HintHub()
    {
    }

    /// <summary>The hub of <paramref name="notifier"/>, created (and subscribed to it) on first use.</summary>
    public static HintHub For(ISyncCommitNotifier notifier) => Hubs.GetValue(notifier, static source =>
    {
        var hub = new HintHub();
        source.Committed += hub.OnCommitted;
        return hub;
    });

    /// <summary>The number of scopes with at least one open stream (for tests).</summary>
    internal int ScopeCount => _scopes.Count;

    /// <summary>Calls <paramref name="signal"/> after every commit in <paramref name="scope"/> until the result is disposed.</summary>
    public IDisposable Subscribe(string scope, Action signal)
    {
        var id = Interlocked.Increment(ref _next);
        lock (_gate)
        {
            _scopes.GetOrAdd(scope, static _ => new ConcurrentDictionary<long, Action>())[id] = signal;
        }

        return new Subscription(this, scope, id);
    }

    private void OnCommitted(AuthorityCommit commit)
    {
        if (_scopes.TryGetValue(commit.Scope, out var streams))
        {
            foreach (var signal in streams.Values)
            {
                signal();
            }
        }
    }

    private void Unsubscribe(string scope, long id)
    {
        lock (_gate)
        {
            if (_scopes.TryGetValue(scope, out var streams) && streams.TryRemove(id, out _) && streams.IsEmpty)
            {
                _scopes.TryRemove(scope, out _);
            }
        }
    }

    private sealed class Subscription(HintHub hub, string scope, long id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                hub.Unsubscribe(scope, id);
            }
        }
    }
}
