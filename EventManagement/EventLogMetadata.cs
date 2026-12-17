using System;

namespace SolidCqrsFramework.EventManagement
{
    /// <summary>
    /// Safe, payload-free identifiers of an event for log lines.
    /// Never add event properties here: event payloads carry personal data
    /// (emails, LinkedIn profiles) and must not reach the logs.
    /// </summary>
    internal static class EventLogMetadata
    {
        internal static string EventId(object message)
            => message is Event e ? e.Id.ToString() : null;

        internal static string AggregateId(object message)
            => message is IEvent e ? e.AggregateId : null;

        internal static string CorrelationId(object message)
            => message is Event e ? e.Conversation?.ToString() : null;
    }
}
