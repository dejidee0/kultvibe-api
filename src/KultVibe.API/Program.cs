using System.Threading.RateLimiting;
using KultVibe.API.Auth;
using KultVibe.API.Middleware;
using KultVibe.API.Security;
using KultVibe.API.Realtime;
using KultVibe.Application;
using KultVibe.Infrastructure;
using KultVibe.Infrastructure.Persistence;
using KultVibe.Shared.Constants;
using KultVibe.Shared.Wrappers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);

// ---- Layer registration (Clean Architecture composition root) ----
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
// E1: Data Protection key ring (encrypted with DataProtection:MasterKey) and the blind-index key.
KultVibe.Infrastructure.Identity.DataProtectionSetup.AddFieldEncryption(builder.Services, builder.Configuration, builder.Environment.ContentRootPath, builder.Environment.IsProduction());

// ---- Identity module: JWT bearer, Admin policy (Basic only until the first admin exists), auth rate limits ----
builder.AddIdentityModule();

// ---- Profiles, Compete, Notifications (SignalR), Admin and AI modules (Phase 2, Prompt 3) ----
builder.AddPhase2Module();
builder.AddGlobalRateLimits();
builder.AddCloudflareOriginLock();
// F1: Sentry error reporting, only when Sentry:Dsn is configured (scrubbed, no PII).
builder.AddSentryMonitoring();
// JSON bodies are small (uploads go straight to Cloudinary): cap every request body at 1 MB (C4).
const long MaxRequestBodyBytes = 1_048_576;
builder.WebHost.ConfigureKestrel(o => { o.AddServerHeader = false; o.Limits.MaxRequestBodySize = MaxRequestBodyBytes; });
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(o => o.MaxRequestBodySize = MaxRequestBodyBytes);

// ---- CORS: Master Plan 2.5, CORS__AllowedOrigins ----
const string corsPolicyName = "KultVibeFrontend";
var allowedOrigins = builder.Configuration["CORS:AllowedOrigins"]?
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    ?? Array.Empty<string>();

// Never fall back to "any origin" in Production: refuse to start instead.
if (builder.Environment.IsProduction() && allowedOrigins.Length == 0)
{
    throw new InvalidOperationException(
        "CORS:AllowedOrigins is empty. Production requires at least one allowed origin " +
        "(comma-separated, e.g. https://www.kultvibe.com). Set it in appsettings.Production.json " +
        "or the CORS__AllowedOrigins environment variable.");
}

builder.Services.AddCors(options =>
{
    options.AddPolicy(corsPolicyName, policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
        else
        {
            // No origins configured outside Production (e.g. first local run): permissive dev-only policy.
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
        }
    });
});

// ---- Rate limiting: 429 on repeated waitlist signups (Master Plan Phase 1 Error Cases) ----
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.OnRejected = async (context, cancellationToken) =>
    {
        // Tell the client when to try again (B4). Fixed windows report the time left in the window.
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromSeconds(60);
        context.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var policy = context.HttpContext.GetEndpoint()?.Metadata
            .GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
        var message = policy == RateLimitPolicies.WaitlistSignup
            ? "Too many signup attempts. Please try again later."
            : "Too many requests. Please try again later.";
        await Problems.WriteAsync(context.HttpContext, StatusCodes.Status429TooManyRequests, message);
    };

    // Strict per-IP limit on the email lookup so it cannot be used to enumerate signups.
    options.AddPolicy(RateLimitPolicies.WaitlistExists, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = RateLimitPolicies.WaitlistExistsPermitLimit,
                Window = TimeSpan.FromMinutes(RateLimitPolicies.WaitlistExistsWindowMinutes),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    options.AddPolicy(RateLimitPolicies.WaitlistSignup, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true
            }));
});

// ---- Controllers, Swagger ----
// C5: every failed ApiResponse becomes an ApiProblem; binding errors never show parser internals.
builder.Services.AddControllers(o => o.Filters.Add<ProblemResultFilter>())
    .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = Problems.InvalidModelState);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "KultVibe API",
        Version = "v1",
        Description = "Africa's competitive creator platform - waitlist and accounts"
    });

    c.AddSecurityDefinition("basic", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "basic",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Admin endpoints only until the first admin account exists"
    });
    c.AddSecurityDefinition("bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "15-minute access token from /api/auth/login, /verify-otp or /refresh"
    });
});

// E3: every log provider writes through the scrubber (no tokens, passwords, OTPs, full emails or phones).
builder.Services.AddLogScrubbing();
builder.Services.AddSingleton<SecuritySpikeMonitor>();

var app = builder.Build();

// Fail before touching the database if accounts are open without a signing secret.
app.ValidateIdentityConfiguration();

