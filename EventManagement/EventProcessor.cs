using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SolidCqrsFramework.Aws;
using SolidCqrsFramework.Exceptions;

namespace SolidCqrsFramework.EventManagement;

public class EventProcessor
{
    private readonly IServiceProvider _serviceProvider;
    private readonly bool _isInMemory;
    private readonly ILogger<EventProcessor> _logger;
    private readonly IDictionary<Type, dynamic> _decoratedHandlers;

    public EventProcessor(IServiceProvider serviceProvider, bool isInMemory)
    {
        _serviceProvider = serviceProvider;
        _isInMemory = isInMemory;
        _logger = serviceProvider.GetRequiredService<ILogger<EventProcessor>>();
        _decoratedHandlers = new Dictionary<Type, dynamic>();
    }

    public async Task ProcessEventAsync(Type eventType, dynamic message)
    {
        // Never log the event itself: event payloads carry personal data (emails, LinkedIn profiles).
        object eventMessage = message;
        var eventId = EventLogMetadata.EventId(eventMessage);
        var aggregateId = EventLogMetadata.AggregateId(eventMessage);
        var correlationId = EventLogMetadata.CorrelationId(eventMessage);

        _logger.LogInformationWithObject("Processing Event in EventProcessor", new
        {
            EventName = eventType.Name,
            EventId = eventId,
            AggregateId = aggregateId,
            CorrelationId = correlationId
        });

        var decoratedHandlers = GetDecoratedHandlers(eventType);


        if (decoratedHandlers.Count == 0)
        {
            _logger.LogInformationWithObject("No decorator handlers found for event",
                new
                {
                    EventName = eventType.Name,
                    EventId = eventId,
                    AggregateId = aggregateId
                });
        }


        foreach (var handler in decoratedHandlers)
        {
            try
            {
                await handler.Handle(message);
                _logger.LogInformationWithObject($"Successfully handled event {eventType.Name}",
                    new
                    {
                        EventName = eventType.Name,
                        HandlerName = (string)handler.GetType().Name,
                        EventId = eventId,
                        AggregateId = aggregateId
                    });
            }
            catch (DomainException ex)
            {
                _logger.LogWarningWithObject(ex.Message, new
                {
                    EventName = eventType.Name,
                    HandlerName = (string)handler.GetType().Name,
                    EventId = eventId,
                    AggregateId = aggregateId,
                    ExceptionType = ex.GetType().Name,
                    ExceptionDetails = ex.InnerException?.Message ?? ex.Message
                });
                throw;
            }
            catch (Exception ex)
            {
                // Exception already logged by CloudWatchMetricEventHandlerDecorator with full context.
                // Re-logging here would produce duplicate entries in CloudWatch.
                _ = ex; // suppress unused-variable warning
            }
            
        }
    }

    private dynamic GetDecoratedHandlers(Type eventType)
    {
        if (_decoratedHandlers.ContainsKey(eventType))
            return _decoratedHandlers[eventType];

        var handlerType = typeof(IEventHandler<>).MakeGenericType(eventType);
        var handlers = _serviceProvider.GetServices(handlerType);

        var decoratorType = typeof(CloudWatchMetricEventHandlerDecorator<>).MakeGenericType(eventType);

        var metricRecorder = _serviceProvider.GetService<CloudWatchMetricRecorder>();
        var loggerType = typeof(ILogger<>).MakeGenericType(decoratorType);

        var logger = _serviceProvider.GetRequiredService(loggerType);

        var decoratedHandlers = handlers.Select(handler =>
            Activator.CreateInstance(decoratorType, handler, metricRecorder, logger, _isInMemory)).ToList();

        _decoratedHandlers.Add(eventType, decoratedHandlers);

        _logger.LogInformationWithObject("Found decorated handlers for event", new
        {
            EventName = eventType.Name,
            Count = decoratedHandlers.Count,
            DecoratedHandlers = decoratedHandlers.Select(x => x.GetType().Name).ToList()
        });

        return decoratedHandlers;
    }
}

