using System.Net;
using System.Text.Json;
using KultVibe.Domain.Exceptions;
using KultVibe.Shared.Wrappers;

namespace KultVibe.API.Middleware;

/// <summary>
/// Catches DomainException subtypes thrown anywhere in the request pipeline and turns them
/// into the standard ApiResponse envelope with the matching HTTP status from Master Plan 2.2.
/// Anything unhandled becomes a 500 with no internal details leaked to the client.
/// </summary>
public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (statusCode, response) = exception switch
        {
            KultVibe.Domain.Exceptions.ValidationException ex =>
                (HttpStatusCode.BadRequest, ApiResponse.FailureResponse("Validation failed", ex.Errors)),

            ConflictException ex =>
                (HttpStatusCode.Conflict, ApiResponse.FailureResponse(ex.Message)),

            NotFoundException ex =>
                (HttpStatusCode.NotFound, ApiResponse.FailureResponse(ex.Message)),

            BusinessRuleException ex =>
                (HttpStatusCode.UnprocessableEntity, ApiResponse.FailureResponse(ex.Message)),

            UnauthorizedException ex =>
                (HttpStatusCode.Unauthorized, ApiResponse.FailureResponse(ex.Message)),

            // The code (e.g. "EmailNotVerified") lets the frontend route without parsing the message.
            ForbiddenException ex =>
                (HttpStatusCode.Forbidden, ApiResponse.FailureResponse(ex.Message, ex.Code is null ? null : new List<string> { ex.Code })),

            TooManyRequestsException ex =>
                (HttpStatusCode.TooManyRequests, ApiResponse.FailureResponse(ex.Message)),

            // Malformed or oversized requests detected by the server (for example a body over the 1 MB cap).
            Microsoft.AspNetCore.Http.BadHttpRequestException ex =>
                ((HttpStatusCode)ex.StatusCode, ApiResponse.FailureResponse(Problems.DefaultMessage(ex.StatusCode))),

            _ => (HttpStatusCode.InternalServerError, ApiResponse.FailureResponse("An unexpected error occurred"))
        };

        if (statusCode == HttpStatusCode.InternalServerError)
        {
            // The stack trace goes to the log only; the client gets the correlation id to quote.
            _logger.LogError(exception, "Unhandled exception processing {Method} {Path} ({CorrelationId})", context.Request.Method, context.Request.Path, context.TraceIdentifier);
        }
        else
        {
            _logger.LogWarning("{ExceptionType}: {Message}", exception.GetType().Name, exception.Message);
        }

        // Headers already set (CORS, security) are kept; a response that has started cannot be replaced.
        if (context.Response.HasStarted) return;
        if (exception is TooManyRequestsException limited)
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling((limited.RetryAfter ?? TimeSpan.FromSeconds(60)).TotalSeconds)).ToString();
        await Problems.WriteAsync(context, (int)statusCode, response.Message, response.Errors);
    }
}
