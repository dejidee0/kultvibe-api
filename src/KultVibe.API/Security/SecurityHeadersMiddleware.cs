namespace KultVibe.API.Security;

/// <summary>
/// C1. Response headers on every API response, errors included. The API serves JSON only, so its CSP
/// allows nothing; Swagger UI (when enabled) gets just enough to render. IIS's Server and
/// X-Powered-By headers are removed in web.config (they are added outside the app).
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    public const string ApiCsp = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    public const string SwaggerCsp = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    public const string Hsts = "max-age=31536000; includeSubDomains";

    private readonly RequestDelegate _next;
    public SecurityHeadersMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(static state =>
        {
            var ctx = (HttpContext)state;
            var headers = ctx.Response.Headers;
            if (ctx.Request.IsHttps) headers.StrictTransportSecurity = Hsts;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = ctx.Request.Path.StartsWithSegments("/swagger") ? SwaggerCsp : ApiCsp;
            headers.Remove("Server");
            headers.Remove("X-Powered-By");
            return Task.CompletedTask;
        }, context);
        return _next(context);
    }
}
