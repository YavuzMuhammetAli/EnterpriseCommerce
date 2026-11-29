using System.Data;
using EnterpriseCommerce.Payment.Application.Providers;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Payment.Infrastructure.Providers.Simulated;

/// <summary>The deterministic scenarios of the simulated provider, chosen by the synthetic payment method token (ADR-034 section 4).</summary>
internal static class SimulatedScenarios
{
    public const string Approve = "sim-approve";
    public const string Decline = "sim-decline";
    public const string TimeoutApprove = "sim-timeout-approve";
    public const string TimeoutDecline = "sim-timeout-decline";
    public const string DelayedApprove = "sim-delayed-approve";
    public const string DelayedDecline = "sim-delayed-decline";
    public const string UnavailableThenApprove = "sim-unavailable-then-approve";
    public const string Unavailable = "sim-unavailable";
    public const string RefundFailOnce = "sim-refund-fail-once";
    public const string RefundFail = "sim-refund-fail";
    public const string RefundTimeout = "sim-refund-timeout";

    public static IReadOnlyList<string> All { get; } =
        [Approve, Decline, TimeoutApprove, TimeoutDecline, DelayedApprove, DelayedDecline, UnavailableThenApprove, Unavailable, RefundFailOnce, RefundFail, RefundTimeout];
}

