using AcplayRange64Proxy;

var upstreamBase = LaunchArgs.Resolve(args, "--upstream", Environment.GetEnvironmentVariable("upstream") ?? "http://127.0.0.1:30000").TrimEnd('/');
var listenUrl = LaunchArgs.Resolve(args, "--listen", Environment.GetEnvironmentVariable("listen") ?? "http://127.0.0.1:30001");

if (args.Contains("--selftest"))
{
    return RangeRewriteSelfTest.Run();
}

Console.WriteLine($"AcplayRange64Proxy: listen={listenUrl} upstream={upstreamBase}");
Console.WriteLine("Bounded Range requests whose bounds cross 2,147,483,647 are rewritten");
Console.WriteLine("to open-ended streams from the true anchor (kaedei/dandanplay#31).");

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(listenUrl);
builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o => o.AddServerHeader = false);

var app = builder.Build();

// One terminal handler; the request path is kept intact so upstream URLs are
// built verbatim from ctx.Request.Path.
app.Run(async ctx =>
{
    if (ctx.Request.Path.StartsWithSegments("/api/v1/stream"))
    {
        if (HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsGet(ctx.Request.Method))
        {
            await StreamProxy.Handle(ctx, upstreamBase);
        }
        else
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
        return;
    }
    await Passthrough.Handle(ctx, upstreamBase);
});

app.Run();
return 0;

internal static class LaunchArgs
{
    public static string Resolve(string[] argv, string name, string fallback)
    {
        for (var i = 0; i < argv.Length - 1; i++)
        {
            if (argv[i] == name) return argv[i + 1];
        }
        return fallback;
    }
}
