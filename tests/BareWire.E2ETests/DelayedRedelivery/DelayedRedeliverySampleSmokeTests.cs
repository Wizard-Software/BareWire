using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace BareWire.E2ETests.DelayedRedelivery;

/// <summary>
/// Smoke E2E tests for the BareWire.Samples.DelayedRedelivery sample.
/// Boots the full AppHost (RabbitMQ + all samples) via <see cref="SamplesAppFixture"/>, submits
/// shipments to a carrier gateway that is simulated as unavailable for a configurable period, and
/// asserts how the delayed-redelivery levels behave:
/// <list type="bullet">
///   <item>Dependency recovers: the shipment fails on the first levels and is delivered on a later
///         level, with the redelivery counter carried on the message advancing accordingly.</item>
///   <item>Dependency stays down: every level fails and the shipment ends up dead-lettered after the
///         last level (redelivery counter equals the number of levels).</item>
/// </list>
/// </summary>
[Trait("Category", "requires-rabbitmq")]
public sealed class DelayedRedeliverySampleSmokeTests(SamplesAppFixture fixture)
    : IClassFixture<SamplesAppFixture>
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task SmokeTest_DelayedRedelivery_DependencyRecovers_DeliveredOnLaterLevel()
    {
        // "delayed-redelivery" is the logical resource name registered in AppHost.
        using HttpClient client = fixture.CreateHttpClient("delayed-redelivery");

        // Outer bound for the whole scenario: the three levels add up to roughly 12 s after the
        // first attempt, so 60 s leaves ample headroom for application start-up and polling.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        string shipmentId = await SubmitAsync(client, destination: "Berlin", outageSeconds: 5, cts.Token);
        JsonElement view = await WaitForTerminalStatusAsync(client, shipmentId, cts.Token);

        view.GetProperty("status").GetString().Should().Be("Delivered",
            "the carrier recovers after 5 s, well before the last redelivery level is exhausted");

        JsonElement[] attempts = [.. view.GetProperty("attempts").EnumerateArray()];

        attempts.Count(a => a.GetProperty("outcome").GetString() == "failed").Should().BeGreaterThanOrEqualTo(2,
            "the in-process retry and at least one delayed level must have failed while the carrier was down");

        JsonElement last = attempts[^1];
        last.GetProperty("outcome").GetString().Should().Be("delivered",
            "the final recorded attempt is the successful one");
        last.GetProperty("redeliveryCount").GetInt32().Should().BeInRange(1, 2,
            "the delivery succeeded on a delayed level, not on the initial delivery and not after the last level");
    }

    [Fact]
    public async Task SmokeTest_DelayedRedelivery_DependencyStaysDown_DeadLetteredAfterAllLevels()
    {
        using HttpClient client = fixture.CreateHttpClient("delayed-redelivery");

        // The three levels take roughly 12 s after the first attempt; 90 s covers start-up as well.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        string shipmentId = await SubmitAsync(client, destination: "Oslo", outageSeconds: 600, cts.Token);
        JsonElement view = await WaitForTerminalStatusAsync(client, shipmentId, cts.Token);

        view.GetProperty("status").GetString().Should().Be("DeadLettered",
            "the carrier stays down for the whole scenario, so every level is exhausted");

        JsonElement[] attempts = [.. view.GetProperty("attempts").EnumerateArray()];
        attempts.Should().NotBeEmpty("at least the initial attempt must have been recorded");
        attempts.Should().OnlyContain(a => a.GetProperty("outcome").GetString() == "failed",
            "no attempt can succeed while the carrier is down");

        attempts.Max(a => a.GetProperty("redeliveryCount").GetInt32()).Should().Be(3,
            "all three delayed levels must have been used before the message was dead-lettered");
    }

    /// <summary>
    /// Submits a shipment and returns its id. The fixture only waits for the resource to be
    /// running, not for the application to accept requests, so connection failures and 503 are
    /// retried within the same cancellation token; any other non-202 status fails immediately.
    /// </summary>
    private static async Task<string> SubmitAsync(
        HttpClient client, string destination, int outageSeconds, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            HttpResponseMessage? response = null;
            try
            {
                response = await client.PostAsJsonAsync(
                    "/shipments", new { destination, outageSeconds }, ct);
            }
            catch (HttpRequestException)
            {
                // Application not accepting connections yet — retry.
            }

            if (response is not null)
            {
                using (response)
                {
                    if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                    {
                        response.StatusCode.Should().Be(HttpStatusCode.Accepted,
                            "POST /shipments must accept a valid shipment request");

                        string body = await response.Content.ReadAsStringAsync(ct);
                        JsonElement json = JsonSerializer.Deserialize<JsonElement>(body, Json);
                        string? id = json.GetProperty("shipmentId").GetString();
                        id.Should().NotBeNullOrEmpty("the response must carry the id of the accepted shipment");
                        return id!;
                    }
                }
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>
    /// Polls <c>GET /shipments/{id}</c> until the shipment leaves the <c>Pending</c> status and
    /// returns the parsed view. A 404 while the shipment is not yet registered is retried.
    /// </summary>
    private static async Task<JsonElement> WaitForTerminalStatusAsync(
        HttpClient client, string shipmentId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using HttpResponseMessage response = await client.GetAsync($"/shipments/{shipmentId}", ct);

            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK,
                    "the shipment view endpoint must return 200 OK for a registered shipment");

                string body = await response.Content.ReadAsStringAsync(ct);
                JsonElement view = JsonSerializer.Deserialize<JsonElement>(body, Json);

                if (view.GetProperty("status").GetString() != "Pending")
                {
                    return view;
                }
            }

            await Task.Delay(PollInterval, ct);
        }
    }
}
