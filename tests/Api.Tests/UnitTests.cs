public class TelemetryParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static SensorReadingDto Valid(
        string? id = "rack-1", double? temp = 60, double? humidity = 40, DateTimeOffset? ts = null, string? zone = "Room A") =>
        new(id, zone, temp, humidity, ts);

    [Fact]
    public void ValidPacket_IsAccepted_AndTrimmed()
    {
        var result = TelemetryParser.Parse(Valid(id: "  rack-1  "), Now);

        Assert.True(result.IsValid);
        Assert.Equal("rack-1", result.Reading!.DeviceId);
        Assert.Equal(60, result.Reading.TemperatureCelsius);
        Assert.Equal(Now, result.Reading.Timestamp);
    }

    [Fact]
    public void MissingZone_DefaultsToDefault()
    {
        var result = TelemetryParser.Parse(Valid(zone: null), Now);
        Assert.Equal("default", result.Reading!.Zone);
    }

    [Fact]
    public void MissingBody_IsRejected()
    {
        var result = TelemetryParser.Parse(null, Now);
        Assert.False(result.IsValid);
        Assert.Single(result.Errors);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("latest")]
    [InlineData("ALERTS")]
    public void BadDeviceId_IsRejected(string? id)
    {
        var result = TelemetryParser.Parse(Valid(id: id), Now);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void DeviceIdLongerThan40_IsRejected()
    {
        var result = TelemetryParser.Parse(Valid(id: new string('a', 41)), Now);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-50.1)]
    [InlineData(150.1)]
    [InlineData(double.NaN)]
    public void BadTemperature_IsRejected(double? temp)
    {
        var result = TelemetryParser.Parse(Valid(temp: temp), Now);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData(-50)]
    [InlineData(150)]
    public void TemperatureLimits_AreInclusive(double temp)
    {
        Assert.True(TelemetryParser.Parse(Valid(temp: temp), Now).IsValid);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(100.1)]
    public void BadHumidity_IsRejected(double humidity)
    {
        Assert.False(TelemetryParser.Parse(Valid(humidity: humidity), Now).IsValid);
    }

    [Fact]
    public void FarFutureTimestamp_IsRejected()
    {
        var result = TelemetryParser.Parse(Valid(ts: Now.AddMinutes(6)), Now);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void SlightlyFutureTimestamp_IsAccepted()
    {
        Assert.True(TelemetryParser.Parse(Valid(ts: Now.AddMinutes(4)), Now).IsValid);
    }

    [Fact]
    public void MultipleProblems_AreAllReported()
    {
        var result = TelemetryParser.Parse(new SensorReadingDto(null, null, null, 500, null), Now);
        Assert.Equal(3, result.Errors.Count);
    }
}

public class AlertEvaluatorTests
{
    [Theory]
    [InlineData(-10, AlertLevel.Normal)]
    [InlineData(69.9, AlertLevel.Normal)]
    [InlineData(70.0, AlertLevel.Warning)]
    [InlineData(84.9, AlertLevel.Warning)]
    [InlineData(85.0, AlertLevel.Critical)]
    [InlineData(120, AlertLevel.Critical)]
    public void Boundaries_MapToExpectedLevel(double celsius, AlertLevel expected)
    {
        Assert.Equal(expected, AlertEvaluator.Evaluate(celsius));
    }

    [Fact]
    public void ParsedReading_CarriesItsAlertLevel()
    {
        var now = DateTimeOffset.UtcNow;
        var result = TelemetryParser.Parse(new SensorReadingDto("rack-9", "A", 90, null, null), now);
        Assert.Equal(AlertLevel.Critical, result.Reading!.Level);
    }
}