/// <summary>
/// The simulated payment provider (ADR-034 section 4): deterministic outcomes chosen by the synthetic method token, and a
/// <b>durable ledger</b> in the <c>simulator</c> schema of the Payment database, as an external provider's books. It uses
/// its own connections, never enlisted in Payment's transactions, so its operations survive a Payment restart exactly as
/// a remote provider's would, and reconciliation after a restart finds them.
/// </summary>
/// <remarks>
/// <para>
/// Idempotency: a key it knows always returns the recorded operation (the timeout scenarios answer <c>Unknown</c> on the
/// first call only, as a lost answer), and a repeated call never creates a second operation. A charge sent again with a
/// known key but another amount is answered <c>Unknown</c>, so the caller reconciles the original by query instead of
/// taking anything as failed. A refund needs a succeeded charge of the same amount and reference, and only one refund of a
/// charge can ever succeed.
/// </para>
/// <para>
/// It never throws for a database failure: the "provider" is then <c>Unavailable</c>. It logs no method token.
/// </para>
/// </remarks>
internal sealed partial class SimulatedPaymentProvider(
    IOptions<PaymentProviderOptions> options,
    IOptions<PaymentDatabaseOptions> database,
    ILogger<SimulatedPaymentProvider> logger) : IPaymentProvider
{
    private const string Charge = "Charge";
    private const string Refund = "Refund";
    private const string Succeeded = "Succeeded";
    private const string Declined = "Declined";
    private const string Failed = "Failed";

    public string Name => "simulated";

    private SimulatedProviderOptions Settings => options.Value.Simulated;

    public Task<ProviderAnswer> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GuardAsync("charge", async (connection, transaction, now) =>
        {
            if (await LockAsync(connection, transaction, request.IdempotencyKey, cancellationToken) is { } row)
            {
                if (row.Kind != Charge || row.Amount != request.Amount || row.Currency != request.Currency)
                {
                    // A known key with another request: never a decision; the caller reconciles the original by query.
                    return new ProviderAnswer.Unknown();
                }

                await CountCallAsync(connection, transaction, row.Key, cancellationToken);
                if (!row.Accepted)
                {
                    if (row.Scenario == SimulatedScenarios.UnavailableThenApprove && row.CallCount + 1 > Settings.UnavailableCalls)
                    {
                        var reference = NewReference("sim_ch_");
                        await AcceptAsync(connection, transaction, row.Key, Succeeded, null, reference, now, cancellationToken);
                        return new ProviderAnswer.Succeeded(reference);
                    }

                    return new ProviderAnswer.Unavailable();
                }

                return AnswerOf(row, now);
            }

            var scenario = request.PaymentMethod;
            var (accepted, result, code, visibleAt, firstAnswerUnknown) = scenario switch
            {
                SimulatedScenarios.Approve or SimulatedScenarios.RefundFailOnce or SimulatedScenarios.RefundFail or SimulatedScenarios.RefundTimeout
                    => (true, Succeeded, (string?)null, now, false),
                SimulatedScenarios.Decline => (true, Declined, "card-declined", now, false),
                SimulatedScenarios.TimeoutApprove => (true, Succeeded, null, now, true),
                SimulatedScenarios.TimeoutDecline => (true, Declined, "card-declined", now, true),
                SimulatedScenarios.DelayedApprove => (true, Succeeded, null, now + Settings.DelayedResultAfter, false),
                SimulatedScenarios.DelayedDecline => (true, Declined, "card-declined", now + Settings.DelayedResultAfter, false),
                SimulatedScenarios.UnavailableThenApprove or SimulatedScenarios.Unavailable => (false, null, null, now, false),
                _ => (true, Declined, "unknown-method", now, false),
            };

            var newReference = accepted ? NewReference("sim_ch_") : null;
            await InsertAsync(connection, transaction, new LedgerRow(
                request.IdempotencyKey, Charge, scenario, request.Amount, request.Currency, null, accepted, result, code, newReference, visibleAt, 1), now, cancellationToken);
            if (!accepted)
            {
                return new ProviderAnswer.Unavailable();
            }

            return firstAnswerUnknown ? new ProviderAnswer.Unknown() : AnswerOf(new LedgerRow(request.IdempotencyKey, Charge, scenario, request.Amount, request.Currency, null, true, result, code, newReference, visibleAt, 1), now);
        }, cancellationToken);
    }

    public Task<ProviderAnswer> GetChargeAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        QueryAsync("get_charge", idempotencyKey, Charge, cancellationToken);

    public Task<ProviderAnswer> RefundAsync(RefundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GuardAsync("refund", async (connection, transaction, now) =>
        {
            if (await LockAsync(connection, transaction, request.ChargeIdempotencyKey, cancellationToken) is not { Kind: Charge, Accepted: true, Result: Succeeded } charge
                || charge.ResultVisibleAt > now
                || charge.Amount != request.Amount
                || charge.Currency != request.Currency
                || charge.Reference != request.ChargeReference)
            {
                return new ProviderAnswer.Refused("invalid-refund");
            }

            if (await LockAsync(connection, transaction, request.IdempotencyKey, cancellationToken) is { } existing)
            {
                if (existing.Kind != Refund || existing.ChargeKey != request.ChargeIdempotencyKey || existing.Amount != request.Amount)
                {
                    return new ProviderAnswer.Unknown();
                }

                await CountCallAsync(connection, transaction, existing.Key, cancellationToken);
                return AnswerOf(existing, now);
            }

            var (succeededRefunds, failedRefunds) = await RefundsOfAsync(connection, transaction, request.ChargeIdempotencyKey, cancellationToken);
            if (succeededRefunds > 0)
            {
                // Only one refund of a charge can ever succeed: a second success would pay the customer twice.
                return new ProviderAnswer.Refused("already-refunded");
            }

            var (result, code, firstAnswerUnknown) = charge.Scenario switch
            {
                SimulatedScenarios.RefundFail => (Failed, (string?)"refund-rejected", false),
                SimulatedScenarios.RefundFailOnce when failedRefunds == 0 => (Failed, "refund-rejected", false),
                SimulatedScenarios.RefundTimeout => (Succeeded, null, true),
                _ => (Succeeded, null, false),
            };

            var reference = NewReference("sim_rf_");
            var row = new LedgerRow(request.IdempotencyKey, Refund, charge.Scenario, request.Amount, request.Currency, request.ChargeIdempotencyKey, true, result, code, reference, now, 1);
            await InsertAsync(connection, transaction, row, now, cancellationToken);
            return firstAnswerUnknown ? new ProviderAnswer.Unknown() : AnswerOf(row, now);
        }, cancellationToken);
    }

    public Task<ProviderAnswer> GetRefundAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        QueryAsync("get_refund", idempotencyKey, Refund, cancellationToken);

    private Task<ProviderAnswer> QueryAsync(string operation, string idempotencyKey, string kind, CancellationToken cancellationToken) =>
        GuardAsync(operation, async (connection, transaction, now) =>
            await ReadAsync(connection, transaction, idempotencyKey, cancellationToken) is { Accepted: true } row && row.Kind == kind
                ? AnswerOf(row, now)
                : new ProviderAnswer.NotFound(), cancellationToken);

    /// <summary>What the ledger says about an accepted operation now.</summary>
    private static ProviderAnswer AnswerOf(LedgerRow row, DateTimeOffset now) =>
        row.ResultVisibleAt > now ? new ProviderAnswer.Pending(row.Reference!)
        : row.Result == Succeeded ? new ProviderAnswer.Succeeded(row.Reference!)
        : new ProviderAnswer.Refused(row.Code ?? "refused");

    /// <summary>One call in its own connection and transaction; a database failure is an unavailable provider.</summary>
    private async Task<ProviderAnswer> GuardAsync(string operation, Func<SqlConnection, SqlTransaction, DateTimeOffset, Task<ProviderAnswer>> work, CancellationToken cancellationToken)
    {
        if (Settings.Latency > TimeSpan.Zero)
        {
            await Task.Delay(Settings.Latency, cancellationToken);
        }

        try
        {
            await using var connection = new SqlConnection(database.Value.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await using (var timeout = new SqlCommand("SET LOCK_TIMEOUT 5000", connection, transaction))
            {
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            }

            DateTimeOffset now;
            await using (var clock = new SqlCommand("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)", connection, transaction))
            {
                now = (DateTimeOffset)(await clock.ExecuteScalarAsync(cancellationToken))!;
            }

            var answer = await work(connection, transaction, now);
            await transaction.CommitAsync(cancellationToken);
            return answer;
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or TimeoutException)
        {
            LogLedgerUnavailable(logger, operation, exception.GetType().Name);
            return new ProviderAnswer.Unavailable();
        }
    }

    private static async Task<LedgerRow?> LockAsync(SqlConnection connection, SqlTransaction transaction, string key, CancellationToken cancellationToken) =>
        await ReadRowAsync(connection, transaction, "SELECT * FROM [simulator].[Operations] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [IdempotencyKey] = @key", key, cancellationToken);

    private static async Task<LedgerRow?> ReadAsync(SqlConnection connection, SqlTransaction transaction, string key, CancellationToken cancellationToken) =>
        await ReadRowAsync(connection, transaction, "SELECT * FROM [simulator].[Operations] WHERE [IdempotencyKey] = @key", key, cancellationToken);

    private static async Task<LedgerRow?> ReadRowAsync(SqlConnection connection, SqlTransaction transaction, string sql, string key, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.VarChar, 120) { Value = key });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? Text(string column) => reader[column] is string value ? value : null;
        return new LedgerRow(
            (string)reader["IdempotencyKey"],
            (string)reader["Kind"],
            (string)reader["Scenario"],
            (decimal)reader["Amount"],
            (string)reader["Currency"],
            Text("ChargeKey"),
            (bool)reader["Accepted"],
            Text("Result"),
            Text("Code"),
            Text("Reference"),
            (DateTimeOffset)reader["ResultVisibleAt"],
            (int)reader["CallCount"]);
    }

    private static async Task InsertAsync(SqlConnection connection, SqlTransaction transaction, LedgerRow row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO [simulator].[Operations]
                ([IdempotencyKey], [Kind], [Scenario], [Amount], [Currency], [ChargeKey], [Accepted], [Result], [Code], [Reference], [ResultVisibleAt], [CallCount], [CreatedAt], [UpdatedAt])
            VALUES (@key, @kind, @scenario, @amount, @currency, @chargeKey, @accepted, @result, @code, @reference, @visibleAt, @calls, @now, @now)
            """,
            connection,
            transaction);
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.VarChar, 120) { Value = row.Key });
        command.Parameters.Add(new SqlParameter("@kind", SqlDbType.VarChar, 8) { Value = row.Kind });
        command.Parameters.Add(new SqlParameter("@scenario", SqlDbType.VarChar, 64) { Value = row.Scenario });
        command.Parameters.Add(new SqlParameter("@amount", SqlDbType.Decimal) { Precision = 19, Scale = 2, Value = row.Amount });
        command.Parameters.Add(new SqlParameter("@currency", SqlDbType.Char, 3) { Value = row.Currency });
        command.Parameters.Add(new SqlParameter("@chargeKey", SqlDbType.VarChar, 120) { Value = (object?)row.ChargeKey ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@accepted", SqlDbType.Bit) { Value = row.Accepted });
        command.Parameters.Add(new SqlParameter("@result", SqlDbType.VarChar, 16) { Value = (object?)row.Result ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@code", SqlDbType.VarChar, 40) { Value = (object?)row.Code ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@reference", SqlDbType.VarChar, 100) { Value = (object?)row.Reference ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@visibleAt", SqlDbType.DateTimeOffset) { Value = row.ResultVisibleAt });
        command.Parameters.Add(new SqlParameter("@calls", SqlDbType.Int) { Value = row.CallCount });
        command.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CountCallAsync(SqlConnection connection, SqlTransaction transaction, string key, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE [simulator].[Operations] SET [CallCount] = [CallCount] + 1, [UpdatedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0) WHERE [IdempotencyKey] = @key",
            connection,
            transaction);
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.VarChar, 120) { Value = key });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task AcceptAsync(SqlConnection connection, SqlTransaction transaction, string key, string result, string? code, string reference, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE [simulator].[Operations] SET [Accepted] = 1, [Result] = @result, [Code] = @code, [Reference] = @reference, [ResultVisibleAt] = @now WHERE [IdempotencyKey] = @key",
            connection,
            transaction);
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.VarChar, 120) { Value = key });
        command.Parameters.Add(new SqlParameter("@result", SqlDbType.VarChar, 16) { Value = result });
        command.Parameters.Add(new SqlParameter("@code", SqlDbType.VarChar, 40) { Value = (object?)code ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@reference", SqlDbType.VarChar, 100) { Value = reference });
        command.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<(int Succeeded, int Failed)> RefundsOfAsync(SqlConnection connection, SqlTransaction transaction, string chargeKey, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT COUNT(CASE WHEN [Result] = 'Succeeded' THEN 1 END), COUNT(CASE WHEN [Result] = 'Failed' THEN 1 END)
            FROM [simulator].[Operations] WITH (UPDLOCK, HOLDLOCK)
            WHERE [ChargeKey] = @chargeKey AND [Kind] = 'Refund'
            """,
            connection,
            transaction);
        command.Parameters.Add(new SqlParameter("@chargeKey", SqlDbType.VarChar, 120) { Value = chargeKey });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static string NewReference(string prefix) => prefix + Guid.NewGuid().ToString("N")[..24];

    private sealed record LedgerRow(
        string Key,
        string Kind,
        string Scenario,
        decimal Amount,
        string Currency,
        string? ChargeKey,
        bool Accepted,
        string? Result,
        string? Code,
        string? Reference,
        DateTimeOffset ResultVisibleAt,
        int CallCount);

    [LoggerMessage(EventId = 6080, Level = LogLevel.Warning, Message = "The simulated provider's ledger is unavailable for {Operation} ({ExceptionType}); the answer is unavailable")]
    private static partial void LogLedgerUnavailable(ILogger logger, string operation, string exceptionType);
}
