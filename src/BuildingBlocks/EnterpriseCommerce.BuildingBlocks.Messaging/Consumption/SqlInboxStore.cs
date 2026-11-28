using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>The outcome of applying a selected fact.</summary>
public enum InboxResult
{
    /// <summary>The record and the effect committed together.</summary>
    Applied,

    /// <summary>The fact already has a record: nothing was applied (a redelivery, or a concurrent instance won).</summary>
    Duplicate,
}

/// <summary>A failure the consumer retries while it blocks the partition: SQL Server could not complete the transaction.</summary>
public sealed class TransientInboxException(string message, Exception innerException) : Exception(message, innerException);

/// <summary>
/// Applies a selected fact in one SQL Server transaction on the service's own <c>DbContext</c> (ADR-023 section 7,
/// ADR-033 section 4): the processed-event record is inserted first, so a duplicate (a redelivery, or a concurrent
/// instance during a rebalance) is refused by the primary key before any effect; then the handler's effect is saved,
/// and both commit together or not at all.
/// </summary>
public sealed class SqlInboxStore<TContext>(IServiceScopeFactory scopes)
    where TContext : DbContext
{
    private const int UniqueConstraintViolation = 2627;
    private const int UniqueIndexViolation = 2601;

    public async Task<(InboxResult Result, string Effect)> ApplyAsync(ConsumedFact fact, IIntegrationEventHandler<TContext> handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(handler);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<TContext>();
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000", cancellationToken);
            try
            {
                await context.Database.ExecuteSqlAsync(
                    $"INSERT INTO [ProcessedEvents] ([Consumer], [EventId], [EventType], [EventVersion], [ProcessedAt]) VALUES ({fact.ConsumerGroup}, {fact.Envelope.EventId}, {fact.Envelope.EventType}, {fact.Envelope.EventVersion}, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))",
                    cancellationToken);
            }
            catch (SqlException exception) when (exception.Number is UniqueConstraintViolation or UniqueIndexViolation)
            {
                await transaction.RollbackAsync(cancellationToken);
                return (InboxResult.Duplicate, "duplicate");
            }

            var effect = await handler.ApplyAsync(context, fact, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (InboxResult.Applied, effect);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && IsSqlServerFailure(exception))
        {
            throw new TransientInboxException("SQL Server could not apply the fact.", exception);
        }
    }

    /// <summary>Deletes records older than the retention, in one bounded batch; returns how many were deleted.</summary>
    public async Task<int> CleanupAsync(string consumerGroup, TimeSpan retention, int batchSize, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var seconds = (long)retention.TotalSeconds;
        return await context.Database.ExecuteSqlAsync(
            $"DELETE TOP ({batchSize}) FROM [ProcessedEvents] WHERE [Consumer] = {consumerGroup} AND [ProcessedAt] < DATEADD(second, -{seconds}, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))",
            cancellationToken);
    }

    private static bool IsSqlServerFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }
}
