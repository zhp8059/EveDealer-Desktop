using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaoshaPort.Common;

/// <summary>A bilingual label returned by the maomao API.</summary>
public sealed class LocalizedText
{
    [JsonPropertyName("en")]
    public string En { get; set; } = string.Empty;

    [JsonPropertyName("zh")]
    public string Zh { get; set; } = string.Empty;

    public string Resolve(string locale = "zh-CN")
    {
        var preferred = locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? Zh : En;
        if (!string.IsNullOrEmpty(preferred))
        {
            return preferred;
        }

        return !string.IsNullOrEmpty(Zh) ? Zh : En;
    }

    public override string ToString() => Resolve();
}

/// <summary>An EVE Online faction or pirate faction reference.</summary>
public sealed class FactionRef
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();
}

/// <summary>Raw JSON retained for forward compatibility with new server fields.</summary>
public static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new IsoDateTimeOffsetConverter());
        options.Converters.Add(new IsoNullableDateTimeOffsetConverter());
        return options;
    }
}

/// <summary>Parses the nanosecond-precision RFC 3339 timestamps emitted by the API.</summary>
public sealed class IsoDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected an RFC 3339 timestamp string.");
        }

        var value = reader.GetString();
        try
        {
            return Timestamp.Parse(value);
        }
        catch (FormatException ex)
        {
            throw new JsonException($"Invalid RFC 3339 timestamp '{value}'.", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToUniversalTime().ToString("O"));
    }
}

public sealed class IsoNullableDateTimeOffsetConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Expected an RFC 3339 timestamp string or null.");
        }

        var value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return Timestamp.Parse(value);
        }
        catch (FormatException ex)
        {
            throw new JsonException($"Invalid RFC 3339 timestamp '{value}'.", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value.Value.ToUniversalTime().ToString("O"));
        }
    }
}

public static class Timestamp
{
    public static DateTimeOffset? ParseNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : Parse(value);

    public static DateTimeOffset Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException("Timestamp is empty.");
        }

        // .NET ticks are 100 ns; the API's PostgreSQL timestamps can carry nanoseconds.
        var dot = value.IndexOf('.');
        if (dot >= 0)
        {
            var end = dot + 1;
            while (end < value.Length && char.IsDigit(value[end]))
            {
                end++;
            }

            const int maxFractionDigits = 7;
            if (end - dot - 1 > maxFractionDigits)
            {
                value = string.Concat(value.AsSpan(0, dot + 1 + maxFractionDigits), value.AsSpan(end));
            }
        }

        return DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
    }
}

public static class GameFormat
{
    private static readonly string[] SecurityPalette =
    {
        "#8D3163", "#731F1F", "#BB1116", "#CE440F", "#DC6C06", "#F5FF83",
        "#71E754", "#60DBA3", "#4ECEF8", "#399AEB", "#2C75E1",
    };

    /// <summary>Reproduces the web client's display security rounding.</summary>
    public static double NormalizeSecurity(double security)
    {
        if (security > 0 && security < 0.05)
        {
            return 0.1;
        }

        // JavaScript Math.round rounds half toward +infinity.
        return Math.Floor(security * 10 + 0.5) / 10;
    }

    public static string FormatSecurity(double security, int digits = 1)
        => NormalizeSecurity(security).ToString("F" + digits, System.Globalization.CultureInfo.InvariantCulture);

    public static string SecurityColor(double security)
    {
        var normalized = NormalizeSecurity(security);
        if (normalized <= 0)
        {
            return SecurityPalette[0];
        }

        var index = Math.Min(10, (int)Math.Floor(normalized * 10 + 0.5));
        return SecurityPalette[Math.Max(0, index)];
    }

    /// <summary>Reproduces the compact duration format used on incursion cards.</summary>
    public static string FormatDuration(double seconds)
    {
        var total = (long)Math.Max(0, Math.Round(seconds, MidpointRounding.AwayFromZero));
        if (total < 60)
        {
            return total + "s";
        }

        (long Size, string Suffix)[] units =
        {
            (86400, "d"), (3600, "h"), (60, "m"), (1, "s"),
        };
        var index = Array.FindIndex(units, unit => total >= unit.Size);
        var (size, suffix) = units[index];
        var major = total / size;
        if (index == units.Length - 1)
        {
            return major + suffix;
        }

        var minor = (total % size) / units[index + 1].Size;
        return minor > 0 ? $"{major}{suffix} {minor}{units[index + 1].Suffix}" : $"{major}{suffix}";
    }

    /// <summary>Formats a 0..1 fraction like the frontend's influence percentage.</summary>
    public static string FormatFractionAsPercent(double fraction, int digits = 1)
    {
        var percent = Math.Round(fraction * 100, digits, MidpointRounding.AwayFromZero);
        return percent.ToString("0." + new string('#', digits), System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    public static string FormatSignedPercent(double value)
    {
        if (value == 0)
        {
            return "0";
        }

        var rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        return (value > 0 ? "+" : string.Empty) + rounded.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static double Clamp(double value, double min, double max) => Math.Min(max, Math.Max(min, value));
    public static double Ratio(double value, double maximum) => maximum > 0 ? 100 * value / maximum : 0;

    public static string TrimmedLower(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    public static void AddExtensionData(JsonElement element, Dictionary<string, JsonElement>? extensions)
    {
        if (extensions is null)
        {
            return;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!extensions.ContainsKey(property.Name))
            {
                extensions[property.Name] = property.Value.Clone();
            }
        }
    }
}
