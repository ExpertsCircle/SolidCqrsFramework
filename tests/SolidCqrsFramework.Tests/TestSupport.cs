using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using SolidCqrsFramework.Aws;
using SolidCqrsFramework.Commanding;
using SolidCqrsFramework.EventManagement;
using SolidCqrsFramework.Exceptions;
using SolidCqrsFramework.Query;
using Xunit;

namespace SolidCqrsFramework.Tests
{
    public static class Pii
    {
        // Every payload value below contains this marker; no log line may contain it.
        public const string Marker = "pii-marker";
        public const string Email = "pii-marker.jane.doe@example.com";
        public const string Profile = "PII-MARKER full LinkedIn profile: Jane Doe, Head of Talent";
    }

    public record LogEntry(string Category, LogLevel Level, string Message, Exception Exception);

    public sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

        public void Dispose()
        {
        }

        public void AssertNoPayloadLogged()
        {
            Assert.NotEmpty(Entries);
            foreach (var entry in Entries)
            {
                Assert.DoesNotContain(Pii.Marker, entry.Message, StringComparison.OrdinalIgnoreCase);
                if (entry.Exception != null)
                    Assert.DoesNotContain(Pii.Marker, entry.Exception.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public LogEntry Single(LogLevel level, string messageText) =>
            Assert.Single(Entries, e => e.Level == level && e.Message.Contains($"\"message\":\"{messageText}\""));

        private sealed class CapturingLogger : ILogger
        {
            private readonly string _category;
            private readonly ConcurrentQueue<LogEntry> _entries;

            public CapturingLogger(string category, ConcurrentQueue<LogEntry> entries)
            {
                _category = category;
                _entries = entries;
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull
            {
                // Scopes are written by some providers too, so they must be payload-free as well.
                _entries.Enqueue(new LogEntry(_category, LogLevel.None, "scope: " + state, null));
                return NullScope.Instance;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                _entries.Enqueue(new LogEntry(_category, logLevel, formatter(state, exception), exception));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose()
            {
            }
        }
    }

    /// <summary>A CloudWatch recorder that never calls AWS.</summary>
    public static class FakeMetrics
    {
        public static CloudWatchMetricRecorder Recorder()
        {
            var recorder = (CloudWatchMetricRecorder)RuntimeHelpers.GetUninitializedObject(typeof(CloudWatchMetricRecorder));
            typeof(CloudWatchMetricRecorder)
                .GetField("_cloudWatchClient", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(recorder, new NoOpCloudWatchClient());
            return recorder;
        }

        private sealed class NoOpCloudWatchClient : AmazonCloudWatchClient
        {
            public NoOpCloudWatchClient()
                : base(new BasicAWSCredentials("test", "test"), new AmazonCloudWatchConfig { RegionEndpoint = RegionEndpoint.EUWest2 })
            {
            }

            public override Task<PutMetricDataResponse> PutMetricDataAsync(PutMetricDataRequest request,
                CancellationToken cancellationToken = default) => Task.FromResult(new PutMetricDataResponse());
        }
    }

    // ---- Commands ----

    public abstract class PersonalCommand : Command
    {
        public string Email { get; set; } = Pii.Email;
        public string LinkedInProfile { get; set; } = Pii.Profile;
    }

    public class SucceedingCommand : PersonalCommand { }
    public class DomainFailingCommand : PersonalCommand { }
    public class QueryFailingCommand : PersonalCommand { }
    public class CrashingCommand : PersonalCommand { }

    public class SucceedingCommandHandler : ICommandHandler<SucceedingCommand>
    {
        public Task ExecuteAsync(SucceedingCommand command) => Task.CompletedTask;
    }

    public class SucceedingCommandValidator : ICommandValidator<SucceedingCommand>
    {
        public Task Validate(SucceedingCommand command) => Task.CompletedTask;
    }

    public class DomainFailingCommandHandler : ICommandHandler<DomainFailingCommand>
    {
        public Task ExecuteAsync(DomainFailingCommand command) => throw new DomainException("Domain rule broken");
    }

    public class QueryFailingCommandHandler : ICommandHandler<QueryFailingCommand>
    {
        public Task ExecuteAsync(QueryFailingCommand command) => throw new QueryException("Query failed");
    }

    public class CrashingCommandHandler : ICommandHandler<CrashingCommand>
    {
        public Task ExecuteAsync(CrashingCommand command) =>
            throw new InvalidOperationException("Handler crashed", new TimeoutException("Inner timeout"));
    }

    // ---- Events ----

    public abstract class PersonalEvent : Event, INotification
    {
        protected PersonalEvent() : base("aggregate-123", DateTime.UtcNow)
        {
        }

        public string Email { get; set; } = Pii.Email;
        public string LinkedInProfile { get; set; } = Pii.Profile;
    }

    public class SucceedingEvent : PersonalEvent { }
    public class DomainFailingEvent : PersonalEvent { }
    public class CrashingEvent : PersonalEvent { }

    public class SucceedingEventHandler : IEventHandler<SucceedingEvent>
    {
        // State a careless log line could serialize along with the handler.
        public string LastEmail { get; private set; } = Pii.Email;
        public Task Handle(SucceedingEvent handle) => Task.CompletedTask;
    }

    public class DomainFailingEventHandler : IEventHandler<DomainFailingEvent>
    {
        public Task Handle(DomainFailingEvent handle) => throw new DomainException("Domain rule broken");
    }

    public class CrashingEventHandler : IEventHandler<CrashingEvent>
    {
        public string LastEmail { get; private set; } = Pii.Email;
        public Task Handle(CrashingEvent handle) => throw new InvalidOperationException("Handler crashed");
    }

    // ---- Queries ----

    public class FindPersonQuery : IQuerySpec<string>
    {
        public string Email { get; set; } = Pii.Email;
    }

    public class FindPersonQueryHandler : IQueryHandler<FindPersonQuery, string>
    {
        public Task<string> Handle(FindPersonQuery query) => Task.FromResult("found");
    }

    public class BrokenPersonQuery : IQuerySpec<string>
    {
        public string Email { get; set; } = Pii.Email;
    }

    public class BrokenPersonQueryHandler : IQueryHandler<BrokenPersonQuery, string>
    {
        public Task<string> Handle(BrokenPersonQuery query) => throw new InvalidOperationException("Query handler crashed");
    }
}
