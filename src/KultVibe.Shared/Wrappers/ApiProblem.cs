namespace KultVibe.Shared.Wrappers;

/// <summary>Read-only view of any <see cref="ApiResponse{T}"/>, so error results can be recognised without knowing T.</summary>
public interface IApiResponse
{
    bool Success { get; }
    string Message { get; }
    List<string>? Errors { get; }
}

/// <summary>
/// Every error response (Prompt 5, C5): the usual envelope (success, data, message, errors) plus the RFC 9457
/// ProblemDetails fields and a correlation id that also appears in the X-Correlation-ID header and in the
/// server log, so a user's report can be matched to the log line. Never contains stack traces.
/// Served as application/problem+json.
/// </summary>
public sealed class ApiProblem : IApiResponse
{
    public bool Success => false;
    public object? Data => null;
    public string Message { get; init; } = string.Empty;
    public List<string>? Errors { get; init; }

    public string Type { get; init; } = "about:blank";
    public string Title { get; init; } = string.Empty;
    public int Status { get; init; }
    public string? Instance { get; init; }
    public string CorrelationId { get; init; } = string.Empty;
}
