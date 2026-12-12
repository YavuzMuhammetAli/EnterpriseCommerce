using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>The customer's own history: scoped by the subject in the query itself, newest first, paged.</summary>
public sealed class NotificationQueryStoreTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private async Task<NotificationAggregate> InsertForAsync(string subject, DateTimeOffset createdAt)
    {
        var notification = Seed.Customer(createdAt);
        var claimed = createdAt;
        notification.Claim("w", claimed.AddMinutes(1), claimed, Seed.Policy, Seed.NoJitter);
        notification.AssignRecipientSubject("w", subject);
        await Seed.InsertAsync(database, notification);
        return notification;
    }

    [Fact]
    public async Task TheHistory_IsTheSubjectsOwn_NewestFirst_AndPaged()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var mine = new List<NotificationAggregate>();
        for (var i = 0; i < 5; i++)
        {
            mine.Add(await InsertForAsync("customer-a", now.AddMinutes(-i)));
        }

        await InsertForAsync("customer-b", now);
        await Seed.InsertAsync(database, Seed.Security(now));
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = scope.ServiceProvider.GetRequiredService<INotificationQueryStore>();
        Assert.True(PageRequest.TryCreate(1, 2, out var firstPage, out _));
        Assert.True(PageRequest.TryCreate(3, 2, out var lastPage, out _));

        var first = await store.ListAsync("customer-a", firstPage, TestContext.Current.CancellationToken);
        var last = await store.ListAsync("customer-a", lastPage, TestContext.Current.CancellationToken);

        Assert.Equal((5, 1, 2), (first.TotalCount, first.PageNumber, first.PageSize));
        Assert.Equal(mine.Take(2).Select(n => n.Id), first.Items.Select(n => n.Id));
        Assert.Equal([mine[4].Id], last.Items.Select(n => n.Id));
        Assert.All(first.Items.Concat(last.Items), n => Assert.Equal("customer-a", n.RecipientSubject));
    }

    [Fact]
    public async Task OneNotification_IsFoundOnlyByItsOwner_AndSubjectsAreCaseSensitive()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var alice = await InsertForAsync("Alice", now);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = scope.ServiceProvider.GetRequiredService<INotificationQueryStore>();
        Assert.True(PageRequest.TryCreate(null, null, out var page, out _));

        Assert.NotNull(await store.FindAsync("Alice", alice.Id, TestContext.Current.CancellationToken));
        Assert.Null(await store.FindAsync("alice", alice.Id, TestContext.Current.CancellationToken));
        Assert.Null(await store.FindAsync("someone-else", alice.Id, TestContext.Current.CancellationToken));
        Assert.Null(await store.FindAsync("Alice", Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Empty((await store.ListAsync("alice", page, TestContext.Current.CancellationToken)).Items);
        Assert.Equal(0, (await store.ListAsync("alice", page, TestContext.Current.CancellationToken)).TotalCount);
    }

    [Fact]
    public async Task AnAggregate_FromTheHistory_CarriesTheViewFields()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var notification = await InsertForAsync("customer-view", now);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();

        var found = await scope.ServiceProvider.GetRequiredService<INotificationQueryStore>().FindAsync("customer-view", notification.Id, TestContext.Current.CancellationToken);

        Assert.Equal(("order-confirmed", Seed.OrderNumber, NotificationStatus.Processing), (found!.Kind.Key, found.Reference, found.Status));
    }
}
