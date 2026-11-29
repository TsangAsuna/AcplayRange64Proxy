namespace AcplayRange64Proxy;

/// <summary>
/// Parsed form of a client Range header.
/// </summary>
public readonly record struct ClientRange(RangeKind Kind, long Start, long? End, long SuffixLength)
{
    public static readonly ClientRange Absent = new(RangeKind.Absent, 0, null, 0);
}

public enum RangeKind
{
    /// <summary>No Range header — whole resource.</summary>
    Absent,
    /// <summary>bytes=A-B</summary>
    Bounded,
    /// <summary>bytes=A-</summary>
    OpenEnded,
    /// <summary>bytes=-N (last N bytes).</summary>
    Suffix,
}

/// <summary>
/// Upstream request plan derived from a client range plus what the origin
/// (the dandanplay Acplay streamer) is known to accept.
/// </summary>
public readonly record struct UpstreamPlan(
    long Start,
    long? Length,
    long DownstreamCap,
    long Skip)
{
    /// <summary>The upstream body must be truncated after this many bytes
    /// (open-ended upstream serving a bounded client request); <= 0 means
    /// stream to EOF.</summary>
    public bool HasCap => DownstreamCap > 0;
}

/// <summary>
/// Range rewrite decisions for origins that parse bounded Range bounds with
/// Int32 (dandanplay Acplay streamer, kaedei/dandanplay#31): a bounded
/// request whose start or end crosses 2,147,483,647 is answered HTTP 500,
/// while open-ended requests (bytes=N-) are served at full speed from any
/// anchor, including past the limit. Verified empirically against the
/// origin; mirrors what ffmpeg's http protocol does for seeks.
/// </summary>
public static class RangeRewrite
{
    public const long Int32Limit = 2_147_483_647;

    /// <summary>Parse a Range request header. Unparseable input returns
    /// Absent (let the origin answer it untouched).</summary>
    public static ClientRange Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return ClientRange.Absent;
        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return ClientRange.Absent;
        var spec = value["bytes=".Length..].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return ClientRange.Absent;
        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            // bytes=-N
            if (!long.TryParse(right, out var suffix) || suffix <= 0) return ClientRange.Absent;
            return new ClientRange(RangeKind.Suffix, 0, null, suffix);
        }
        if (!long.TryParse(left, out var start) || start < 0) return ClientRange.Absent;
        if (right.Length == 0) return new ClientRange(RangeKind.OpenEnded, start, null, 0);
        if (!long.TryParse(right, out var end) || end < start) return ClientRange.Absent;
        return new ClientRange(RangeKind.Bounded, start, end, 0);
    }

    /// <summary>Decide the upstream request for a parsed client range.</summary>
    public static UpstreamPlan Plan(ClientRange range)
    {
        switch (range.Kind)
        {
            case RangeKind.Suffix:
                // Suffix ranges always 500 on the origin; the handler resolves
                // the total first (bytes=0-0 probe) and re-plans via
                // PlanSuffix, so this arm is unreachable in practice.
                return new UpstreamPlan(0, null, 0, 0);

            case RangeKind.OpenEnded:
                // The origin serves open-ended ranges from any anchor,
                // including past Int32. Verbatim passthrough, no cap.
                return new UpstreamPlan(range.Start, null, 0, 0);

            case RangeKind.Bounded:
                var start = range.Start;
                var end = range.End!.Value;
                if (start <= Int32Limit && end <= Int32Limit)
                {
                    // Origin serves this bounded request as-is.
                    return new UpstreamPlan(start, end - start + 1, 0, 0);
                }
                // Crossing the limit: upstream bounded fails, open-ended
                // from the true anchor works. The caller caps the downstream
                // body at the requested length.
                return new UpstreamPlan(start, null, end - start + 1, 0);

            default:
                return new UpstreamPlan(0, null, 0, 0);
        }
    }

    /// <summary>Plan for a suffix range once the resource total is known.</summary>
    public static UpstreamPlan PlanSuffix(long total, long suffixLength)
    {
        if (total <= 0 || suffixLength <= 0 || suffixLength > total)
            return new UpstreamPlan(0, null, 0, 0);
        var start = total - suffixLength;
        if (start <= Int32Limit && total - 1 <= Int32Limit)
        {
            // Fully inside Int32: the origin serves the bounded form.
            return new UpstreamPlan(start, suffixLength, 0, 0);
        }
        // End of file is past the limit: bounded is unservable, but the
        // origin serves open-ended from any anchor, so anchor at the true
        // start and cap the downstream body at suffixLength.
        return new UpstreamPlan(start, null, suffixLength, 0);
    }
}
