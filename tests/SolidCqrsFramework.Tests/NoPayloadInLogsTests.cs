using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SolidCqrsFramework.Aws;
using SolidCqrsFramework.Commanding;
using SolidCqrsFramework.EventManagement;
using SolidCqrsFramework.Exceptions;
using SolidCqrsFramework.Query;
using Xunit;

namespace SolidCqrsFramework.Tests
{
    /// <summary>
    /// Commands, events and queries carry personal data (emails, full LinkedIn profiles).
    /// The framework must log only metadata (type names, ids, counts, exceptions), never the payload,
    /// at any level, on success and failure paths alike.
    /// </summary>
    public class NoPayloadInLogsTests
    {
        private readonly CapturingLoggerProvider _logs = new();

        private ServiceProvider BuildProvider(bool withMetrics = true)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));

            services.AddTransient<ICommandHandler<SucceedingCommand>, SucceedingCommandHandler>();
            services.AddTransient<ICommandValidator<SucceedingCommand>, SucceedingCommandValidator>();
            services.AddTransient<ICommandHandler<DomainFailingCommand>, DomainFailingCommandHandler>();
            services.AddTransient<ICommandHandler<QueryFailingCommand>, QueryFailingCommandHandler>();
            services.AddTransient<ICommandHandler<CrashingCommand>, CrashingCommandHandler>();

            services.AddTransient<IEventHandler<SucceedingEvent>, SucceedingEventHandler>();
            services.AddTransient<IEventHandler<DomainFailingEvent>, DomainFailingEventHandler>();
            services.AddTransient<IEventHandler<CrashingEvent>, CrashingEventHandler>();

            services.AddTransient<IQueryHandler<FindPersonQuery, string>, FindPersonQueryHandler>();
            services.AddTransient<IQueryHandler<BrokenPersonQuery, string>, BrokenPersonQueryHandler>();

            if (withMetrics)
                services.AddSingleton(FakeMetrics.Recorder());

            return services.BuildServiceProvider();
        }

        private CommandBus CommandBus(IServiceProvider sp) => new(sp, sp.GetRequiredService<ILogger<CommandBus>>());

        // ---------------- CommandBus ----------------

        [Fact]
        public async Task CommandBus_success_logs_no_payload()
        {
            await CommandBus(BuildProvider()).Handle(new SucceedingCommand());

            _logs.Single(LogLevel.Information, "Handling Command details");
            _logs.Single(LogLevel.Information, "Found handler for command");
            _logs.Single(LogLevel.Information, "Found validator for command");
            var done = _logs.Single(LogLevel.Information, "Command handling was successful");
            Assert.Contains(nameof(SucceedingCommandHandler), done.Message);
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task CommandBus_domain_exception_warns_without_payload()
        {
            await Assert.ThrowsAsync<DomainException>(() => CommandBus(BuildProvider()).Handle(new DomainFailingCommand()));

            var warning = _logs.Single(LogLevel.Warning, "Domain rule broken");
            Assert.Contains(nameof(DomainFailingCommand), warning.Message);
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task CommandBus_query_exception_warns_without_payload()
        {
            await Assert.ThrowsAsync<QueryException>(() => CommandBus(BuildProvider()).Handle(new QueryFailingCommand()));

            _logs.Single(LogLevel.Warning, "Query failed");
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task CommandBus_crash_logs_error_with_exception_but_no_payload()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => CommandBus(BuildProvider()).Handle(new CrashingCommand()));

            var error = _logs.Single(LogLevel.Error, "Handler crashed");
            Assert.IsType<InvalidOperationException>(error.Exception);
            Assert.Contains("Inner timeout", error.Message);
            _logs.AssertNoPayloadLogged();
        }

        // ---------------- EventProcessor + CloudWatchMetricEventHandlerDecorator ----------------

        [Fact]
        public async Task EventProcessor_success_logs_no_payload()
        {
            var processor = new EventProcessor(BuildProvider(), isInMemory: true);
            var @event = new SucceedingEvent();

            await processor.ProcessEventAsync(typeof(SucceedingEvent), @event);

            var processing = _logs.Single(LogLevel.Information, "Processing Event in EventProcessor");
            Assert.Contains("aggregate-123", processing.Message);
            Assert.Contains(@event.Id.ToString(), processing.Message);
            _logs.Single(LogLevel.Information, "Found decorated handlers for event");
            _logs.Single(LogLevel.Information, "Handling event in event handler");
            _logs.Single(LogLevel.Information, "Event handling Successful");
            _logs.Single(LogLevel.Information, $"Successfully handled event {nameof(SucceedingEvent)}");
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task EventProcessor_without_handlers_logs_no_payload()
        {
            var processor = new EventProcessor(BuildProvider(), isInMemory: true);

            await processor.ProcessEventAsync(typeof(UnhandledEvent), new UnhandledEvent());

            _logs.Single(LogLevel.Information, "No decorator handlers found for event");
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task Event_domain_exception_warns_without_payload()
        {
            var processor = new EventProcessor(BuildProvider(), isInMemory: true);

            await Assert.ThrowsAsync<DomainException>(() =>
                processor.ProcessEventAsync(typeof(DomainFailingEvent), new DomainFailingEvent()));

            // One warning from the decorator, one from the processor; same text as before.
            var warnings = _logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
            Assert.Equal(2, warnings.Count);
            Assert.All(warnings, w => Assert.Contains("\"message\":\"Domain rule broken\"", w.Message));
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task Event_handler_crash_logs_error_with_exception_but_no_payload()
        {
            var processor = new EventProcessor(BuildProvider(), isInMemory: true);

            // EventProcessor swallows non-domain exceptions (unchanged behaviour).
            await processor.ProcessEventAsync(typeof(CrashingEvent), new CrashingEvent());

            var error = _logs.Single(LogLevel.Error, "Handler crashed");
            Assert.StartsWith("SolidCqrsFramework.Aws.CloudWatchMetricEventHandlerDecorator", error.Category);
            Assert.IsType<InvalidOperationException>(error.Exception);
            Assert.Contains(nameof(CrashingEventHandler), error.Message);
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task Decorator_without_inner_handler_logs_error_without_payload()
        {
            var sp = BuildProvider();
            var decorator = new CloudWatchMetricEventHandlerDecorator<SucceedingEvent>(null, FakeMetrics.Recorder(),
                sp.GetRequiredService<ILogger<CloudWatchMetricEventHandlerDecorator<SucceedingEvent>>>(), true);

            await Assert.ThrowsAsync<InvalidOperationException>(() => decorator.Handle(new SucceedingEvent()));

            Assert.Single(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("CRITICAL: No IEventHandler registered"));
            _logs.AssertNoPayloadLogged();
        }

        // ---------------- Event buses ----------------

        [Fact]
        public async Task InMemoryWithAwsEventBus_publish_failure_logs_no_payload()
        {
            var sp = BuildProvider();
            var bus = new InMemoryWithAwsEventBus(sp.GetRequiredService<ILogger<InMemoryEventBus>>(), FakeMetrics.Recorder(),
                new FailingPublisher(), sp);

            await bus.Publish(new[] { new SucceedingEvent() });

            _logs.Single(LogLevel.Information, "Publishing event");
            Assert.Single(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Failed to publish event to SNS"));
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task InMemoryEventBus_handler_failure_logs_no_payload()
        {
            var sp = BuildProvider();
            var bus = new InMemoryEventBus(sp, sp.GetRequiredService<ILogger<InMemoryEventBus>>());

            await Assert.ThrowsAsync<InvalidOperationException>(() => bus.Publish(new[] { new CrashingEvent() }));

            var error = _logs.Single(LogLevel.Error, "Error Publishing event");
            Assert.Contains(nameof(CrashingEventHandler), error.Message);
            _logs.AssertNoPayloadLogged();
        }

        // ---------------- QueryService ----------------

        [Fact]
        public async Task QueryService_success_logs_no_payload()
        {
            var sp = BuildProvider();
            var service = new QueryService(sp, sp.GetRequiredService<ILogger<QueryService>>());

            Assert.Equal("found", await service.ExecuteQuery(new FindPersonQuery()));

            var handling = _logs.Single(LogLevel.Information, "Handling query in QueryService");
            Assert.Contains(nameof(FindPersonQuery), handling.Message);
            _logs.Single(LogLevel.Information, "Handlers in dictionary");
            _logs.AssertNoPayloadLogged();
        }

        [Fact]
        public async Task QueryService_failure_logs_error_without_payload()
        {
            var sp = BuildProvider();
            var service = new QueryService(sp, sp.GetRequiredService<ILogger<QueryService>>());

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteQuery(new BrokenPersonQuery()));

            var error = _logs.Single(LogLevel.Error, "Query exception occurred during handling of query");
            Assert.IsType<InvalidOperationException>(error.Exception);
            _logs.AssertNoPayloadLogged();
        }

        public class UnhandledEvent : PersonalEvent { }

        private sealed class FailingPublisher : EventManagement.Publishing.ISnsMessagePublisher
        {
            public Task PublishAsync(JustSaying.Models.Message message, System.Threading.CancellationToken cancellationToken)
                => throw new InvalidOperationException("SNS down");

            public Task PublishAsync(JustSaying.Models.Message message, EventManagement.Publishing.PublishMetadata metadata,
                System.Threading.CancellationToken cancellationToken)
                => throw new InvalidOperationException("SNS down");
        }
    }
}
