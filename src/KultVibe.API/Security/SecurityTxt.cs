namespace KultVibe.API.Security;

/// <summary>G3: /.well-known/security.txt (RFC 9116). Expires rolls forward so it never goes stale.</summary>
public static class SecurityTxt
{
    public const string Path = "/.well-known/security.txt";
    public const string Contact = "mailto:hello@kultvibe.com";

    public static string Body(DateTimeOffset now, string host)
    {
        // First day of the month, about six months out: inside RFC 9116's "less than a year" advice.
        var expires = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(6);
        return $"Contact: {Contact}\n" +
               $"Expires: {expires:yyyy-MM-dd'T'HH:mm:ss'Z'}\n" +
               "Preferred-Languages: en\n" +
               $"Canonical: https://{host}{Path}\n";
    }

    public static Task WriteAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return Task.CompletedTask;
        }
        var time = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "public, max-age=86400";
        return HttpMethods.IsHead(context.Request.Method)
            ? Task.CompletedTask
            : context.Response.WriteAsync(Body(time.GetUtcNow(), context.Request.Host.Value ?? "api.kultvibe.com"));
    }
}
