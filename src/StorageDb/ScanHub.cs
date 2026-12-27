using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace StorageDb;

/// <summary>
/// Broadcasts scan events to every open browser (Server-Sent Events), so a phone can act
/// as a remote scanner for the PC: scan on the phone, the item opens on the PC.
/// </summary>
public class ScanHub
{
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();

    // Browsers currently waiting for a scan (move / into mode), refreshed by heartbeat
    private readonly ConcurrentDictionary<string, DateTime> _claims = new();
    private static readonly TimeSpan ClaimTtl = TimeSpan.FromSeconds(30);

    public void Claim(string client, bool active)
    {
        if (active) _claims[client] = DateTime.UtcNow + ClaimTtl;
        else _claims.TryRemove(client, out _);
    }

    /// <summary>True if a browser other than <paramref name="client"/> is waiting for a scan.</summary>
    public bool IsClaimedByOther(string? client)
    {
        var now = DateTime.UtcNow;
        foreach (var (c, until) in _claims)
        {
            if (until < now) { _claims.TryRemove(c, out _); continue; }
            if (c != client) return true;
        }
        return false;
    }

    /// <summary>Open browsers listening for scans (including the sender's own page).</summary>
    public int Listeners => _subscribers.Count;

    public void Publish(object evt)
    {
        var json = JsonSerializer.Serialize(evt, JsonSerializerOptions.Web);
        foreach (var ch in _subscribers.Values) ch.Writer.TryWrite(json);
    }

    public async Task Stream(HttpContext ctx, CancellationToken appStopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, appStopping);
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";

        var id = Guid.NewGuid();
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest });
        _subscribers[id] = ch;
        var ct = linked.Token;
        try
        {
            await ctx.Response.WriteAsync(": connected\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                // wake up at least every 20 s to send a keep-alive comment
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                string msg;
                try { msg = await ch.Reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { msg = ""; }
                await ctx.Response.WriteAsync(msg.Length > 0 ? $"data: {msg}\n\n" : ": ping\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _subscribers.TryRemove(id, out _);
        }
    }
}
