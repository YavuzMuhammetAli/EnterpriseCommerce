using EnterpriseCommerce.Identity.Application.Security;
using EnterpriseCommerce.Identity.Domain.Accounts;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Identity.Application.Accounts;

/// <summary>The account facts that decide whether an email address is the verified address of an account.</summary>
/// <param name="Status">The account status.</param>
/// <param name="EmailConfirmed">Whether the account's email address is confirmed.</param>
/// <param name="NormalizedEmail">The normalized email address of the account, if any.</param>
/// <param name="Email">The account's address as stored, if any. Read only for the notification address (ADR-043); it never prints.</param>
public sealed record AccountEmailState(AccountStatus Status, bool EmailConfirmed, string? NormalizedEmail, string? Email = null)
{
    public override string ToString() => $"AccountEmailState {{ Status = {Status}, EmailConfirmed = {EmailConfirmed} }}";
}

/// <summary>The answer to "is this the verified email address of this active account?" (ADR-021).</summary>
public enum AccountEmailVerificationResult
{
    /// <summary>The account is active, its email is confirmed, and it equals the given address.</summary>
    Match,

    /// <summary>The account is active and confirmed, but its email is a different address.</summary>
    Mismatch,

    /// <summary>The account is active, but its email address is not confirmed.</summary>
    Unverified,

    /// <summary>The account is not active (for example disabled).</summary>
    Inactive,

    /// <summary>No account has this ID.</summary>
    NotFound,
}

/// <summary>
/// Answers, for a trusted service client, whether an email address is the verified address of an active account
/// (ADR-021, the internal verification API of IDENTITY_API_CONTRACT.md section 2.13). Tenant &amp; Merchant uses it to
/// accept a merchant invitation only for the invited address (decision D14).
/// </summary>
/// <remarks>
/// The caller sends the address it knows; Identity never returns an account's email address. The read is a single
/// projection with no change, run through the authoritative transaction so that a database failure surfaces as
/// <see cref="SecurityStateUnavailableException"/> (503) instead of an answer.
/// </remarks>
public sealed partial class VerifyAccountEmailHandler(
    IAuthoritativeSecurityTransaction transaction,
    ILogger<VerifyAccountEmailHandler> logger)
{
    public const string Operation = "account-email-verification";

    /// <param name="accountId">The account (user ID, <c>sub</c>).</param>
    /// <param name="normalizedEmail">The address to compare, normalized with <see cref="AccountEmail.TryNormalize"/>.</param>
    /// <param name="callerClientId">The authenticated service client, for the security log.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<AccountEmailVerificationResult> HandleAsync(
        string accountId,
        string normalizedEmail,
        string callerClientId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedEmail);

        var state = await transaction.ExecuteAsync(
            Operation,
            async (unit, ct) => TransactionDecision.Rollback(await unit.ReadAccountEmailStateAsync(accountId, ct)),
            cancellationToken);

        var result = Evaluate(state, normalizedEmail);
        LogVerified(logger, accountId, result, callerClientId);
        return result;
    }

    /// <summary>
    /// The decision, in a fixed order: unknown, then inactive, then unconfirmed, then the address comparison. Both
    /// addresses are normalized the same way (<see cref="AccountEmail.TryNormalize"/>), so the comparison is ordinal.
    /// </summary>
    public static AccountEmailVerificationResult Evaluate(AccountEmailState? state, string normalizedEmail) => state switch
    {
        null => AccountEmailVerificationResult.NotFound,
        { Status: not AccountStatus.Active } => AccountEmailVerificationResult.Inactive,
        { EmailConfirmed: false } => AccountEmailVerificationResult.Unverified,
        { NormalizedEmail: { } stored } when string.Equals(stored, normalizedEmail, StringComparison.Ordinal) => AccountEmailVerificationResult.Match,
        _ => AccountEmailVerificationResult.Mismatch,
    };

    [LoggerMessage(
        EventId = 3510,
        Level = LogLevel.Information,
        Message = "Account email verification for subject {Subject} answered {Result} to client {ClientId}")]
    private static partial void LogVerified(ILogger logger, string subject, AccountEmailVerificationResult result, string clientId);
}

/// <summary>The kinds of answer to "may Notification write to this account?" (ADR-043 section 2).</summary>
public enum NotificationAddressResult
{
    /// <summary>The account is active and its email is confirmed: the address is returned.</summary>
    Deliverable,

    /// <summary>The account is active, but its email is not confirmed.</summary>
    Unverified,

    /// <summary>The account is not active.</summary>
    Inactive,

    /// <summary>No account has this ID.</summary>
    NotFound,
}

/// <summary>The answer. <see cref="Email"/> is set only for <see cref="NotificationAddressResult.Deliverable"/>.</summary>
public sealed record NotificationAddressAnswer(NotificationAddressResult Result, string? Email)
{
    public override string ToString() => $"NotificationAddressAnswer {{ Result = {Result} }}";
}

/// <summary>
/// Answers Notification's question for one account (ADR-043 section 2, IDENTITY_API_CONTRACT.md): a narrow exception to
/// "a verdict, never the address" of ADR-021. The address is returned only for an active account with a confirmed email;
/// it is never logged. The read goes through the authoritative transaction, so a database failure is a 503.
/// </summary>
public sealed partial class ResolveNotificationAddressHandler(
    IAuthoritativeSecurityTransaction transaction,
    ILogger<ResolveNotificationAddressHandler> logger)
{
    public const string Operation = "account-notification-address";

    public async Task<NotificationAddressAnswer> HandleAsync(string accountId, string callerClientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var state = await transaction.ExecuteAsync(
            Operation,
            async (unit, ct) => TransactionDecision.Rollback(await unit.ReadAccountEmailStateAsync(accountId, ct)),
            cancellationToken);

        var answer = Evaluate(state);
        LogResolved(logger, answer.Result, callerClientId);
        return answer;
    }

    /// <summary>The decision, in a fixed order: unknown, then inactive, then unconfirmed, then the address.</summary>
    public static NotificationAddressAnswer Evaluate(AccountEmailState? state) => state switch
    {
        null => new(NotificationAddressResult.NotFound, null),
        { Status: not AccountStatus.Active } => new(NotificationAddressResult.Inactive, null),
        { EmailConfirmed: false } => new(NotificationAddressResult.Unverified, null),
        { Email: { Length: > 0 } email } => new(NotificationAddressResult.Deliverable, email),
        _ => new(NotificationAddressResult.Unverified, null),
    };

    [LoggerMessage(
        EventId = 3511,
        Level = LogLevel.Information,
        Message = "Notification address lookup answered {Result} to client {ClientId}")]
    private static partial void LogResolved(ILogger logger, NotificationAddressResult result, string clientId);
}
