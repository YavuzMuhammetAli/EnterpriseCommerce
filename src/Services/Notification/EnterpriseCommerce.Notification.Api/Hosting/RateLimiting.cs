using System.Threading.RateLimiting;
using EnterpriseCommerce.Notification.Api.Common;
using EnterpriseCommerce.Notification.Application.Common;

namespace EnterpriseCommerce.Notification.Api.Hosting;

/// <summary>
/// The limiter of the public routes (NOTIFICATION_API_CONTRACT.md section 2.2). Configuration section
/// <c>Notification:RateLimiting</c>: a fixed window per authenticated subject.
/// </summary>
internal sealed class NotificationRateLimitSettings
{
    public const string SectionName = "Notification:RateLimiting";

    public const int DefaultPermitLimit = 60;
    public const int DefaultWindowSeconds = 60;
    public const int MaxPermitLimit = 10_000;
    public const int MaxWindowSeconds = 3_600;

    /// <summary>Requests one subject may make in a window.</summary>
    public int PermitLimit { get; set; } = DefaultPermitLimit;

    /// <summary>The length of the window, in seconds.</summary>
    public int WindowSeconds { get; set; } = DefaultWindowSeconds;

    public IEnumerable<string> Validate()
    {
        if (PermitLimit is < 1 or > MaxPermitLimit)
        {
            yield return $"{SectionName}:PermitLimit must be between 1 and {MaxPermitLimit}.";
        }

        if (WindowSeconds is < 1 or > MaxWindowSeconds)
        {
            yield return $"{SectionName}:WindowSeconds must be between 1 and {MaxWindowSeconds}.";
        }
    }
}

/// <summary>
/// A fixed-window limiter partitioned by the authenticated subject, so one subject can never use another's allowance. It
/// lives in the instance's memory (a production gate: no distributed counter) and drops the state of idle subjects by itself.
/// </summary>
internal sealed class SubjectRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly int _windowSeconds;

    public SubjectRateLimiter(NotificationRateLimitSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _windowSeconds = settings.WindowSeconds;
        _limiter = PartitionedRateLimiter.Create<string, string>(subject => RateLimitPartition.GetFixedWindowLimiter(
            subject,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = settings.PermitLimit,
                Window = TimeSpan.FromSeconds(settings.WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    }

    /// <summary>Takes one permit of the subject. <see langword="null" /> when allowed, otherwise the whole seconds to wait.</summary>
    public int? TryAcquire(string subject)
    {
        using var lease = _limiter.AttemptAcquire(subject);
        if (lease.IsAcquired)
        {
            return null;
        }

        var wait = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? (int)Math.Ceiling(retryAfter.TotalSeconds) : _windowSeconds;
        return Math.Clamp(wait, 1, _windowSeconds);
    }

    public void Dispose() => _limiter.Dispose();
}

internal static class RateLimiting
{
    public static IServiceCollection AddNotificationRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var settings = configuration.GetSection(NotificationRateLimitSettings.SectionName).Get<NotificationRateLimitSettings>()
            ?? new NotificationRateLimitSettings();
        var problems = settings.Validate().ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Notification rate limiting configuration: {string.Join(" ", problems)}");
        }

        services.AddSingleton(settings);
        services.AddSingleton<SubjectRateLimiter>();
        return services;
    }

    /// <summary>
    /// Limits an endpoint group per subject. It runs as an endpoint filter, after authorization, because only then is the
    /// subject known whichever of the two user schemes authenticated it. A request over the limit answers <c>429</c> with
    /// <c>Retry-After</c> before it reads a body or reaches the database.
    /// </summary>
    public static TBuilder WithSubjectRateLimit<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var httpContext = context.HttpContext;
            if (EnterpriseCommerce.BuildingBlocks.Authentication.CallerClaims.UserSubjectOf(httpContext.User) is { } subject
                && httpContext.RequestServices.GetRequiredService<SubjectRateLimiter>().TryAcquire(subject) is { } retryAfter)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                NotificationMetrics.RecordRateLimited();
                return Problems.Problem(StatusCodes.Status429TooManyRequests, "rate-limited", "Too many requests. Try again later.");
            }

            return await next(context);
        });
}
