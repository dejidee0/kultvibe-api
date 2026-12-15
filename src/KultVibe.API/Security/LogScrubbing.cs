using System.Text.RegularExpressions;

namespace KultVibe.API.Security;

/// <summary>
/// E3. Masks secrets and personal data in every log line before any provider writes it: tokens (JWTs,
/// bearer values, refresh tokens), passwords, OTP codes, API keys, full emails and full phone numbers.
/// Values under sensitive names are dropped whatever they contain.
/// </summary>
public static partial class LogScrubber
{
    public const string Redacted = "[redacted]";
    /// <summary>Names whose values are always dropped.</summary>
    private static readonly string[] SensitiveNames =
    {
        "password", "passwd", "pwd", "authorization", "apikey", "api_key", "api-key", "otp", "code", "otpcode", "pin",
        "cookie", "set-cookie", "signature", "masterkey", "indexkey", "connectionstring", "recoverycode",
    };
    /// <summary>Suffixes that mark a sensitive name (NewPassword, RefreshToken, ClientSecret...). Not "code": StatusCode is fine.</summary>
    private static readonly string[] SensitiveSuffixes = { "password", "secret", "token", "apikey" };

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}")]
    private static partial Regex AuthHeader();

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9_])(""?(?:password|passwd|pwd|secret|token|access_?token|refresh_?token|api_?key|otp|code|pin|signature|kv_refresh|__Host-kv_refresh)""?\s*[:=]\s*)(""[^""]*""|[^\s,;&""}]+)")]
    private static partial Regex KeyValue();

    [GeneratedRegex(@"(?i)\b([a-z0-9._%+-])[a-z0-9._%+-]*@([a-z0-9-]+(?:\.[a-z0-9-]+)+)\b")]
    private static partial Regex Email();

    // Nigerian numbers (+234 / 234 / 0 prefixes) and any other 10 to 15 digit run that looks like a phone.
    [GeneratedRegex(@"(?<![\w-])(\+?234|0)?([789][01]\d)(\d{7})(?![\w-])")]
    private static partial Regex Phone();

    public static string? Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = Jwt().Replace(text, "[jwt]");
        s = AuthHeader().Replace(s, m => $"{m.Groups[1].Value} {Redacted}");
        s = KeyValue().Replace(s, m => m.Groups[1].Value + Redacted);
        s = Email().Replace(s, m => $"{m.Groups[1].Value}***@{m.Groups[2].Value}");
        s = Phone().Replace(s, m => $"{m.Groups[1].Value}{m.Groups[2].Value}*******");
        return s;
    }

    public static bool IsSensitiveName(string name)
    {
        var n = name.Replace("{", string.Empty).Replace("}", string.Empty).Replace("@", string.Empty).ToLowerInvariant();
        if (n == "originalformat") return false;
        return SensitiveNames.Contains(n) || SensitiveSuffixes.Any(s => n.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary>Fills a message template ("{Name}" holes) with already-scrubbed values.</summary>
    public static string Render(string template, IReadOnlyList<KeyValuePair<string, object?>> values)
    {
        var lookup = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in values) lookup.TryAdd(k, v);
        return HoleRegex().Replace(template, m =>
            m.Value.StartsWith("{{", StringComparison.Ordinal) ? "{" :
            m.Value == "}}" ? "}" :
            lookup.TryGetValue(m.Groups[1].Value, out var v) ? (v is null ? "(null)" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty) : m.Value);
    }

    [GeneratedRegex(@"{{|}}|{[@$]?([A-Za-z0-9_]+)(?:[,:][^}]*)?}")]
    private static partial Regex HoleRegex();

    public static object? ScrubValue(string name, object? value)
    {
        if (name == "{OriginalFormat}") return value;
        if (IsSensitiveName(name)) return Redacted;
        return value switch
        {
            null => null,
            string s => Scrub(s),
            _ when value.GetType().IsPrimitive || value is Guid or DateTime or DateTimeOffset or TimeSpan or decimal or Enum => value,
            _ => Scrub(value.ToString()),
        };
    }
}

/// <summary>Wraps a provider so every logger it creates writes scrubbed messages and state.</summary>
public sealed class ScrubbingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ILoggerProvider _inner;
    public ScrubbingLoggerProvider(ILoggerProvider inner) => _inner = inner;

    public ILogger CreateLogger(string categoryName) => new ScrubbingLogger(_inner.CreateLogger(categoryName));
    public void Dispose() => _inner.Dispose();
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) { if (_inner is ISupportExternalScope s) s.SetScopeProvider(scopeProvider); }

    private sealed class ScrubbingLogger : ILogger
    {
        private readonly ILogger _inner;
        public ScrubbingLogger(ILogger inner) => _inner = inner;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!_inner.IsEnabled(logLevel)) return;
            IReadOnlyList<KeyValuePair<string, object?>> values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.Select(p => new KeyValuePair<string, object?>(p.Key, LogScrubber.ScrubValue(p.Key, p.Value))).ToList()
                : Array.Empty<KeyValuePair<string, object?>>();
            // A value logged under a sensitive name (e.g. {Password}) is already inside the formatted text, where the
            // patterns cannot recognise it, so the message is re-rendered from the template with the scrubbed values.
            var template = values.FirstOrDefault(p => p.Key == "{OriginalFormat}").Value as string;
            var message = template is not null && values.Any(p => LogScrubber.IsSensitiveName(p.Key))
                ? LogScrubber.Render(template, values)
                : formatter(state, exception);
            message = LogScrubber.Scrub(message) ?? string.Empty;
            _inner.Log(logLevel, eventId, new ScrubbedState(message, values), exception, static (s, _) => s.Message);
        }
    }

    /// <summary>Structured state with the scrubbed values; ToString is the scrubbed message.</summary>
    private sealed class ScrubbedState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly IReadOnlyList<KeyValuePair<string, object?>> _values;
        public ScrubbedState(string message, IReadOnlyList<KeyValuePair<string, object?>> values) { Message = message; _values = values; }
        public string Message { get; }
        public KeyValuePair<string, object?> this[int index] => _values[index];
        public int Count => _values.Count;
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public override string ToString() => Message;
    }
}

public static class LogScrubbingExtensions
{
    /// <summary>Call after every logging provider is registered: each one is wrapped in the scrubber.</summary>
    public static IServiceCollection AddLogScrubbing(this IServiceCollection services)
    {
        var providers = services.Where(d => d.ServiceType == typeof(ILoggerProvider)).ToList();
        foreach (var d in providers)
        {
            services.Remove(d);
            services.AddSingleton<ILoggerProvider>(sp =>
            {
                var inner = d.ImplementationInstance as ILoggerProvider
                    ?? (d.ImplementationFactory is { } factory ? (ILoggerProvider)factory(sp)
                        : (ILoggerProvider)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!));
                return new ScrubbingLoggerProvider(inner);
            });
        }
        return services;
    }
}
