using System.Text;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests.Application;

internal sealed class FakeClock : IDatabaseClock
{
    public DateTimeOffset Now { get; set; } = TestData.T0;

    public int Reads { get; private set; }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Task.FromResult(Now);
    }
}

/// <summary>An in-memory work store. The aggregates are shared with the test, so it also plays the part of the database row's lease check.</summary>
internal sealed class FakeWorkStore : INotificationWorkStore
{
    private readonly Dictionary<Guid, NotificationAggregate> _rows = [];

    public Dictionary<Guid, byte[]> Contents { get; } = [];

    /// <summary>When true the next saves answer "lease lost".</summary>
    public bool LeaseLost { get; set; }

    public List<NotificationStatus> SavedStatuses { get; } = [];

    public List<NotificationAggregate> Children { get; } = [];

    public int Saves => SavedStatuses.Count;

    public NotificationAggregate Add(NotificationAggregate notification)
    {
        _rows[notification.Id] = notification;
        return notification;
    }

    public Task<NotificationAggregate?> LoadAsync(Guid notificationId, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.GetValueOrDefault(notificationId));

    public Task<byte[]?> GetProtectedContentAsync(Guid notificationId, CancellationToken cancellationToken) =>
        Task.FromResult(Contents.GetValueOrDefault(notificationId));

    public Task<bool> SaveAsync(NotificationAggregate notification, string leaseOwner, IReadOnlyList<NotificationAggregate> newNotifications, CancellationToken cancellationToken)
    {
        SavedStatuses.Add(notification.Status);
        if (LeaseLost)
        {
            return Task.FromResult(false);
        }

        foreach (var child in newNotifications.Where(child => Children.All(existing => existing.IdempotencyKey != child.IdempotencyKey)))
        {
            Children.Add(child);
        }

        return Task.FromResult(true);
    }
}

internal sealed class FakeOrders : IOrderNotificationContextClient
{
    public OrderContextAnswer Answer { get; set; } = OrderContextAnswer.Found(Context());

    public int Calls { get; private set; }

    public static OrderNotificationContext Context(Guid? tenantId = null, string subject = "customer-1", Guid? orderId = null) =>
        new(orderId ?? TestData.OrderId, tenantId ?? TestData.TenantId, TestData.OrderNumber, subject, "Confirmed", "EUR", 59.90m, 2);

    public Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Answer);
    }
}

internal sealed class FakeAddresses : IRecipientAddressResolver
{
    public AddressAnswer Answer { get; set; } = AddressAnswer.Deliverable("customer@example.test");

    public List<string> Subjects { get; } = [];

    public Task<AddressAnswer> ResolveAsync(string subject, string? correlationId, CancellationToken cancellationToken)
    {
        Subjects.Add(subject);
        return Task.FromResult(Answer);
    }
}

internal sealed class FakeDirectory : IMerchantRecipientDirectory
{
    public MerchantRecipientsAnswer Answer { get; set; } =
        MerchantRecipientsAnswer.Found([new MerchantRecipient("owner-1", MerchantRecipientRole.Owner), new MerchantRecipient("admin-1", MerchantRecipientRole.Admin)]);

    public int Calls { get; private set; }

    public Task<MerchantRecipientsAnswer> GetAsync(Guid tenantId, string? correlationId, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Answer);
    }
}

internal sealed class FakeProtector : ISecurityContentProtector
{
    public bool FailToUnprotect { get; set; }

    public byte[] Protect(SecurityEmailContent content) => Encoding.UTF8.GetBytes($"{content.Recipient}\n{content.Link}");

    public UnprotectResult Unprotect(byte[] ciphertext)
    {
        if (FailToUnprotect)
        {
            return UnprotectResult.Failure;
        }

        var parts = Encoding.UTF8.GetString(ciphertext).Split('\n');
        return UnprotectResult.Success(new SecurityEmailContent(parts[0], parts[1]));
    }
}

internal sealed class FakeRenderer : ITemplateRenderer
{
    public bool Throws { get; set; }

    public List<(NotificationKind Kind, int Version, string Culture, string? Link)> Calls { get; } = [];

    public RenderedEmail Render(NotificationKind kind, int templateVersion, string culture, IReadOnlyDictionary<string, string> data, string? link)
    {
        Calls.Add((kind, templateVersion, culture, link));
        return Throws
            ? throw new TemplateRenderException("missing placeholder")
            : new RenderedEmail($"subject {kind.Key}", $"text {link}", $"<p>{link}</p>", templateVersion, culture);
    }
}

internal sealed class FakeSender : IEmailSender
{
    private readonly Queue<EmailSendResult> _results = new();

    public EmailSendResult Default { get; set; } = EmailSendResult.Accepted(TimeSpan.FromMilliseconds(12), "provider-1");

    public Exception? Throw { get; set; }

    public List<EmailMessage> Messages { get; } = [];

    /// <summary>What the notification looked like when the send started: the attempt must already be in flight and saved.</summary>
    public Action<EmailMessage>? OnSend { get; set; }

