namespace AcplayRange64Proxy;

/// <summary>`--selftest`: pure-logic asserts, no network.</summary>
public static class RangeRewriteSelfTest
{
    public static int Run()
    {
        var failures = 0;
        void Check(bool condition, string name)
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition) failures++;
        }

        // Parsing
        var absent = RangeRewrite.Parse(null);
        Check(absent.Kind == RangeKind.Absent, "null Range -> Absent");
        var bounded = RangeRewrite.Parse("bytes=1000-1999");
        Check(bounded.Kind == RangeKind.Bounded && bounded.Start == 1000 && bounded.End == 1999, "bounded parse");
        var open = RangeRewrite.Parse("bytes=2300000000-");
        Check(open.Kind == RangeKind.OpenEnded && open.Start == 2_300_000_000, "open-ended parse");
        var suffix = RangeRewrite.Parse("bytes=-7898");
        Check(suffix.Kind == RangeKind.Suffix && suffix.SuffixLength == 7898, "suffix parse");
        Check(RangeRewrite.Parse("bytes=abc").Kind == RangeKind.Absent, "garbage -> Absent");

        // Planning: inside Int32 stays bounded verbatim
        var p1 = RangeRewrite.Plan(RangeRewrite.Parse("bytes=1000-1999"));
        Check(p1.Start == 1000 && p1.Length == 1000 && !p1.HasCap, "inside-limit bounded verbatim");

        // Planning: start crossing the limit -> open-ended from true anchor
        var p2 = RangeRewrite.Plan(RangeRewrite.Parse("bytes=2300000000-2300004095"));
        Check(p2.Start == 2_300_000_000 && p2.Length is null && p2.DownstreamCap == 4096,
            "crossing bounded -> open-ended true anchor + cap");

        // Planning: end crossing the limit -> open-ended from own start
        var p3 = RangeRewrite.Plan(RangeRewrite.Parse("bytes=2000000000-2542641452"));
        Check(p3.Start == 2_000_000_000 && p3.Length is null && p3.DownstreamCap == 542_641_453,
            "end-crossing bounded -> open-ended own start + cap");

        // Planning: open-ended always verbatim (any anchor)
        var p4 = RangeRewrite.Plan(RangeRewrite.Parse("bytes=2530000000-"));
        Check(p4.Start == 2_530_000_000 && p4.Length is null && !p4.HasCap,
            "open-ended any anchor verbatim");

        // Suffix planning once total known (total past the limit)
        var p5 = RangeRewrite.PlanSuffix(2_542_641_453, 7898);
        Check(p5.Start == 2_542_641_453 - 7898 && p5.Length is null && p5.DownstreamCap == 7898,
            "suffix past limit -> open-ended at total-N + cap");
        var p6 = RangeRewrite.PlanSuffix(100_000_000, 7898);
        Check(p6.Start == 99_992_102 && p6.Length == 7898 && !p6.HasCap,
            "suffix inside limit -> bounded verbatim");

        Console.WriteLine(failures == 0 ? "SELFTEST OK" : $"SELFTEST FAILED ({failures})");
        return failures;
    }
}