// Phone verification needs a configured Termii account (API key, base URL and an approved sender ID).
if (app.Configuration.GetValue<bool>("Features:PhoneVerification")
    && !(app.Configuration.GetSection(KultVibe.Infrastructure.ExternalServices.Sms.TermiiOptions.SectionName)
        .Get<KultVibe.Infrastructure.ExternalServices.Sms.TermiiOptions>()?.IsConfigured ?? false))
{
    throw new InvalidOperationException(
        "Features:PhoneVerification is true but Termii is not configured. Set Termii:ApiKey, Termii:BaseUrl and " +
        "Termii:SenderId (approved sender ID), or turn Features:PhoneVerification off.");
}

// Turnstile needs its server secret once switched on.
if (app.Configuration.GetValue<bool>("Features:Turnstile") && string.IsNullOrWhiteSpace(app.Configuration["Turnstile:SecretKey"]))
    throw new InvalidOperationException("Features:Turnstile is true but Turnstile:SecretKey is not set.");

// ---- Apply pending EF Core migrations on startup ----
// E2: the app can run as a least-privilege database user. Schema changes then use a separate login
// (ConnectionStrings:MigrationConnection, the database owner). Database:MigrateOnStartup=false skips
// them entirely, for when migrations are applied as a separate step. See docs/SECURITY.md.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
    {
        var migrationConnection = app.Configuration.GetConnectionString("MigrationConnection");
        if (string.IsNullOrWhiteSpace(migrationConnection))
        {
            db.Database.Migrate();
        }
        else
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(migrationConnection).Options;
            using var owner = new ApplicationDbContext(options);
            owner.Database.Migrate();
        }
    }
    // E1: encrypt any phone numbers and OAuth ids stored before field encryption (no-op afterwards).
    await KultVibe.Infrastructure.Identity.FieldEncryptionBackfill.RunAsync(db,
        scope.ServiceProvider.GetRequiredService<KultVibe.Application.Identity.IFieldProtector>(), app.Logger);
    // Prompt 6 E: sample players, organisations and tournaments on staging only. The seeder itself refuses
    // Production and does nothing in any environment other than exactly "Staging".
    if (app.Environment.IsEnvironment(KultVibe.Infrastructure.Persistence.StagingSeeder.EnvironmentName))
        await KultVibe.Infrastructure.Persistence.StagingSeeder.RunAsync(db, app.Environment.EnvironmentName,
            scope.ServiceProvider.GetRequiredService<TimeProvider>(), app.Logger);
}

// ---- Middleware pipeline ----
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();
// F2: outside the exception handler so it sees the final status of every response.
app.UseMiddleware<SecuritySpikeMiddleware>();
app.UseMiddleware<ExceptionHandlingMiddleware>();

// ACME challenge files must be reachable without HTTPS redirects or authentication.
PhysicalFileProvider? wellKnownFiles = null;
try
{
    var wellKnownPath = Path.Combine(app.Environment.ContentRootPath, ".well-known");
    Directory.CreateDirectory(wellKnownPath);
    wellKnownFiles = new PhysicalFileProvider(wellKnownPath);
    app.Lifetime.ApplicationStopped.Register(wellKnownFiles.Dispose);
}
catch
{
    wellKnownFiles?.Dispose();
    wellKnownFiles = null;
    app.Logger.LogWarning("ACME file serving could not be initialized.");
}

app.UseWhen(context => context.Request.Path.StartsWithSegments("/.well-known"), branch =>
{
    // G3: RFC 9116 security contact, served from code (deploys never touch the .well-known folder).
    branch.Use((context, next) => context.Request.Path.Equals(SecurityTxt.Path, StringComparison.OrdinalIgnoreCase)
        ? SecurityTxt.WriteAsync(context)
        : next());
    if (wellKnownFiles is not null)
    {
        branch.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = wellKnownFiles,
            RequestPath = "/.well-known",
            ServeUnknownFileTypes = true
        });
    }

    // Missing files also bypass the rest of the pipeline, including HTTPS redirection.
    branch.Run(context =>
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    });
});

// Origin lock (Features:CloudflareOnly, off by default) and the real client IP behind Cloudflare.
app.UseCloudflareOriginLock();

// Empty error responses (unknown route, wrong method, body too large) get the same problem body.
app.UseStatusCodePages(async statusContext =>
{
    var http = statusContext.HttpContext;
    if (http.Response.StatusCode >= 400 && http.Response.ContentType is null && !http.Response.HasStarted)
        await Problems.WriteAsync(http, http.Response.StatusCode, Problems.DefaultMessage(http.Response.StatusCode));
});

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseCors(corsPolicyName);
// Authentication first so rate limits can count writes per signed-in user; it only reads the token.
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapControllers();
app.MapHub<KultVibeHub>(KultVibeHub.Path).RequireCors(corsPolicyName);

app.Run();

// Exposed for WebApplicationFactory-based integration tests.
public partial class Program { }
