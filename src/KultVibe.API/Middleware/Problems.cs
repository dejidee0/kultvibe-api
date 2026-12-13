using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;

namespace KultVibe.API.Middleware;

/// <summary>Builds and writes <see cref="ApiProblem"/> error bodies (C5).</summary>
public static class Problems
{
    public const string ContentType = "application/problem+json";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static ApiProblem Create(HttpContext context, int status, string message, List<string>? errors = null) => new()
    {
        Message = message,
        Errors = errors,
        Status = status,
        Title = ReasonPhrases.GetReasonPhrase(status),
        Instance = context.Request.Path.HasValue ? context.Request.Path.Value : null,
        CorrelationId = context.TraceIdentifier,
    };

    public static async Task WriteAsync(HttpContext context, int status, string message, List<string>? errors = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = ContentType;
        await context.Response.WriteAsync(JsonSerializer.Serialize(Create(context, status, message, errors), Json), context.RequestAborted);
    }

    /// <summary>Plain messages for empty error responses (unknown route, wrong method, and so on).</summary>
    public static string DefaultMessage(int status) => status switch
    {
        404 => "Not found",
        405 => "That method is not allowed here",
        413 => "The request is too large",
        415 => "Send the request body as JSON",
        _ => ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } phrase ? phrase : "The request failed",
    };

    /// <summary>
    /// Model-binding errors without parser internals (type names, byte positions): malformed JSON and
    /// wrong value types become short, field-level messages.
    /// </summary>
    public static IActionResult InvalidModelState(ActionContext context)
    {
        var errors = new List<string>();
        foreach (var (key, entry) in context.ModelState)
        {
            foreach (var error in entry.Errors)
            {
                var field = FieldName(key);
                var raw = error.ErrorMessage;
                string message;
                if (error.Exception is not null || raw.Contains("Path:", StringComparison.Ordinal) || raw.Contains("LineNumber", StringComparison.Ordinal))
                    message = field is null ? "The request body is not valid JSON" : $"{field} has an invalid value";
                else if (string.IsNullOrWhiteSpace(raw))
                    message = field is null ? "The request is not valid" : $"{field} is not valid";
                else
                    message = raw.Length > 200 ? raw[..200] : raw;
                if (!errors.Contains(message)) errors.Add(message);
            }
        }
        if (errors.Count == 0) errors.Add("The request is not valid");
        return new ObjectResult(Create(context.HttpContext, 400, "Validation failed", errors)) { StatusCode = 400, ContentTypes = { ContentType } };
    }

    private static string? FieldName(string key)
    {
        var name = key.TrimStart('$').TrimStart('.');
        if (name.Length == 0 || name.Equals("request", StringComparison.OrdinalIgnoreCase)) return null;
        name = Regex.Replace(name, @"\[\d+\]", string.Empty);
        return name.Length > 60 ? name[..60] : name;
    }
}

/// <summary>Turns every failed ApiResponse result (from actions and short-circuiting filters) into an ApiProblem.</summary>
public sealed class ProblemResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: IApiResponse { Success: false } failed } result and not { Value: ApiProblem })
        {
            var status = result.StatusCode ?? 400;
            if (status < 400) return;
            context.Result = new ObjectResult(Problems.Create(context.HttpContext, status, failed.Message, failed.Errors)) { StatusCode = status, ContentTypes = { Problems.ContentType } };
        }
    }

    public void OnResultExecuted(ResultExecutedContext context) { }
}

/// <summary>
/// Gives each request a correlation id: the caller's X-Correlation-ID when it is short and plain, otherwise
/// the trace id. Echoed in the response header, used as HttpContext.TraceIdentifier and in every log scope.
/// </summary>
public sealed partial class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-ID";
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next; _logger = logger;
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{8,64}$")]
    private static partial Regex Safe();

    public async Task InvokeAsync(HttpContext context)
    {
        var inbound = context.Request.Headers[HeaderName].ToString();
        var id = Safe().IsMatch(inbound) ? inbound : Activity.Current?.TraceId.ToHexString() ?? Guid.NewGuid().ToString("N");
        context.TraceIdentifier = id;
        context.Response.OnStarting(() => { context.Response.Headers[HeaderName] = id; return Task.CompletedTask; });
        using (_logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
            await _next(context);
    }
}