public class InMemoryTelemetryStoreTests
{
    private static SensorReading Reading(string id, double temp, int minutesAgo) =>
        new(id, "zone", temp, null, DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), AlertEvaluator.Evaluate(temp));

    [Fact]
    public async Task Latest_ReturnsNewestReadingPerDevice()
    {
        var store = new InMemoryTelemetryStore();
        await store.SaveAsync(Reading("a", 50, 10));
        await store.SaveAsync(Reading("a", 60, 1));
        await store.SaveAsync(Reading("b", 40, 5));

        var latest = await store.GetLatestPerDeviceAsync();

        Assert.Equal(2, latest.Count);
        Assert.Equal(60, latest.Single(r => r.DeviceId == "a").TemperatureCelsius);
    }

    [Fact]
    public async Task History_IsNewestFirst_AndRespectsLimit()
    {
        var store = new InMemoryTelemetryStore();
        for (var i = 5; i >= 1; i--) await store.SaveAsync(Reading("a", 50 + i, i));

        var history = await store.GetHistoryAsync("a", 3);

        Assert.Equal(3, history.Count);
        Assert.Equal(51, history[0].TemperatureCelsius);
    }

    [Fact]
    public async Task Alerts_ContainOnlyWarningAndCritical()
    {
        var store = new InMemoryTelemetryStore();
        await store.SaveAsync(Reading("a", 50, 3));
        await store.SaveAsync(Reading("a", 75, 2));
        await store.SaveAsync(Reading("a", 90, 1));

        var alerts = await store.GetAlertsAsync(10);

        Assert.Equal(2, alerts.Count);
        Assert.Equal(AlertLevel.Critical, alerts[0].Level);
    }
}

public class InMemoryTelemetryStoreCrudTests
{
    private static SensorReading Reading(string id, string zone) =>
        new(id, zone, 50, null, DateTimeOffset.UtcNow, AlertLevel.Normal);

    [Fact]
    public async Task UpdateZone_ChangesOnlyThatDevice()
    {
        var store = new InMemoryTelemetryStore();
        await store.SaveAsync(Reading("a", "Old"));
        await store.SaveAsync(Reading("a", "Old"));
        await store.SaveAsync(Reading("b", "Other"));

        var changed = await store.UpdateZoneAsync("a", "New");

        Assert.Equal(2, changed);
        Assert.Equal("New", (await store.GetHistoryAsync("a", 10))[0].Zone);
        Assert.Equal("Other", (await store.GetHistoryAsync("b", 10))[0].Zone);
    }

    [Fact]
    public async Task Delete_RemovesOnlyThatDevice()
    {
        var store = new InMemoryTelemetryStore();
        await store.SaveAsync(Reading("a", "Z"));
        await store.SaveAsync(Reading("a", "Z"));
        await store.SaveAsync(Reading("b", "Z"));

        var removed = await store.DeleteDeviceAsync("a");

        Assert.Equal(2, removed);
        Assert.Empty(await store.GetHistoryAsync("a", 10));
        Assert.Single(await store.GetLatestPerDeviceAsync());
    }

    [Fact]
    public async Task UnknownDevice_ChangesNothing()
    {
        var store = new InMemoryTelemetryStore();
        Assert.Equal(0, await store.UpdateZoneAsync("ghost", "Z"));
        Assert.Equal(0, await store.DeleteDeviceAsync("ghost"));
    }
}

