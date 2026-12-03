// BareWire.Samples.DelayedRedelivery — demonstrates RabbitMQ delayed redelivery (second-level retry)
// with short intervals while a downstream dependency is simulated as unavailable.
//
// What this sample shows:
//   - Raw-first: System.Text.Json serializer, no envelope by default.
//   - Manual topology: every exchange, queue and binding is declared explicitly, including the
//     delayed-redelivery level queues (DeclareDelayedRedelivery).
//   - In-process retry (1 retry after 200 ms) followed by delayed redelivery levels of 2 s, 4 s and 6 s
//     (UseDelayedRedelivery), restricted to CarrierUnavailableException.
//   - Dead-lettering through the broker (x-dead-letter-routing-key) once every level is exhausted.
//   - A per-shipment simulated outage (outageSeconds), so two shipments can take different paths at once.
//
// Architecture:
//   POST /shipments → ShipShipment
//       └→ ShipmentConsumer (queue: "shipments")
//              ├─ carrier up: delivered
//              └─ carrier down: CarrierUnavailableException
//                     ├─ in-process retry (200 ms)
//                     ├─ level 1: queue "shipments.delayed-redelivery.2s" → back to "shipments"
//                     ├─ level 2: queue "shipments.delayed-redelivery.4s" → back to "shipments"
//                     ├─ level 3: queue "shipments.delayed-redelivery.6s" → back to "shipments"
//                     └─ after level 3: broker dead-letters to "shipments-dlq"
//                            └→ DeadLetterConsumer
//
// Approximate timeline of one shipment whose carrier stays down (broker overhead excluded):
//   0 s attempt (+ retry at 0.2 s) → ~2 s level 1 → ~6 s level 2 → ~12 s level 3 → dead-lettered.
//
// Prerequisites (runtime, NOT required to compile):
//   - RabbitMQ broker (default: amqp://guest:guest@localhost:5672/)
//   When running via Aspire AppHost, the connection string is injected automatically.

using System.Text.Json.Serialization;
using BareWire;
using BareWire.Abstractions;
using BareWire.Abstractions.Configuration;
using BareWire.Abstractions.Topology;
using BareWire.RabbitMQ;
using BareWire.Samples.DelayedRedelivery.Consumers;
using BareWire.Samples.DelayedRedelivery.Messages;
using BareWire.Samples.DelayedRedelivery.Services;
using BareWire.Samples.ServiceDefaults;
using BareWire.Serialization.Json;
using BareWire.Transport.RabbitMQ.Topology;
using Microsoft.Extensions.DependencyInjection.Extensions;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

string rabbitMqConnectionString =
    builder.Configuration.GetConnectionString("rabbitmq")
    ?? "amqp://guest:guest@localhost:5672/";

// Serialize enums (ShipmentStatus) as strings in HTTP responses.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddBareWireJsonSerializer();

builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CarrierGateway>();
builder.Services.AddSingleton<ShipmentJournal>();

builder.Services.AddTransient<ShipmentConsumer>();
builder.Services.AddTransient<DeadLetterConsumer>();

// The endpoint (UseDelayedRedelivery) and the topology (DeclareDelayedRedelivery) must use the same
// intervals; the bus refuses to start otherwise. A local variable keeps them in one place.
TimeSpan[] redeliveryIntervals =
[
    TimeSpan.FromSeconds(2),
    TimeSpan.FromSeconds(4),
    TimeSpan.FromSeconds(6),
];

Action<IRabbitMqConfigurator> configureRabbitMq = rmq =>
{
    rmq.Host(rabbitMqConnectionString);
    rmq.DefaultExchange("shipments");

    // Manual topology: nothing is declared unless it is listed here.
    rmq.ConfigureTopology(t =>
    {
        // One target queue, so a fanout exchange is enough (routing keys are not needed).
        t.DeclareExchange("shipments", ExchangeType.Fanout, durable: true);

        // Main queue. Quorum queue; messages rejected after the last redelivery level are dead-lettered
        // through the default exchange ("") straight into "shipments-dlq". The empty exchange name is
        // passed as a raw argument because the typed configurator rejects an empty name.
        t.DeclareQueue("shipments", durable: true, arguments: new Dictionary<string, object>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = "shipments-dlq",
        });
        t.BindExchangeToQueue("shipments", "shipments", routingKey: "");

        t.DeclareQueue("shipments-dlq", durable: true, arguments: new Dictionary<string, object>
        {
            ["x-queue-type"] = "quorum",
        });

        // Level queues: "shipments.delayed-redelivery.2s" / ".4s" / ".6s". Each one holds a message for
        // its interval (queue TTL) and dead-letters it back to "shipments". MaxLength bounds them.
        t.DeclareDelayedRedelivery("shipments", d => d
            .Intervals(redeliveryIntervals)
            .MaxLength(10_000));
    });

    rmq.ReceiveEndpoint("shipments", e =>
    {
        // In-process retry first (one retry after 200 ms) ...
        e.RetryCount = 1;
        e.RetryInterval = TimeSpan.FromMilliseconds(200);

        // ... then delayed redelivery, only for the transient carrier failure.
        e.UseDelayedRedelivery(d => d
            .Intervals(redeliveryIntervals)
            .Handle<CarrierUnavailableException>());

        e.Consumer<ShipmentConsumer, ShipShipment>();
    });

    rmq.ReceiveEndpoint("shipments-dlq", e => e.Consumer<DeadLetterConsumer, ShipShipment>());
};

builder.Services.AddBareWireWithRabbitMq(configureRabbitMq);

WebApplication app = builder.Build();

app.MapServiceDefaults();

// POST /shipments — registers a shipment, arms the simulated carrier outage and publishes ShipShipment.
// outageSeconds is a demo-only switch: the outage window starts at the first delivery attempt.
app.MapPost("/shipments", async (
    ShipmentRequest request,
    IPublishEndpoint bus,
    ShipmentJournal journal,
    CarrierGateway gateway,
    HttpContext httpContext) =>
{
    Dictionary<string, string[]> errors = ShipmentRequestRules.Validate(request.Destination, request.OutageSeconds);
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }

    string shipmentId = Guid.NewGuid().ToString("D");

    if (!journal.Register(shipmentId))
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    if (!gateway.BeginOutage(shipmentId, TimeSpan.FromSeconds(request.OutageSeconds)))
    {
        journal.Remove(shipmentId);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    try
    {
        await bus.PublishAsync(new ShipShipment(shipmentId, request.Destination!), httpContext.RequestAborted)
            .ConfigureAwait(false);
    }
    catch
    {
        // Roll back when the message could not be handed to the bus (for example the bounded outgoing
        // channel is full or the request was aborted). PublishAsync does not wait for the broker, so a
        // failure that happens later, on the broker side, is not covered by this rollback.
        gateway.EndOutage(shipmentId);
        journal.Remove(shipmentId);
        throw;
    }

    return Results.Accepted(value: new { ShipmentId = shipmentId, request.OutageSeconds });
});

// GET /shipments/{id} — attempts recorded so far and the current status.
app.MapGet("/shipments/{id}", (string id, ShipmentJournal journal) =>
    journal.Find(id) is { } view ? Results.Ok(view) : Results.NotFound());

app.Run();
