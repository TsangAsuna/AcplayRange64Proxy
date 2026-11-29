using System.Buffers;
using System.Text;

namespace AcplayRange64Proxy;

/// <summary>
/// Verbatim reverse proxy for the non-stream endpoints (library API, web UI).
/// </summary>
public static class Passthrough
{
    private static readonly string[] HopByHop =
    [
        "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade",
        "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "X-Accel-Buffering",
    ];

    public static async Task Handle(HttpContext ctx, string upstreamBase)
    {
        using var upstreamRequest = BuildUpstreamRequest(ctx, upstreamBase, includeBody: true);
        try
        {
            using var upstreamResponse = await Shared.Http.SendAsync(
                upstreamRequest, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);

            ctx.Response.StatusCode = (int)upstreamResponse.StatusCode;
            foreach (var (name, value) in upstreamResponse.Headers)
            {
                if (!HopByHop.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    ctx.Response.Headers[name] = value.ToArray();
                }
            }
            if (upstreamResponse.Content.Headers.ContentType is { } contentType)
            {
                ctx.Response.ContentType = contentType.ToString();
            }
            if (upstreamResponse.Content.Headers.ContentLength is { } length)
            {
                ctx.Response.ContentLength = length;
            }

            await using var body = await upstreamResponse.Content.ReadAsStreamAsync(ctx.RequestAborted);
            await body.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // Client went away; upstream cancellation is handled by disposal.
        }
        catch (HttpRequestException error)
        {
            await WriteBadGateway(ctx, $"upstream unreachable: {error.Message}");
        }
    }

