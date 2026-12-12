using EnterpriseCommerce.Notification.Application;
using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>The host environment of a harness without a host: Development, so the development sink is allowed (the real host decides the same way).</summary>
internal sealed class TestHostEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Development;

    public string ApplicationName { get; set; } = "Notification.Tests";

    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>A jitter source that answers one value: 0.5 is no jitter.</summary>
internal sealed class FixedJitter(double value = 0.5) : IJitterSource
{
    public double NextUnit() => value;
}

/// <summary>Builders of aggregates and rows for the persistence tests.</summary>
internal static class Seed
{
    public static readonly Guid TenantId = Guid.Parse("0193c0a0-2222-7000-8000-000000000002");

    public const string OrderNumber = "EC-0000000042";

    public static readonly RetryPolicy Policy = RetryPolicy.Default;

    public static readonly IJitterSource NoJitter = new FixedJitter();

    public static TemplateData Data(NotificationKind kind)
    {
        var values = new Dictionary<string, string?>();
        foreach (var spec in kind.Keys)
        {
            values[spec.Name] = spec.Format switch
            {
                TemplateValueFormat.OrderNumber => OrderNumber,
                TemplateValueFormat.Amount => "59.90",
                TemplateValueFormat.CurrencyCode => "EUR",
                TemplateValueFormat.CarrierName => "Parcel Express",
                _ => "TRACK-123",
            };
        }

        Assert.True(TemplateData.TryCreate(kind, values, out var data, out var error), error);
        return data;
    }

    /// <summary>A pending customer notification for its own order, due at <paramref name="now" />.</summary>
    public static NotificationAggregate Customer(DateTimeOffset now, NotificationKind? kind = null, Guid? orderId = null, string? correlationId = "corr-1")
    {
        kind ??= NotificationKind.OrderConfirmed;
        var order = orderId ?? Guid.CreateVersion7();
        return NotificationAggregate.Create(
            Guid.CreateVersion7(),
            kind,
            IdempotencyKeys.Customer(kind, order),
            new NotificationOrigin(Guid.CreateVersion7(), correlationId, "cause-1"),
            TenantId,
            order,
            null,
            Data(kind),
            "en",
            now);
    }

    public static NotificationAggregate MerchantParent(DateTimeOffset now, Guid? orderId = null)
    {
        var order = orderId ?? Guid.CreateVersion7();
        return NotificationAggregate.Create(
            Guid.CreateVersion7(),
            NotificationKind.MerchantOrderReceived,
            IdempotencyKeys.MerchantParent(order),
            new NotificationOrigin(Guid.CreateVersion7(), "corr-1", "cause-1"),
            TenantId,
            order,
            null,
            Data(NotificationKind.MerchantOrderReceived),
            "en",
            now);
    }

    public static NotificationAggregate Security(DateTimeOffset now, DateTimeOffset? expiresAt = null) =>
        NotificationAggregate.Create(
            Guid.CreateVersion7(),
            NotificationKind.AccountConfirmation,
            IdempotencyKeys.Security("svc-identity", Guid.CreateVersion7()),
            new NotificationOrigin(null, "corr-1", "corr-1"),
            null,
            null,
            null,
            TemplateData.Empty,
            "en",
            now,
            expiresAt);

    /// <summary>Inserts the notifications as they are, with their attempts.</summary>
    public static async Task InsertAsync(SqlServerTestDatabase database, params NotificationAggregate[] notifications)
    {
        await using var context = database.CreateContext();
        context.Notifications.AddRange(notifications.Select(NotificationMapper.ToRow));
        context.DeliveryAttempts.AddRange(notifications.SelectMany(n => n.DeliveryAttempts.Select(a => NotificationMapper.ToRow(n.Id, a))));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public static async Task InsertContentAsync(SqlServerTestDatabase database, NotificationAggregate notification, byte[]? ciphertext = null)
    {
        await using var context = database.CreateContext();
        context.ProtectedContents.Add(new ProtectedContentRow
        {
            NotificationId = notification.Id,
            Ciphertext = ciphertext ?? [1, 2, 3],
            ExpiresAt = notification.ExpiresAt.ToUniversalTime(),
        });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public static async Task<DateTimeOffset> DatabaseNowAsync(SqlServerTestDatabase database) =>
        await database.ScalarAsync<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)");
}

/// <summary>
/// The Infrastructure's own DI registrations over a real database, without a web host: the stores, the claim store and the
/// delivery runner exactly as the host builds them. A test registers its fake ports through <c>configure</c>, which runs
/// first, so the "not configured" fallbacks do not replace them.
/// </summary>
internal sealed class StoreHarness : IAsyncDisposable
{
    private StoreHarness(ServiceProvider provider) => Provider = provider;

    public ServiceProvider Provider { get; }

    public static StoreHarness Create(SqlServerTestDatabase database, Action<IServiceCollection>? configure = null, IDictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:NotificationDatabase"] = database.ConnectionString };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());
        services.AddSingleton(new SecurityEmailIntakeSettings { AllowedLinkOrigins = ["https://accounts.example.test"] });
        services.AddSingleton(new EventStagingSettings());
        configure?.Invoke(services);
        services.AddNotificationApplication().AddNotificationInfrastructure(configuration);
        return new StoreHarness(services.BuildServiceProvider());
    }

    public AsyncServiceScope Scope() => Provider.CreateAsyncScope();

    public T Singleton<T>()
        where T : notnull => Provider.GetRequiredService<T>();

    public ValueTask DisposeAsync() => Provider.DisposeAsync();
}

/// <summary>Reads of the rows behind the stores, for assertions.</summary>
internal static class Rows
{
    public static async Task<NotificationRow> NotificationAsync(SqlServerTestDatabase database, Guid id)
    {
        await using var context = database.CreateContext();
        return await context.Notifications.AsNoTracking().SingleAsync(n => n.Id == id, TestContext.Current.CancellationToken);
    }

    public static async Task<List<DeliveryAttemptRow>> AttemptsAsync(SqlServerTestDatabase database, Guid id)
    {
        await using var context = database.CreateContext();
        return await context.DeliveryAttempts.AsNoTracking().Where(a => a.NotificationId == id).OrderBy(a => a.Number).ToListAsync(TestContext.Current.CancellationToken);
    }

    public static async Task<bool> HasContentAsync(SqlServerTestDatabase database, Guid id) =>
        await database.ScalarAsync<int>("SELECT COUNT(*) FROM ProtectedContents WHERE NotificationId = @id", ("@id", id)) == 1;
}
