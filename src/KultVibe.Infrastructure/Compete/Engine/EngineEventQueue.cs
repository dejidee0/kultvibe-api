using System.Threading.Channels;
using KultVibe.Application.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KultVibe.Infrastructure.Compete.Engine;

/// <summary>
/// Engine events (notifications, emails, realtime pushes) are delivered after the change is committed,
/// off the request thread: going live with 128 entries fans out to hundreds of notifications, and the
/// organiser should not wait for them. Engine:BackgroundEvents (default true) switches this; tests run inline.
/// The queue is in memory: if the app restarts mid-delivery some notifications are lost, never state.
/// </summary>
public sealed class EngineEventQueue
{
    private readonly Channel<object> _channel = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private int _pending;

    public ChannelReader<object> Reader => _channel.Reader;
    public int Pending => Volatile.Read(ref _pending);

    public void Enqueue(object e)
    {
        Interlocked.Increment(ref _pending);
        _channel.Writer.TryWrite(e);
    }

    public void Done() => Interlocked.Decrement(ref _pending);

    /// <summary>Delivers queued events in order, each in its own scope. Run by the API's hosted service.</summary>
    public async Task RunAsync(IServiceScopeFactory scopes, ILogger logger, CancellationToken ct)
    {
        await foreach (var e in _channel.Reader.ReadAllAsync(ct))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await EngineEvents.PublishAsync(scope.ServiceProvider.GetRequiredService<IDomainEvents>(), e, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Delivering {Event} failed", e.GetType().Name);
            }
            finally { Done(); }
        }
    }
}

/// <summary>What the engine services call to raise an event: queued (default) or inline.</summary>
public sealed class EngineEventPublisher
{
    private readonly IDomainEvents _events;
    private readonly EngineEventQueue _queue;
    private readonly bool _background;

    public EngineEventPublisher(IDomainEvents events, EngineEventQueue queue, IConfiguration config)
    {
        _events = events; _queue = queue; _background = config.GetValue("Engine:BackgroundEvents", true);
    }

    public Task PublishAsync(object e, CancellationToken ct = default)
    {
        if (!_background) return EngineEvents.PublishAsync(_events, e, ct);
        _queue.Enqueue(e);
        return Task.CompletedTask;
    }
}