    public static HttpRequestMessage BuildUpstreamRequest(
        HttpContext ctx, string upstreamBase, bool includeBody)
    {
        var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), BuildUri(ctx, upstreamBase));
        foreach (var header in ctx.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                HopByHop.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
        request.Headers.Host = new Uri(upstreamBase).Authority;
        if (includeBody && (ctx.Request.ContentLength is > 0 ||
                            ctx.Request.Headers.TransferEncoding.Count > 0))
        {
            request.Content = new StreamContent(ctx.Request.Body);
            if (ctx.Request.ContentType is { } requestContentType)
            {
                request.Content.Headers.TryAddWithoutValidation("Content-Type", requestContentType);
            }
        }
        return request;
    }

    public static Uri BuildUri(HttpContext ctx, string upstreamBase)
        => new(upstreamBase + ctx.Request.Path + ctx.Request.QueryString);

    public static async Task WriteBadGateway(HttpContext ctx, string message)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        var bytes = Encoding.UTF8.GetBytes(message);
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.ContentType = "text/plain";
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        }
    }

    public static bool IsHopByHop(string name) => HopByHop.Contains(name, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Range-aware proxy for /api/v1/stream/&lt;hash&gt;.
///
/// The origin parses the bounds of a *bounded* Range request with Int32 and
/// answers 500 once a bound crosses 2,147,483,647 (kaedei/dandanplay#31),
/// while open-ended requests (bytes=N-) stream at full speed from any
/// anchor, including past the limit. So:
///
/// - client bounded range fully inside the limit  -> verbatim;
/// - client bounded range crossing the limit      -> upstream open-ended
///   from the true anchor, downstream body capped to the requested length;
/// - client suffix range (bytes=-N)               -> probe the total, then
///   upstream open-ended from (total - N), capped;
/// - client open-ended                            -> verbatim from any anchor.
/// </summary>
public static class StreamProxy
{
    private static readonly string[] PassthroughHeaderDenyList =
    [
        "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Range",
    ];

    private static readonly Dictionary<string, CachedTotal> TotalCache = new();
    private static readonly object TotalLock = new();

    private sealed record CachedTotal(long Total, DateTimeOffset At);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    public static async Task Handle(HttpContext ctx, string upstreamBase)
    {
        var clientRangeHeader = ctx.Request.Headers.Range.Count > 0
            ? ctx.Request.Headers.Range.ToString()
            : null;
        var clientRange = RangeRewrite.Parse(clientRangeHeader);

        // Suffix ranges need the resource total before anything can be planned.
        if (clientRange.Kind == RangeKind.Suffix)
        {
            var total = await ResolveTotal(ctx, upstreamBase);
            if (total is null)
            {
                await Passthrough.WriteBadGateway(ctx, "cannot resolve resource size for suffix range");
                return;
            }
            var suffixPlan = RangeRewrite.PlanSuffix(total.Value, clientRange.SuffixLength);
            clientRange = new ClientRange(
                RangeKind.Bounded, suffixPlan.Start, suffixPlan.Start + suffixPlan.DownstreamCap - 1, 0);
        }

        var plan = RangeRewrite.Plan(clientRange);

        using var upstreamRequest = Passthrough.BuildUpstreamRequest(ctx, upstreamBase, includeBody: false);
        upstreamRequest.Headers.Range = plan.Length is { } length && length > 0
            ? new System.Net.Http.Headers.RangeHeaderValue(plan.Start, plan.Start + length - 1)
            : new System.Net.Http.Headers.RangeHeaderValue(plan.Start, null);

        HttpResponseMessage upstreamResponse;
        try
        {
            upstreamResponse = await Shared.Http.SendAsync(
                upstreamRequest, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        }
        catch (HttpRequestException error)
        {
            await Passthrough.WriteBadGateway(ctx, $"upstream unreachable: {error.Message}");
            return;
        }

        using (upstreamResponse)
        {
            var status = (int)upstreamResponse.StatusCode;
            // Anything the origin does not answer with content is passed
            // through untouched (404/416/500 of ranges we did not rewrite…).
            if (status != StatusCodes.Status200OK && status != StatusCodes.Status206PartialContent)
            {
                ctx.Response.StatusCode = status;
                foreach (var (name, value) in upstreamResponse.Headers)
                {
                    if (!Passthrough.IsHopByHop(name))
                    {
                        ctx.Response.Headers[name] = value.ToArray();
                    }
                }
                await upstreamResponse.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
                return;
            }

            var upstreamContentRange = upstreamResponse.Content.Headers.ContentRange;
            var upstreamStart = upstreamContentRange?.From ?? plan.Start;
            var upstreamTotal = upstreamContentRange?.Length;

            if (status == StatusCodes.Status200OK && plan.Start > 0)
            {
                // Origin ignored the Range (200 whole-file): discard the
                // prefix so the downstream range contract still holds.
                await DiscardAsync(upstreamResponse, plan.Start, ctx.RequestAborted);
            }

            ctx.Response.StatusCode = status;
            foreach (var (name, value) in upstreamResponse.Headers)
            {
                if (Passthrough.IsHopByHop(name))
                {
                    continue;
                }
                ctx.Response.Headers[name] = value.ToArray();
            }

            if (status == StatusCodes.Status206PartialContent && upstreamContentRange is not null)
            {
                // Rebuild Content-Range against the CLIENT's request, not the
                // possibly re-anchored upstream request.
                var clientStart = plan.Start - plan.Skip;
                var clientEnd = plan.HasCap
                    ? clientStart + plan.DownstreamCap - 1
                    : upstreamContentRange.To ?? (upstreamTotal is { } t ? t - 1 : clientStart);
                ctx.Response.Headers.ContentRange =
                    $"bytes {clientStart}-{clientEnd}/{upstreamTotal?.ToString() ?? "*"}";
            }

            if (plan.HasCap)
            {
                await CopyCappedAsync(upstreamResponse, ctx.Response.Body, plan.DownstreamCap, ctx.RequestAborted);
            }
            else
            {
                await using var body = await upstreamResponse.Content.ReadAsStreamAsync(ctx.RequestAborted);
                await body.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
        }
    }

    private static string BuildUpstreamRangeHeader(UpstreamPlan plan)
        => plan.Length is { } length && length > 0
            ? $"bytes={plan.Start}-{plan.Start + length - 1}"
            : $"bytes={plan.Start}-";

    private static async Task<long?> ResolveTotal(HttpContext ctx, string upstreamBase)
    {
        var hashPath = ctx.Request.Path + ctx.Request.QueryString;
        lock (TotalLock)
        {
            if (TotalCache.TryGetValue(hashPath, out var cached) &&
                DateTimeOffset.UtcNow - cached.At < CacheTtl)
            {
                return cached.Total;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, upstreamBase + hashPath);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        foreach (var header in ctx.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                PassthroughHeaderDenyList.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
        request.Headers.Host = new Uri(upstreamBase).Authority;

        using var response = await Shared.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        var total = response.Content.Headers.ContentRange?.Length;
        if (total is { } value)
        {
            lock (TotalLock)
            {
                TotalCache[hashPath] = new CachedTotal(value, DateTimeOffset.UtcNow);
            }
            return value;
        }
        return null;
    }

    private static async Task DiscardAsync(HttpResponseMessage response, long bytes, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = bytes;
            await using var body = await response.Content.ReadAsStreamAsync(token);
            while (remaining > 0)
            {
                var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                if (read == 0) return;
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CopyCappedAsync(
        HttpResponseMessage response, Stream downstream, long cap, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = cap;
            await using var body = await response.Content.ReadAsStreamAsync(token);
            while (remaining > 0)
            {
                var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                if (read == 0) return;
                var chunk = Math.Min(read, remaining);
                await downstream.WriteAsync(buffer.AsMemory(0, (int)chunk), token);
                remaining -= chunk;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>Shared upstream client: no fixed timeout — long streams.</summary>
public static class Shared
{
    public static readonly HttpClient Http = Create();

    private static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = false,
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return client;
    }
}
