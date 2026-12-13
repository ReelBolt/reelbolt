using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using static ReelBolt.Engine.Agentic.TimelineJson;

namespace ReelBolt.Engine.Agentic;

/// <summary>Reads the settings argument of CreateEditTimeline into the timeline settings, or says what is wrong with it.</summary>
public static class TimelineSettingsReader
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly IReadOnlyDictionary<string, AspectPolicy> AspectPolicies =
        new Dictionary<string, AspectPolicy>(StringComparer.OrdinalIgnoreCase)
        {
            ["fit"] = AspectPolicy.Fit,
            ["fill"] = AspectPolicy.Fill,
            ["stretch"] = AspectPolicy.Stretch
        };

    public static bool TryReadSettings(object? raw, out EditTimelineSettings? settings, out string? problem)
    {
        settings = null;
        problem = null;
        if (raw is null)
            return true;

        JsonElement json;
        if (raw is JsonElement element)
        {
            json = element;
        }
        else
        {
            try
            {
                json = JsonSerializer.SerializeToElement(raw, Web);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                problem = "settings must be an object with width, height and fps";
                return false;
            }
        }

        if (json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;
        if (json.ValueKind != JsonValueKind.Object)
        {
            problem = "settings must be an object with width, height and fps";
            return false;
        }

        if (!TryNumber(json, "width", out double width) || !TryNumber(json, "height", out double height) || !TryNumber(json, "fps", out double fps))
        {
            problem = "settings needs a numeric width, height and fps";
            return false;
        }

        if (width != Math.Floor(width) || width is < int.MinValue or > int.MaxValue
            || height != Math.Floor(height) || height is < int.MinValue or > int.MaxValue)
        {
            problem = "width and height must be whole numbers";
            return false;
        }

        AspectPolicy policy = AspectPolicy.Fit;
        if (Property(json, "aspectPolicy") is { } aspectValue)
        {
            if (aspectValue.ValueKind != JsonValueKind.String
                || !AspectPolicies.TryGetValue(aspectValue.GetString() ?? string.Empty, out policy))
            {
                problem = "aspectPolicy must be fit, fill or stretch";
                return false;
            }
        }

        Rational? rate = RateFromFps(fps);
        if (rate is null)
        {
            problem = "fps must be above 0 and at most 120";
            return false;
        }

        settings = new EditTimelineSettings((int)width, (int)height, rate, 48000, new Rational(1, 1), policy, 0);
        return true;
    }

    public static Rational? RateFromFps(double fps)
    {
        if (double.IsNaN(fps) || double.IsInfinity(fps) || fps <= 0 || fps > 120)
            return null;
        int denominator = 1000;
        int numerator = (int)Math.Round(fps * denominator);
        if (numerator <= 0)
            return null;
        int divisor = Gcd(numerator, denominator);
        return new Rational(numerator / divisor, denominator / divisor);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return a;
    }
}
