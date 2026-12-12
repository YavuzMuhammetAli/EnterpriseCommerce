using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;

namespace EnterpriseCommerce.Notification.Application.Preferences;

/// <summary>One category as the API lists it. A mandatory category is always enabled.</summary>
public sealed record CategoryPreferenceView(string Category, bool Mandatory, bool Enabled);

/// <summary>A subject's preferences. <see cref="Version" /> is the API's <c>ETag</c>: it covers every category.</summary>
public sealed record PreferencesView(long Version, IReadOnlyList<CategoryPreferenceView> Categories);

public enum PreferenceStatus
{
    /// <summary><c>200</c>: read, changed, or a repeat whose value already held.</summary>
    Ok,

    /// <summary><c>400</c>: the body has no <c>enabled</c> value.</summary>
    Invalid,

    /// <summary><c>404 category-not-found</c>.</summary>
    CategoryNotFound,

    /// <summary><c>409 category-mandatory</c>, whatever the value.</summary>
    Mandatory,

    /// <summary><c>428</c>: no <c>If-Match</c> header.</summary>
    PreconditionRequired,

    /// <summary><c>412</c>: a malformed tag, or one that is not current.</summary>
    PreconditionFailed,
}

public sealed record PreferenceResult(PreferenceStatus Status, PreferencesView? Value = null, IReadOnlyDictionary<string, string[]>? Errors = null);

/// <summary>
/// The subject's preferences (ADR-040 section 8, NOTIFICATION_API_CONTRACT.md section 4). The order of checks is the
/// contract's: the route and body (<c>404</c>, <c>400</c>), the mandatory rule (<c>409</c>), the <c>If-Match</c> header
/// (<c>428</c>, <c>412</c> for a malformed tag), then under the row lock the tag (<c>412</c>).
/// </summary>
public sealed class PreferenceCommands(IPreferenceStore store)
{
    public async Task<PreferencesView> GetAsync(string subject, CancellationToken cancellationToken)
    {
        RequireSubject(subject);
        return ToView(await store.GetAsync(subject, cancellationToken));
    }

    public async Task<PreferenceResult> UpdateAsync(
        string subject,
        string? categoryName,
        bool? enabled,
        EntityTagPrecondition precondition,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        RequireSubject(subject);

        if (!NotificationCategories.TryParse(categoryName, out var category))
        {
            return new PreferenceResult(PreferenceStatus.CategoryNotFound);
        }

        if (enabled is null)
        {
            return new PreferenceResult(PreferenceStatus.Invalid, Errors: new Dictionary<string, string[]> { ["enabled"] = ["enabled must be true or false."] });
        }

        if (PreferencePolicy.IsMandatory(category))
        {
            return new PreferenceResult(PreferenceStatus.Mandatory);
        }

        switch (precondition.Kind)
        {
            case EntityTagKind.Missing:
                return new PreferenceResult(PreferenceStatus.PreconditionRequired);
            case EntityTagKind.Malformed:
                return new PreferenceResult(PreferenceStatus.PreconditionFailed);
        }

        var written = await store.ChangeAsync(subject, category, enabled.Value, precondition.Version, correlationId, cancellationToken);
        return written.Kind == PreferenceWriteKind.VersionMismatch
            ? new PreferenceResult(PreferenceStatus.PreconditionFailed)
            : new PreferenceResult(PreferenceStatus.Ok, ToView(written.State));
    }

    private static PreferencesView ToView(PreferenceState state) => new(
        state.Version,
        NotificationCategories.All
            .Select(category => new CategoryPreferenceView(category.ToString(), PreferencePolicy.IsMandatory(category), state.IsEnabled(category)))
            .ToList());

    private static void RequireSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new ArgumentException("The subject must come from the token.", nameof(subject));
        }
    }
}
