using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

// Starts the real app in memory (no Azure, no database) and calls it over HTTP.
public class ApiIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public ApiIntegrationTests(WebApplicationFactory<Program> factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Root_ReportsRunning()
    {
        var response = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PostValidPacket_Returns201_WithAlertLevel()
    {
        var response = await _client.PostAsJsonAsync("/api/telemetry",
            new { deviceId = "it-normal", zone = "Test", temperatureCelsius = 55.0, humidityPercent = 40.0 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Normal", body.GetProperty("level").GetString());
    }

    [Fact]
    public async Task PostInvalidPacket_Returns400_WithErrors()
    {
        var response = await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "bad id!", temperatureCelsius = 999 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("errors").GetArrayLength() >= 2);
    }

    [Fact]
    public async Task IngestedDevice_AppearsInLatest()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-latest", temperatureCelsius = 61.5 });

        var latest = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/latest");

        Assert.Contains(latest.EnumerateArray(), r => r.GetProperty("deviceId").GetString() == "it-latest");
    }

    [Fact]
    public async Task CriticalReading_AppearsInAlerts()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-hot", temperatureCelsius = 92.0 });

        var alerts = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/alerts");

        Assert.Contains(alerts.EnumerateArray(), r =>
            r.GetProperty("deviceId").GetString() == "it-hot" && r.GetProperty("level").GetString() == "Critical");
    }

    [Fact]
    public async Task History_ReturnsReadingsForThatDevice()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-history", temperatureCelsius = 50.0 });
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-history", temperatureCelsius = 52.0 });

        var history = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/history/it-history?limit=10");

        Assert.Equal(2, history.GetArrayLength());
    }

    [Fact]
    public async Task History_WithBadDeviceId_Returns400()
    {
        var response = await _client.GetAsync("/api/telemetry/history/bad%20id");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PutZone_UpdatesDevice_ThenGetShowsNewZone()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-zone", zone = "Old", temperatureCelsius = 50.0 });

        var put = await _client.PutAsJsonAsync("/api/telemetry/devices/it-zone/zone", new { zone = "New Zone" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var history = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/history/it-zone");
        Assert.Equal("New Zone", history[0].GetProperty("zone").GetString());
    }

    [Fact]
    public async Task PutZone_WithEmptyZone_Returns400()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-zone2", temperatureCelsius = 50.0 });
        var put = await _client.PutAsJsonAsync("/api/telemetry/devices/it-zone2/zone", new { zone = "" });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task PutZone_ForUnknownDevice_Returns404()
    {
        var put = await _client.PutAsJsonAsync("/api/telemetry/devices/it-ghost/zone", new { zone = "Room" });
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
    }

    [Fact]
    public async Task Delete_RemovesDevice_Returns204_ThenHistoryIsEmpty_AndSecondDeleteIs404()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-delete", temperatureCelsius = 50.0 });

        var first = await _client.DeleteAsync("/api/telemetry/devices/it-delete");
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);

        var history = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/history/it-delete");
        Assert.Equal(0, history.GetArrayLength());

        var second = await _client.DeleteAsync("/api/telemetry/devices/it-delete");
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact]
    public async Task Simulate_AcceptsRequestedPackets()
    {
        var response = await _client.PostAsync("/api/telemetry/simulate?count=6", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(6, body.GetProperty("accepted").GetInt32());
    }

    [Fact]
    public async Task Stats_CountAcceptedAndRejected()
    {
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "it-stats", temperatureCelsius = 50.0 });
        await _client.PostAsJsonAsync("/api/telemetry", new { deviceId = "", temperatureCelsius = 50.0 });

        var stats = await _client.GetFromJsonAsync<JsonElement>("/api/telemetry/stats");

        Assert.True(stats.GetProperty("accepted").GetInt64() >= 1);
        Assert.True(stats.GetProperty("rejected").GetInt64() >= 1);
    }
}
