using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Ledjon.ReplicatedMemoryCache;

public interface ICacheChangeListener
{
    /// <summary>
    /// Scopes this listener wants to observe.
    /// </summary>
    /// <remarks>Empty array = wildcard (all scopes).</remarks>
    string[] ScopeNames { get; }

    /// <summary>
    /// If non-null, this listener only receives <see cref="OnSet"/> for payloads assignable to this type. 
    /// <see cref="OnRemoved"/> is always delivered as removals carry no payload to type-check.
    /// </summary>
    /// <remarks>Use <see langword="null"/> to accept any type.</remarks>
    Type? ValueType { get; }

    void OnSet(string scopeName, string key, object value, DateTimeOffset? expiresAt);
    void OnRemoved(string scopeName, string key);
}

public sealed class CacheChangeNotificationOptions
{
    /// <summary>
    /// Max pending notifications buffered before new ones are dropped.
    /// <see langword="null"/> = unbounded (default).
    /// </summary>
    public int? MaxPendingNotifications { get; set; }
}

internal readonly record struct CacheChangeEntry(string ScopeName, string Key, byte[]? PayloadBytes, DateTimeOffset? ExpiresAt);

internal interface ICacheChangeDispatcher
{
    void Publish(in CacheChangeEntry change);
}

internal class CacheChangeDispatcherService(
    IServiceProvider serviceProvider, IEnumerable<ICacheChangeListener> listeners,
    CacheChangeNotificationOptions options, ILogger<CacheChangeDispatcherService> logger) 
        : BackgroundService, ICacheChangeDispatcher
{
    private readonly List<ICacheChangeListener> _listeners = [.. listeners];
    private readonly Dictionary<string, ICacheEntrySerializer> _serializers = [];

    private readonly Channel<CacheChangeEntry> _channel = options.MaxPendingNotifications is { } max and > 0 ?
        Channel.CreateBounded<CacheChangeEntry>(new BoundedChannelOptions(max)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        }) :
        Channel.CreateUnbounded<CacheChangeEntry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    public void Publish(in CacheChangeEntry change) => _channel.Writer.TryWrite(change);

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (_listeners.Count == 0)
        {
            return;
        }

        const int BatchSize = 64;

        var reader = _channel.Reader;
        var buffer = new List<CacheChangeEntry>(BatchSize);

        try
        {
            while (await reader.WaitToReadAsync(cancellationToken))
            {
                buffer.Clear();

                while (buffer.Count < BatchSize && reader.TryRead(out var entry))
                {
                    buffer.Add(entry);
                }

                foreach (var entry in buffer)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    Dispatch(in entry);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ignore
        }
    }

    private void Dispatch(in CacheChangeEntry entry)
    {
        object? payloadValue = null;

        if (entry.PayloadBytes is { Length: > 0 } bytes)
        {
            try
            {
                payloadValue = GetSerializer(entry.ScopeName).Deserialize(bytes);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to deserialize cache change. Scope={Scope} Key={Key}", entry.ScopeName, entry.Key);
                return;
            }
        }

        foreach (var listener in _listeners)
        {
            if (!HandlesScope(listener, entry.ScopeName))
            {
                continue;
            }

            try
            {
                if (payloadValue is { } value)
                {
                    listener.OnSet(entry.ScopeName, entry.Key, value, entry.ExpiresAt);
                }
                else
                {
                    listener.OnRemoved(entry.ScopeName, entry.Key);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Cache change listener {Listener} threw. Scope = {Scope}, Key = {Key}", listener.GetType(), entry.ScopeName, entry.Key);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HandlesScope(ICacheChangeListener listener, string scope)
    {
        var scopes = listener.ScopeNames;
        if (scopes.Length == 0)
        {
            return true; // acts as a wildcard.
        }

        for (int i = 0; i < scopes.Length; i++)
        {
            if (string.Equals(scopes[i], scope, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ICacheEntrySerializer GetSerializer(string scope)
    {
        if (!_serializers.TryGetValue(scope, out var serializer))
        {
            serializer = serviceProvider.GetRequiredKeyedService<ICacheEntrySerializer>(scope);
            _serializers[scope] = serializer;
        }

        return serializer;
    }
}