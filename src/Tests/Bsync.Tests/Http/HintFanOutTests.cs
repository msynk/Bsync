using Bsync.Protocol;
using Bsync.Server;
using Bsync.Server.AspNetCore;
using Bsync.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Bsync.Tests.Http;

/// <summary>
/// Plan item P3: hint streams subscribe to their authority through one hub keyed by scope, so a commit wakes only its
/// scope's streams and opening a stream does not add a handler to the authority; a stream ends after its lifetime so the
/// client re-authenticates.
/// </summary>
public sealed class HintFanOutTests
{
    /// <summary>An authority whose commits the test raises, counting the handlers attached to it.</summary>
    private sealed class Announcing(ISyncAuthority<Note> inner) : ISyncAuthority<Note>, ISyncCommitNotifier
    {
        private Action<AuthorityCommit>? _committed;
        public int Handlers;

        public event Action<AuthorityCommit>? Committed
        {
            add
            {
                Interlocked.Increment(ref Handlers);
                _committed += value;
            }

            remove
            {
                Interlocked.Decrement(ref Handlers);
                _committed -= value;
            }
        }

        public AuthorityLimits Limits => inner.Limits;

        public void Raise(string scope) => _committed?.Invoke(new AuthorityCommit(scope, ["n1"]));

        public Task<PullResult<Note>> PullAsync(SyncCallContext context, PullRequest request, CancellationToken cancellationToken = default) =>
            inner.PullAsync(context, request, cancellationToken);

        public Task<PushResult<Note>> PushAsync(SyncCallContext context, PushRequest<Note> request, CancellationToken cancellationToken = default) =>
            inner.PushAsync(context, request, cancellationToken);
    }

    private static async Task<(WebApplication App, Announcing Authority)> StartAsync(TimeSpan? lifetime = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var authority = new Announcing(InMemorySyncServerRef.Create().Server);
        app.MapSyncCollection("notes", authority, SyncTestHost.Json, new SyncEndpointOptions
        {
            SupportedSchemas = new HashSet<string>([SyncTestHost.SchemaId], StringComparer.Ordinal),
            ResolveScope = http => http.Request.Headers["X-Scope"].ToString(),
            AllowAnonymous = true,
            MaxHintStreamLifetime = lifetime ?? TimeSpan.FromHours(1),
        });
        await app.StartAsync();
        return (app, authority);
    }

    /// <summary>An open hint stream, read in the background into a queue of event names.</summary>
    private sealed class Stream : IDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly System.Threading.Channels.Channel<string> _events = System.Threading.Channels.Channel.CreateUnbounded<string>();

        public Stream(HttpResponseMessage response, System.IO.Stream body)
        {
            _response = response;
            Ended = Task.Run(async () =>
            {
                using var reader = new StreamReader(body);
                try
                {
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (line.StartsWith("event: ", StringComparison.Ordinal))
                        {
                            _events.Writer.TryWrite(line["event: ".Length..]);
                        }
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
                {
                }
                finally
                {
                    _events.Writer.TryComplete();
                }
            });
        }

        /// <summary>Completes when the server ends the stream.</summary>
        public Task Ended { get; }

        /// <summary>The next event name, or null when none arrives in time (or the stream ended).</summary>
        public async Task<string?> NextEventAsync(TimeSpan timeout)
        {
            using var deadline = new CancellationTokenSource(timeout);
            try
            {
                return await _events.Reader.ReadAsync(deadline.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or System.Threading.Channels.ChannelClosedException)
            {
                return null;
            }
        }

        public void Dispose() => _response.Dispose();
    }

    private static async Task<Stream> OpenAsync(WebApplication app, string scope)
    {
        var client = app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add("Bsync-Protocol", "1");
        client.DefaultRequestHeaders.Add("Bsync-Schema", SyncTestHost.SchemaId);
        client.DefaultRequestHeaders.Add("X-Scope", scope);
        var response = await client.GetAsync("sync/collections/notes/hints", HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var stream = new Stream(response, await response.Content.ReadAsStreamAsync());
        Assert.Equal("resync", await stream.NextEventAsync(TimeSpan.FromSeconds(5))); // the initial event: subscribed
        return stream;
    }

    [Fact(DisplayName = "P3: many hint streams attach one handler to the authority, not one each")]
    public async Task StreamsShareOneHandler()
    {
        var (app, authority) = await StartAsync();
        await using var _ = app;

        var streams = new List<Stream>();
        foreach (var scope in new[] { "a", "a", "a", "b", "b" })
        {
            streams.Add(await OpenAsync(app, scope));
        }

        Assert.Equal(1, Volatile.Read(ref authority.Handlers));
        streams.ForEach(s => s.Dispose());
    }

    [Fact(DisplayName = "P3: a commit wakes the streams of its scope only")]
    public async Task CommitsWakeTheirScopeOnly()
    {
        var (app, authority) = await StartAsync();
        await using var _ = app;
        using var a = await OpenAsync(app, "a");
        using var b = await OpenAsync(app, "b");

        authority.Raise("b");
        var heardInA = await a.NextEventAsync(TimeSpan.FromMilliseconds(300));
        var heardInB = await b.NextEventAsync(TimeSpan.FromSeconds(5));
        authority.Raise("a");
        var laterInA = await a.NextEventAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((null, "resync", "resync"), (heardInA, heardInB, laterInA));
    }

    [Fact(DisplayName = "P3: a hint stream ends after its lifetime, so the client reconnects and is authorized again")]
    public async Task StreamEndsAfterItsLifetime()
    {
        var (app, _) = await StartAsync(TimeSpan.FromMilliseconds(300));
        await using var __ = app;
        using var stream = await OpenAsync(app, "a");

        await stream.Ended.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