public class TelemetryServiceTests
{
    private class FailingStore : ITelemetryStore
    {
        public Task SaveAsync(SensorReading reading, CancellationToken ct = default) => throw new InvalidOperationException("storage down");
        public Task<IReadOnlyList<SensorReading>> GetLatestPerDeviceAsync(CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<IReadOnlyList<SensorReading>> GetHistoryAsync(string deviceId, int limit, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<IReadOnlyList<SensorReading>> GetAlertsAsync(int limit, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<int> UpdateZoneAsync(string deviceId, string zone, CancellationToken ct = default) => throw new InvalidOperationException();
        public Task<int> DeleteDeviceAsync(string deviceId, CancellationToken ct = default) => throw new InvalidOperationException();
    }

    private static TelemetryService Create(ITelemetryStore store) =>
        new(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelemetryService>.Instance, TimeProvider.System);

    [Fact]
    public async Task Valid_IsAccepted_AndCounted()
    {
        var service = Create(new InMemoryTelemetryStore());
        var result = await service.IngestAsync(new SensorReadingDto("rack-1", "A", 55, 40, null));

        Assert.Equal(IngestStatus.Accepted, result.Status);
        Assert.Equal(1, service.Accepted);
    }

    [Fact]
    public async Task Invalid_IsRejected_AndCounted_AndNotStored()
    {
        var store = new InMemoryTelemetryStore();
        var service = Create(store);
        var result = await service.IngestAsync(new SensorReadingDto("", "A", 55, 40, null));

        Assert.Equal(IngestStatus.Rejected, result.Status);
        Assert.Equal(1, service.Rejected);
        Assert.Empty(await store.GetLatestPerDeviceAsync());
    }

    [Fact]
    public async Task StorageFailure_IsReported_NotThrown()
    {
        var service = Create(new FailingStore());
        var result = await service.IngestAsync(new SensorReadingDto("rack-1", "A", 55, 40, null));

        Assert.Equal(IngestStatus.StorageFailed, result.Status);
        Assert.Equal(0, service.Accepted);
    }
}

public class TelemetryServiceCrudTests
{
    private static TelemetryService Create(ITelemetryStore store) =>
        new(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelemetryService>.Instance, TimeProvider.System);

    [Fact]
    public async Task UpdateZone_OfExistingDevice_IsDone()
    {
        var store = new InMemoryTelemetryStore();
        var service = Create(store);
        await service.IngestAsync(new SensorReadingDto("rack-1", "Old", 55, null, null));

        var result = await service.UpdateZoneAsync("rack-1", "  New Room  ");

        Assert.Equal(ChangeStatus.Done, result.Status);
        Assert.Equal("New Room", (await store.GetHistoryAsync("rack-1", 5))[0].Zone);
    }

    [Theory]
    [InlineData("rack-1", "")]
    [InlineData("rack-1", null)]
    [InlineData("bad id", "Room")]
    public async Task UpdateZone_WithBadInput_IsInvalid(string deviceId, string? zone)
    {
        var result = await Create(new InMemoryTelemetryStore()).UpdateZoneAsync(deviceId, zone);
        Assert.Equal(ChangeStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task UpdateZone_OfMissingDevice_IsNotFound()
    {
        var result = await Create(new InMemoryTelemetryStore()).UpdateZoneAsync("ghost", "Room");
        Assert.Equal(ChangeStatus.NotFound, result.Status);
    }

    [Fact]
    public async Task Delete_RemovesDevice_ThenSecondDeleteIsNotFound()
    {
        var service = Create(new InMemoryTelemetryStore());
        await service.IngestAsync(new SensorReadingDto("rack-2", "A", 55, null, null));

        Assert.Equal(ChangeStatus.Done, (await service.DeleteDeviceAsync("rack-2")).Status);
        Assert.Equal(ChangeStatus.NotFound, (await service.DeleteDeviceAsync("rack-2")).Status);
    }

    [Fact]
    public async Task Delete_WithBadDeviceId_IsInvalid()
    {
        var result = await Create(new InMemoryTelemetryStore()).DeleteDeviceAsync("bad id");
        Assert.Equal(ChangeStatus.Invalid, result.Status);
    }
}

public class TelemetrySimulatorTests
{
    [Fact]
    public void Generate_ProducesRequestedCount_OfPacketsThatAllParse()
    {
        var now = DateTimeOffset.UtcNow;
        var packets = TelemetrySimulator.Generate(new Random(42), now, 30);

        Assert.Equal(30, packets.Count);
        Assert.All(packets, p => Assert.True(TelemetryParser.Parse(p, now).IsValid));
    }

    [Fact]
    public void Generate_WithSameSeed_IsRepeatable()
    {
        var now = DateTimeOffset.UtcNow;
        var first = TelemetrySimulator.Generate(new Random(7), now, 12);
        var second = TelemetrySimulator.Generate(new Random(7), now, 12);

        Assert.True(first.SequenceEqual(second));
    }
}
