using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>Preferences with their audit (ADR-040 section 8): the subject's version moves exactly when a value changes.</summary>
public sealed class NotificationPreferenceStoreTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private const NotificationCategory Optional = NotificationCategory.MerchantOrderActivity;

    private static async Task<PreferenceWriteResult> ChangeAsync(StoreHarness harness, string subject, bool enabled, long version, string? correlation = "corr-1")
    {
        await using var scope = harness.Scope();
        return await scope.ServiceProvider.GetRequiredService<IPreferenceStore>().ChangeAsync(subject, Optional, enabled, version, correlation, TestContext.Current.CancellationToken);
    }

    private static async Task<PreferenceState> GetAsync(StoreHarness harness, string subject)
    {
        await using var scope = harness.Scope();
        return await scope.ServiceProvider.GetRequiredService<IPreferenceStore>().GetAsync(subject, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ASubjectWithoutChanges_HasVersionZero_AndTheDefaults()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);

        var state = await GetAsync(harness, "fresh-subject");

        Assert.Equal(0, state.Version);
        Assert.Empty(state.Stored);
        Assert.True(state.IsEnabled(Optional));
    }

    [Fact]
    public async Task AChange_IsPersisted_Audited_AndMovesTheVersion()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);

        var changed = await ChangeAsync(harness, "subject-1", false, 0, "corr-77");

        Assert.Equal(PreferenceWriteKind.Changed, changed.Kind);
        Assert.Equal(1, changed.State.Version);
        Assert.False(changed.State.IsEnabled(Optional));
        var state = await GetAsync(harness, "subject-1");
        Assert.Equal((1L, false), (state.Version, state.IsEnabled(Optional)));

        var audit = Assert.Single(await database.RowsAsync("SELECT * FROM PreferenceChanges WHERE Subject = 'subject-1'"));
        Assert.Equal(("MerchantOrderActivity", true, false, "corr-77"), ((string)audit["Category"]!, (bool)audit["OldValue"]!, (bool)audit["NewValue"]!, (string)audit["CorrelationId"]!));

        var enabledAgain = await ChangeAsync(harness, "subject-1", true, 1);
        Assert.Equal((PreferenceWriteKind.Changed, 2L), (enabledAgain.Kind, enabledAgain.State.Version));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = 'subject-1'"));
        Assert.True((await GetAsync(harness, "subject-1")).IsEnabled(Optional));
    }

    [Fact]
    public async Task ARepeat_OfTheSameValue_ChangesNothing_AndWritesNoAudit()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);

        var defaultValue = await ChangeAsync(harness, "subject-2", true, 0);
        Assert.Equal((PreferenceWriteKind.Unchanged, 0L), (defaultValue.Kind, defaultValue.State.Version));

        await ChangeAsync(harness, "subject-2", false, 0);
        var repeat = await ChangeAsync(harness, "subject-2", false, 1);

        Assert.Equal((PreferenceWriteKind.Unchanged, 1L), (repeat.Kind, repeat.State.Version));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = 'subject-2'"));
    }

    [Fact]
    public async Task AStaleVersion_IsRefused_AndNothingIsWritten()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        await ChangeAsync(harness, "subject-3", false, 0);

        var stale = await ChangeAsync(harness, "subject-3", true, 0);

        Assert.Equal((PreferenceWriteKind.VersionMismatch, 1L), (stale.Kind, stale.State.Version));
        Assert.False((await GetAsync(harness, "subject-3")).IsEnabled(Optional));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = 'subject-3'"));

        // Even a repeat of the stored value is refused with a stale version: the check comes first.
        Assert.Equal(PreferenceWriteKind.VersionMismatch, (await ChangeAsync(harness, "subject-3", false, 0)).Kind);
    }

    [Fact]
    public async Task ConcurrentChanges_WithOneVersion_LetExactlyOneWin()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(
            () => ChangeAsync(harness, "subject-4", i % 2 == 0, 0), TestContext.Current.CancellationToken)));

        // Four of them ask for the default (enabled): only a change away from it needs the lock to decide, and all tell the truth.
        Assert.Equal(1, results.Count(r => r.Kind == PreferenceWriteKind.Changed));
        Assert.All(results, r => Assert.True(r.Kind is PreferenceWriteKind.Changed or PreferenceWriteKind.VersionMismatch or PreferenceWriteKind.Unchanged));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = 'subject-4'"));
        Assert.Equal(1, (await GetAsync(harness, "subject-4")).Version);
    }

    [Fact]
    public async Task Subjects_AreKeptApart_IncludingByCase()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        await ChangeAsync(harness, "Bob", false, 0);

        var other = await GetAsync(harness, "bob");

        Assert.Equal(0, other.Version);
        Assert.True(other.IsEnabled(Optional));
        Assert.False((await GetAsync(harness, "Bob")).IsEnabled(Optional));
    }
}
