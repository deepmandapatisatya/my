using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace LaundryPay.Api.Services;

/// <summary>
/// Pushes live session updates to the customer's browser using Server-Sent Events (SSE).
/// Local replacement for SignalR/WebSocket + MQTT fan-out. SSE is one-way (server -> browser),
/// needs no client library, and the browser's EventSource reconnects by itself.
///
/// Registered as a SINGLETON: it holds the list of open browser connections.
/// </summary>
public class Realtime(IServiceScopeFactory scopes)
{
    // sessionId -> (subscriptionId -> that browser's message queue)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<string>>> _subs = new();

    public Subscription Subscribe(string sessionId)
    {
        var id = Guid.NewGuid();
        // A small bounded queue that drops the OLDEST message: a slow phone can never make the server hoard memory.
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest });
        _subs.GetOrAdd(sessionId, _ => new()).TryAdd(id, channel);
        return new Subscription(channel.Reader, () =>
        {
            if (_subs.TryGetValue(sessionId, out var set))
            {
                set.TryRemove(id, out _);
                if (set.IsEmpty) _subs.TryRemove(sessionId, out _);
            }
        });
    }

    /// <summary>
    /// Send the latest session snapshot to everyone watching it.
    /// Cheap when nobody is watching (returns before touching the database).
    /// Call it AFTER the database change has been committed.
    /// </summary>
    public async Task PublishAsync(string sessionId)
    {
        if (!_subs.TryGetValue(sessionId, out var set) || set.IsEmpty) return;

        // We are a singleton, so build the snapshot in a fresh scope with its own DbContext.
        using var scope = scopes.CreateScope();
        var view = await scope.ServiceProvider.GetRequiredService<SessionViewBuilder>().BuildAsync(sessionId);
        if (view is null) return;

        var json = JsonSerializer.Serialize(view, JsonOptions.Snake);
        foreach (var channel in set.Values) channel.Writer.TryWrite(json);
    }
}

public sealed class Subscription(ChannelReader<string> reader, Action onDispose) : IDisposable
{
    public ChannelReader<string> Reader { get; } = reader;
    public void Dispose() => onDispose();
}