    public void Enqueue(params EmailSendResult[] results)
    {
        foreach (var result in results)
        {
            _results.Enqueue(result);
        }
    }

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        Messages.Add(message);
        OnSend?.Invoke(message);
        if (Throw is not null)
        {
            throw Throw;
        }

        return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : Default);
    }
}

internal sealed class FakePreferenceStore : IPreferenceStore
{
    private readonly Dictionary<string, List<NotificationPreference>> _preferences = [];

    private readonly Dictionary<string, long> _versions = [];

    public List<PreferenceChange> Audit { get; } = [];

    public int Reads { get; private set; }

    public Task<PreferenceState> GetAsync(string subject, CancellationToken cancellationToken)
    {
        Reads++;
        return Task.FromResult(StateOf(subject));
    }

    public Task<PreferenceWriteResult> ChangeAsync(string subject, NotificationCategory category, bool enabled, long expectedVersion, string? correlationId, CancellationToken cancellationToken)
    {
        if (_versions.GetValueOrDefault(subject) != expectedVersion)
        {
            return Task.FromResult(new PreferenceWriteResult(PreferenceWriteKind.VersionMismatch, StateOf(subject)));
        }

        var rows = _preferences.TryGetValue(subject, out var found) ? found : _preferences[subject] = [];
        var existing = rows.SingleOrDefault(row => row.Category == category);
        PreferenceChange? change;
        if (existing is null)
        {
            var created = NotificationPreference.Create(subject, category, enabled, TestData.T0, correlationId, out change);
            if (created is not null)
            {
                rows.Add(created);
            }
        }
        else
        {
            change = existing.SetEnabled(enabled, TestData.T0, correlationId);
        }

        if (change is null)
        {
            return Task.FromResult(new PreferenceWriteResult(PreferenceWriteKind.Unchanged, StateOf(subject)));
        }

        Audit.Add(change);
        _versions[subject] = _versions.GetValueOrDefault(subject) + 1;
        return Task.FromResult(new PreferenceWriteResult(PreferenceWriteKind.Changed, StateOf(subject)));
    }

    public void Set(string subject, NotificationCategory category, bool enabled) =>
        ChangeAsync(subject, category, enabled, _versions.GetValueOrDefault(subject), null, CancellationToken.None).GetAwaiter().GetResult();

    private PreferenceState StateOf(string subject) => new(
        _versions.GetValueOrDefault(subject),
        _preferences.TryGetValue(subject, out var rows) ? rows.ToDictionary(row => row.Category, row => row.Enabled) : []);
}

internal sealed class FakeStagingStore : INotificationStagingStore
{
    public List<NotificationAggregate> Rows { get; } = [];

    public Task<bool> TryAddAsync(NotificationAggregate notification, CancellationToken cancellationToken)
    {
        if (Rows.Any(row => row.IdempotencyKey == notification.IdempotencyKey))
        {
            return Task.FromResult(false);
        }

        Rows.Add(notification);
        return Task.FromResult(true);
    }
}

internal sealed class FakeSecurityStore : ISecurityEmailStore
{
    public Dictionary<string, (NotificationAggregate Notification, byte[] Content, string Fingerprint)> Rows { get; } = [];

    /// <summary>A row a concurrent request inserts between the lookup and the insert.</summary>
    public ExistingSecurityEmail? RaceWinner { get; set; }

    public int Adds { get; private set; }

    public Task<ExistingSecurityEmail?> FindAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult(Rows.TryGetValue(idempotencyKey, out var row) ? new ExistingSecurityEmail(row.Notification.Id, row.Notification.Status, row.Fingerprint) : null);

    public Task<SecurityEmailAddResult> AddAsync(NotificationAggregate notification, byte[] protectedContent, string fingerprint, CancellationToken cancellationToken)
    {
        Adds++;
        if (RaceWinner is not null)
        {
            return Task.FromResult(SecurityEmailAddResult.AlreadyThere(RaceWinner));
        }

        Rows[notification.IdempotencyKey] = (notification, protectedContent, fingerprint);
        return Task.FromResult(SecurityEmailAddResult.NewlyAdded);
    }
}

internal sealed class FakeQueryStore : INotificationQueryStore
{
    public List<NotificationAggregate> Rows { get; } = [];

    /// <summary>When true the store ignores the subject, like a defective query would.</summary>
    public bool IgnoreSubject { get; set; }

    public PageRequest? LastPage { get; private set; }

    public Task<Page<NotificationAggregate>> ListAsync(string subject, PageRequest page, CancellationToken cancellationToken)
    {
        LastPage = page;
        var mine = Rows
            .Where(row => IgnoreSubject || row.RecipientSubject == subject)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .ToList();
        return Task.FromResult(new Page<NotificationAggregate>(mine.Skip(page.Skip).Take(page.PageSize).ToList(), page.Page, page.PageSize, mine.Count));
    }

    public Task<NotificationAggregate?> FindAsync(string subject, Guid notificationId, CancellationToken cancellationToken) =>
        Task.FromResult(Rows.FirstOrDefault(row => row.Id == notificationId && (IgnoreSubject || row.RecipientSubject == subject)));
}
