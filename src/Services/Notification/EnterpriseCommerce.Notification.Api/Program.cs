using EnterpriseCommerce.Notification.Api.Diagnostics;
using EnterpriseCommerce.Notification.Api.ExceptionHandling;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Api.Notifications;
using EnterpriseCommerce.Notification.Api.Preferences;
using EnterpriseCommerce.Notification.Api.Security;
using EnterpriseCommerce.Notification.Api.SecurityEmails;
using EnterpriseCommerce.Notification.Application;
using EnterpriseCommerce.Notification.Infrastructure;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

// Structured logging from the "Serilog" configuration section. The host owns its logger instead of the process-wide
// static Log.Logger, so every host instance (including test hosts) keeps its own sinks.
builder.Services.AddSerilog(
    (services, logger) => logger
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Service", "Notification"),
    preserveStaticLogger: true);

// No request body above the limit reaches the application, whatever the endpoint.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = RequestLimits.MaxRequestBodyBytes);

// Unhandled exceptions and empty error responses become RFC 9457 problem details, with the correlation ID.
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = context =>
    {
        context.ProblemDetails.Instance ??= $"{context.HttpContext.Request.Method} {context.HttpContext.Request.Path}";
        if (CorrelationIdMiddleware.Get(context.HttpContext) is { } correlationId)
        {
            context.ProblemDetails.Extensions["correlationId"] = correlationId;
        }
    });
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddOpenApi();
builder.Services.AddNotificationHealthChecks();
builder.Services.AddNotificationApplicationSettings(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services
    .AddNotificationApplication()
    .AddNotificationInfrastructure(builder.Configuration);
builder.AddNotificationDataProtection();
builder.AddNotificationSecurity();
builder.Services.AddNotificationRateLimiting(builder.Configuration);

var app = builder.Build();

// Development only, behind an explicit flag: deployed environments run migrations as a separate step.
if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Notification:Database:ApplyMigrationsAtStartup"))
{
    await app.Services.ApplyNotificationMigrationsAsync(CancellationToken.None);
}

app.UseMiddleware<CorrelationIdMiddleware>();

// No answer of the public API may be kept by a shared cache, a problem or a refusal included: the middleware sets the header
// before any later component answers (authentication refusals never reach an endpoint filter).
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/internal"))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    }

    await next();
});
app.UseExceptionHandler();
app.UseStatusCodePages();

// Request logs carry the path only, never the query string or headers (ADR-017 section 11, ADR-042 section 3).
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    options.GetLevel = (httpContext, _, exception) =>
        exception is not null || httpContext.Response.StatusCode >= StatusCodes.Status500InternalServerError
            ? LogEventLevel.Error
            : httpContext.Request.Path.StartsWithSegments("/health")
                ? LogEventLevel.Verbose
                : LogEventLevel.Information;
});

app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

app.MapNotificationHealthChecks();
app.MapSecurityEmailEndpoints();
app.MapNotificationEndpoints();
app.MapPreferenceEndpoints();

// Start and wait explicitly instead of app.RunAsync(). RunAsync disposes the host the moment the start fails, and a host that
// refuses to start (invalid configuration, validated at startup) then races the integration tests' host factory, which still
// reads the host's services to wait for the start: the factory reported an ObjectDisposedException instead of the
// configuration error. A failed start now propagates unchanged; a started host is still disposed on shutdown, as RunAsync does.
await app.StartAsync();
try
{
    await app.WaitForShutdownAsync();
}
finally
{
    await app.DisposeAsync();
}

/// <summary>The entry point, visible to the integration tests' host factory.</summary>
public partial class Program;
