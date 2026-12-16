using System.Text.RegularExpressions;

public enum AlertLevel { Normal, Warning, Critical }

// What a sensor sends. Every field is nullable so the parser can report what is missing.
public record SensorReadingDto(
    string? DeviceId, string? Zone, double? TemperatureCelsius, double? HumidityPercent, DateTimeOffset? Timestamp);

// A validated reading, ready to store.
public record SensorReading(
    string DeviceId, string Zone, double TemperatureCelsius, double? HumidityPercent,
    DateTimeOffset Timestamp, AlertLevel Level);

public record ParseResult(SensorReading? Reading, IReadOnlyList<string> Errors)
{
    public bool IsValid => Reading is not null;
}

// Contains static methods for evaluating and parsing sensor readings.
public static class AlertEvaluator
{
    public const double WarningCelsius = 70.0;
    public const double CriticalCelsius = 85.0;

    public static AlertLevel Evaluate(double temperatureCelsius) =>
        temperatureCelsius >= CriticalCelsius ? AlertLevel.Critical :
        temperatureCelsius >= WarningCelsius ? AlertLevel.Warning :
        AlertLevel.Normal;
}

// parses and validates sensor readings, returning a SensorReading or a list of errors
public static class TelemetryParser
{
    public const double MinTemperature = -50;
    public const double MaxTemperature = 150;
    private static readonly Regex DeviceIdPattern = new("^[A-Za-z0-9_-]{1,40}$", RegexOptions.Compiled);

    // Reserved so device names can never be confused with built-in views.
    private static readonly string[] Reserved = { "LATEST", "ALERTS" };

    // Returns an error message, or null when the id is acceptable.
    public static string? DeviceIdError(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return "deviceId is required.";
        if (!DeviceIdPattern.IsMatch(deviceId)) return "deviceId must be 1-40 letters, digits, '-' or '_'.";
        if (Reserved.Contains(deviceId, StringComparer.OrdinalIgnoreCase)) return "deviceId is reserved.";
        return null;
    }

    // Returns an error message, or null when the zone is acceptable (used when renaming a zone).
    public static string? ZoneError(string? zone)
    {
        if (string.IsNullOrWhiteSpace(zone)) return "zone is required.";
        if (zone.Trim().Length > 40) return "zone must be 40 characters or fewer.";
        return null;
    }

    // Returns a ParseResult containing either a SensorReading or a list of errors.
    public static ParseResult Parse(SensorReadingDto? dto, DateTimeOffset now)
    {
        var errors = new List<string>();
        if (dto is null)
            return new ParseResult(null, new[] { "Request body is required." });

        var deviceId = dto.DeviceId?.Trim();
        var deviceError = DeviceIdError(deviceId);
        if (deviceError is not null) errors.Add(deviceError);

        var zone = dto.Zone?.Trim();
        if (string.IsNullOrEmpty(zone)) zone = "default";
        else if (zone.Length > 40) errors.Add("zone must be 40 characters or fewer.");

        if (dto.TemperatureCelsius is null)
            errors.Add("temperatureCelsius is required.");
        else if (!double.IsFinite(dto.TemperatureCelsius.Value) ||
                 dto.TemperatureCelsius < MinTemperature || dto.TemperatureCelsius > MaxTemperature)
            errors.Add($"temperatureCelsius must be between {MinTemperature} and {MaxTemperature}.");

        if (dto.HumidityPercent is not null &&
            (!double.IsFinite(dto.HumidityPercent.Value) || dto.HumidityPercent < 0 || dto.HumidityPercent > 100))
            errors.Add("humidityPercent must be between 0 and 100.");

        var timestamp = dto.Timestamp ?? now;
        if (timestamp > now.AddMinutes(5))
            errors.Add("timestamp cannot be more than 5 minutes in the future.");

        if (errors.Count > 0)
            return new ParseResult(null, errors);

        // All fields are valid, so create a SensorReading and return it.
        var temperature = dto.TemperatureCelsius!.Value;
        return new ParseResult(
            new SensorReading(deviceId!, zone!, temperature, dto.HumidityPercent, timestamp.ToUniversalTime(), AlertEvaluator.Evaluate(temperature)),
            Array.Empty<string>());
    }
}

// Produces mock sensor packets so the dashboard has a live stream to show.
// It does this by cycling through a fixed list of devices and generating random readings for each one.
public static class TelemetrySimulator
{
    // A fixed list of devices and their zones. The simulator cycles through these in order.
    public static readonly (string Id, string Zone)[] Devices =
    {
        ("rack-a1", "Server Room A"), ("rack-a2", "Server Room A"), ("rack-b1", "Server Room B"),
        ("ups-1", "Power Room"), ("chiller-1", "Cooling Plant"), ("edge-gw", "Network Closet")
    };

    // Generates a list of SensorReadingDto objects with random values for the given count.
    public static IReadOnlyList<SensorReadingDto> Generate(Random rng, DateTimeOffset now, int count)
    {
        var packets = new List<SensorReadingDto>();
        for (var i = 0; i < count; i++)
        {
            var (id, zone) = Devices[i % Devices.Length];
            // Mostly 55-75 C, with an occasional spike into warning or critical territory.
            var temperature = rng.NextDouble() < 0.15 ? 80 + rng.NextDouble() * 15 : 55 + rng.NextDouble() * 20;
            var humidity = 30 + rng.NextDouble() * 30;
            packets.Add(new SensorReadingDto(id, zone, Math.Round(temperature, 1), Math.Round(humidity, 1), now));
        }
        return packets;
    }
}
