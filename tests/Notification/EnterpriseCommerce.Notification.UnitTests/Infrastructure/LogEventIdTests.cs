using System.Reflection;
using EnterpriseCommerce.Notification.Application.Delivery;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Notification.UnitTests.Infrastructure;

/// <summary>
/// Notification's log event IDs are unique and stay in the range reserved for it (10000 to 10199, ADR-040 section 11), so an ID
/// alone identifies an event in NOTIFICATION_OPERATIONS.md section 4.
/// </summary>
public sealed class LogEventIdTests
{
    private const int First = 10000;
    private const int Last = 10199;

    private static IEnumerable<(string Method, int EventId)> Events() =>
        new[] { typeof(Program).Assembly, typeof(DeliveryProcessor).Assembly, typeof(DeliveryWorker).Assembly, typeof(NotificationAggregate).Assembly }
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => (Method: $"{method.DeclaringType!.FullName}.{method.Name}", Attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
            .Where(candidate => candidate.Attribute is not null)
            .Select(candidate => (candidate.Method, candidate.Attribute!.EventId));

    [Fact]
    public void EveryLoggerMessage_HasAUniqueEventId_InsideTheReservedRange()
    {
        var events = Events().ToList();

        // The list is not empty: the reflection finds the source-generated messages of the three layers.
        Assert.True(events.Count >= 20, $"Only {events.Count} log events were found.");
        Assert.All(events, e => Assert.InRange(e.EventId, First, Last));
        Assert.Empty(events.GroupBy(e => e.EventId).Where(group => group.Count() > 1).Select(group => $"{group.Key}: {string.Join(", ", group.Select(e => e.Method))}"));
    }
}
