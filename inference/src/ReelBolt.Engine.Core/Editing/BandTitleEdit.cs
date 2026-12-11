using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// A band title's edits. A band title is drawn from its band (the compile's drawn-graphic layout), so a move, a resize, a font size
/// or a template choice rewrites the band instead of storing a template, position or transform on the title. The TypeScript engine's
/// <c>band-title.ts</c> applies the same rules; the contract fixtures pin both.
/// </summary>
internal static class BandTitleEdit
{
    /// <summary>The keys that rewrite a band title's band (or make it a plain title).</summary>
    public static readonly IReadOnlySet<string> EditKeys = new HashSet<string>(StringComparer.Ordinal) { "template", "position", "fontSize", "transform" };

    /// <summary>The keys that hold a band title's own fields.</summary>
    public static readonly IReadOnlySet<string> FieldKeys = new HashSet<string>(StringComparer.Ordinal) { "band", "subtext", "fadeMs" };

    private const double ReferenceHeight = 1080;
    private const double DefaultTextHeight = 0.05;
    private const int DefaultBoxWidthPct = 82;
    private const int DefaultBoxHeightPct = 16;
    private const double Eps = 1e-9;

    private static readonly string[] Pad = ["topLeft", "topCenter", "topRight", "middleLeft", "center", "middleRight", "bottomLeft", "bottomCenter", "bottomRight"];

    /// <summary>The named refusal of a stored template, position or transform on a band title.</summary>
    public static string StoredFieldMessage(string key) =>
        $"a band title is placed by its band: it stores no {key} (choosing a template or a rotating transform makes it a plain title)";

    /// <summary>
    /// Applies <paramref name="key"/> to <paramref name="item"/> when it is a band-title edit or a band-title field. Returns false for any other
    /// key or a plain title, which keep their own handling.
    /// </summary>
    public static bool TryApply(JsonObject item, string key, JsonNode? value)
    {
        bool hasBand = item["band"] is JsonObject;
        if (hasBand && EditKeys.Contains(key))
        {
            ApplyEdit(item, key, value);
            Check(item);
            return true;
        }

        if (FieldKeys.Contains(key))
        {
            SetField(item, key, value);
            Check(item);
            return true;
        }

        return false;
    }

    private static void ApplyEdit(JsonObject item, string key, JsonNode? value)
    {
        Check(item);
        JsonObject band = item["band"]!.AsObject();
        double w = Num(band["w"]);
        double h = Num(band["h"]);
        double textHeight = band["textHeight"] is { } th && IsNumber(th) ? Num(th) : DefaultTextHeight;
        List<(string Key, JsonNode? Value)> writes;

        switch (key)
        {
            case "template":
                if (value is not null && !(value is JsonValue tv && tv.TryGetValue(out string? templateName) && EditTimelineValidator.TitleTemplates.Contains(templateName)))
                {
                    throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for 'template' must be null or a title template, found {value.ToJsonString()}");
                }

                writes = [("band", null), ("subtext", null), ("fadeMs", null), ("fontSize", FontSizeOf(textHeight)), ("template", value?.DeepClone())];
                if (value is not JsonValue { } pv || !pv.TryGetValue(out string? chosen) || chosen is not ("lowerThird" or "card"))
                {
                    (double ax, double ay, double aw, double ah) = AccentFraction(band, item["box"]);
                    string cell = NearestCell(ax + (aw / 2), ay + (ah / 2));
                    if (cell != "center") writes.Add(("position", cell));
                }

                break;

            case "position":
                {
                    (double Col, double Row)? cell = PadCell(value);
                    if (cell is null) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for 'position' must be null or a spot on the 3x3 text pad, found {value?.ToJsonString()}");
                    JsonObject next = (JsonObject)band.DeepClone();
                    next["x"] = Round4(Math.Clamp(cell.Value.Col * (1 - w), 0, 1 - w));
                    next["y"] = Round4(Math.Clamp(cell.Value.Row * (1 - h), 0, 1 - h));
                    writes = [("band", next)];
                    break;
                }

            case "fontSize":
                {
                    if (value is not JsonValue fv || fv.GetValueKind() != JsonValueKind.Number || !double.IsFinite(Num(fv)))
                    {
                        throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for 'fontSize' must be a number, found {value?.ToJsonString()}");
                    }

                    double nextHeight = Round4(Math.Clamp(Num(fv) / ReferenceHeight, 0.005, 0.5));
                    double factor = nextHeight / textHeight;
                    JsonObject next = (JsonObject)band.DeepClone();
                    next["textHeight"] = nextHeight;
                    writes = [("band", next), ("fontSize", FontSizeOf(nextHeight))];
                    if (ScaledBox(item["box"], factor, factor) is { } box) writes.Add(("box", box));
                    break;
                }

            default:
                writes = TransformWrites(item, band, textHeight, w, h, value);
                break;
        }

        foreach ((string writeKey, JsonNode? writeValue) in writes)
        {
            if (writeValue is null) item.Remove(writeKey);
            else item[writeKey] = writeValue;
        }
    }

    private static List<(string Key, JsonNode? Value)> TransformWrites(JsonObject item, JsonObject band, double textHeight, double w, double h, JsonNode? value)
    {
        if (value is null) return [];
        if (value is not JsonObject transform) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, "setProperty value for 'transform' must be null or a transform object");
        CheckTransform(transform);

        if (TransformConvertsBand(transform))
        {
            (double ax, double ay, double aw, double ah) = AccentFraction(band, item["box"]);
            JsonObject converted = (JsonObject)transform.DeepClone();
            converted["positionX"] = OffsetChannel(transform["positionX"], ax + (aw / 2) - 0.5);
            converted["positionY"] = OffsetChannel(transform["positionY"], ay + (ah / 2) - 0.5);
            return [("band", null), ("subtext", null), ("fadeMs", null), ("fontSize", FontSizeOf(textHeight)), ("transform", converted)];
        }

        double dx = Channel(transform, "positionX", 0).Value;
        double dy = Channel(transform, "positionY", 0).Value;
        double scale = Channel(transform, "scale", 1).Value;
        double scaleY = Channel(transform, "scaleY", double.NaN).Value;
        if (double.IsNaN(scaleY)) scaleY = scale;
        if (!(scale > 0) || !(scaleY > 0)) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, "transform scale must be greater than zero");

        JsonObject next = (JsonObject)band.DeepClone();
        next["x"] = Round4(Math.Clamp(Num(band["x"]) + dx, 0, 1 - w));
        bool scaled = Math.Abs(scale - 1) > Eps || Math.Abs(scaleY - 1) > Eps;
        JsonObject? source = item["box"] as JsonObject;
        double hp = source?["heightPct"] is { } hv && IsNumber(hv) ? Num(hv) : DefaultBoxHeightPct;
        double nextHp = scaled && source is not null ? Math.Clamp(Math.Round(hp * scaleY, MidpointRounding.AwayFromZero), 6, 40) : hp;
        (_, double ay0, _, double ah0) = AccentFraction(band, item["box"]);
        double cy = ay0 + (ah0 / 2) + dy;
        double h2 = Math.Min(1, Math.Max(h, nextHp / 100));
        double ah2 = Math.Min(h2, nextHp / 100);
        string edge = band["edge"] is JsonValue ev && ev.TryGetValue(out string? e) ? e : "center";
        double y2 = edge == "top" ? cy - (ah2 / 2) : edge == "bottom" ? cy + (ah2 / 2) - h2 : cy - (h2 / 2);
        next["y"] = Round4(Math.Clamp(y2, 0, 1 - h2));
        if (h2 != h) next["h"] = Round4(h2);
        List<(string Key, JsonNode? Value)> writes = [("band", next)];
        if (scaled)
        {
            double nextHeight = Round4(Math.Clamp(textHeight * scaleY, 0.005, 0.5));
            next["textHeight"] = nextHeight;
            if (ScaledBox(item["box"], scale, scaleY) is { } box) writes.Add(("box", box));
            writes.Add(("fontSize", FontSizeOf(nextHeight)));
        }

        return writes;
    }

    private static int FontSizeOf(double textHeight) => (int)Math.Round(textHeight * ReferenceHeight, MidpointRounding.AwayFromZero);

    private static (double X, double Y, double W, double H) AccentFraction(JsonObject band, JsonNode? box)
    {
        double x = Num(band["x"]);
        double y = Num(band["y"]);
        double w = Num(band["w"]);
        double h = Num(band["h"]);
        double wp = box is JsonObject b && b["widthPct"] is { } a && IsNumber(a) ? Num(a) : DefaultBoxWidthPct;
        double hp = box is JsonObject c && c["heightPct"] is { } d && IsNumber(d) ? Num(d) : DefaultBoxHeightPct;
        double aw = w * Math.Clamp(wp, 30, 100) / 100;
        double ah = Math.Min(h, Math.Clamp(hp, 6, 40) / 100);
        string edge = band["edge"] is JsonValue ev && ev.TryGetValue(out string? e) ? e : "center";
        double ay = edge == "top" ? y : edge == "bottom" ? y + h - ah : y + ((h - ah) / 2);
        return (x + ((w - aw) / 2), ay, aw, ah);
    }

    private static string NearestCell(double cx, double cy)
    {
        int col = cx < 1.0 / 3 ? 0 : cx > 2.0 / 3 ? 2 : 1;
        int row = cy < 1.0 / 3 ? 0 : cy > 2.0 / 3 ? 2 : 1;
        return Pad[(row * 3) + col];
    }

    private static JsonObject OffsetChannel(JsonNode? channel, double offset)
    {
        JsonObject source = channel as JsonObject ?? [];
        JsonObject next = (JsonObject)source.DeepClone();
        double value = source["value"] is { } v && IsNumber(v) && double.IsFinite(Num(v)) ? Num(v) : 0;
        next["value"] = Round4(value + offset);
        if (source["keys"] is JsonArray keys)
        {
            JsonArray shifted = [];
            foreach (JsonNode? key in keys)
            {
                if (key is JsonObject k && k["value"] is { } kv && IsNumber(kv))
                {
                    JsonObject copy = (JsonObject)k.DeepClone();
                    copy["value"] = Round4(Num(kv) + offset);
                    shifted.Add(copy);
                }
                else
                {
                    shifted.Add(key?.DeepClone());
                }
            }

            next["keys"] = shifted;
        }
        else
        {
            next["keys"] = null;
        }

        return next;
    }

    private static readonly Dictionary<string, (double Min, double Max, bool ExclusiveMin)> ChannelRanges = new(StringComparer.Ordinal)
    {
        ["positionX"] = (-2, 2, false),
        ["positionY"] = (-2, 2, false),
        ["scale"] = (0, 8, true),
        ["scaleY"] = (0, 8, true),
        ["rotation"] = (-360, 360, false),
        ["opacity"] = (0, 1, false),
    };

    private static readonly string[] InterpKinds = ["linear", "easeInQuad", "easeOutQuad", "easeInOutQuad", "easeInCubic", "easeOutCubic", "easeInOutCubic", "step", "smoothstep"];

    private static void CheckTransform(JsonObject transform)
    {
        foreach ((string name, JsonNode? channel) in transform)
        {
            if (!ChannelRanges.TryGetValue(name, out (double Min, double Max, bool ExclusiveMin) range))
            {
                throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for 'transform' must be a transform with only the channels {string.Join(", ", ChannelRanges.Keys)}");
            }

            if (channel is null) continue;
            string bad = $"setProperty value for 'transform' must be a transform whose '{name}' is a keyframed number inside its range";
            if (channel is not JsonObject c) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, bad);
            bool InRange(double v) => double.IsFinite(v) && (range.ExclusiveMin ? v > range.Min : v >= range.Min) && v <= range.Max;
            if (c.ContainsKey("value"))
            {
                if (c["value"] is not { } value || !IsNumber(value)) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, bad);
                double number = Num(value);
                if (!(range.ExclusiveMin && number == 0) && !InRange(number)) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, bad);
            }

            if (c["keys"] is { } keysNode)
            {
                if (keysNode is not JsonArray keys || keys.Count > EditTimelineValidator.MaxKeyframes) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, bad);
                double previous = double.NegativeInfinity;
                foreach (JsonNode? key in keys)
                {
                    if (key is not JsonObject k || k["frame"] is not { } frame || !IsNumber(frame) || Num(frame) != Math.Floor(Num(frame)) || k["value"] is not { } kv || !IsNumber(kv) || !InRange(Num(kv))
                        || k["interp"] is not JsonValue iv || !iv.TryGetValue(out string? interp) || !InterpKinds.Contains(interp) || Num(frame) <= previous)
                    {
                        throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, bad);
                    }

                    previous = Num(frame);
                }
            }
        }
    }

    /// <summary>True when a transform carries something a band cannot show: a rotation, an opacity below full, or any keyframe.</summary>
    public static bool TransformConvertsBand(JsonObject transform)
    {
        foreach (string name in new[] { "positionX", "positionY", "scale", "scaleY", "rotation", "opacity" })
        {
            (double channelValue, bool keyed) = Channel(transform, name, name is "scale" or "opacity" ? 1 : 0);
            if (keyed) return true;
            if (name == "rotation" && Math.Abs(channelValue) > Eps) return true;
            if (name == "opacity" && Math.Abs(channelValue - 1) > Eps) return true;
        }

        return false;
    }

    private static (double Value, bool Keyed) Channel(JsonObject transform, string name, double fallback)
    {
        if (transform[name] is not JsonObject channel) return (fallback, false);
        bool keyed = channel["keys"] is JsonArray { Count: > 0 };
        double value = channel["value"] is { } v && IsNumber(v) && double.IsFinite(Num(v)) ? Num(v) : fallback;
        return (value, keyed);
    }

    private static JsonObject? ScaledBox(JsonNode? box, double fw, double fh)
    {
        if (box is not JsonObject source) return null;
        JsonObject next = (JsonObject)source.DeepClone();
        double wp = source["widthPct"] is { } a && IsNumber(a) ? Num(a) : DefaultBoxWidthPct;
        double hp = source["heightPct"] is { } b && IsNumber(b) ? Num(b) : DefaultBoxHeightPct;
        next["widthPct"] = (int)Math.Clamp(Math.Round(wp * fw, MidpointRounding.AwayFromZero), 30, 100);
        next["heightPct"] = (int)Math.Clamp(Math.Round(hp * fh, MidpointRounding.AwayFromZero), 6, 40);
        return next;
    }

    private static (double Col, double Row)? PadCell(JsonNode? position)
    {
        if (position is null) return (0.5, 0.5);
        if (position is not JsonValue pv || !pv.TryGetValue(out string? name) || !Pad.Contains(name)) return null;
        double row = name.StartsWith("top", StringComparison.Ordinal) ? 0 : name.StartsWith("bottom", StringComparison.Ordinal) ? 1 : 0.5;
        double col = name.EndsWith("Left", StringComparison.Ordinal) ? 0 : name.EndsWith("Right", StringComparison.Ordinal) ? 1 : 0.5;
        return (col, row);
    }

    private static void SetField(JsonObject item, string key, JsonNode? value)
    {
        if (value is null)
        {
            item.Remove(key);
            return;
        }

        bool ok = key switch
        {
            "band" => value is JsonObject,
            "subtext" => value is JsonValue sv && sv.TryGetValue(out string? _),
            _ => value is JsonValue nv && nv.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(nv)),
        };
        if (!ok)
        {
            string shape = key switch { "band" => "an object", "subtext" => "a string", _ => "a number" };
            throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be {shape}, found {value.ToJsonString()}");
        }

        item[key] = value.DeepClone();
    }

    private static void Check(JsonObject item)
    {
        string? problem = StoredProblem(item);
        if (problem is not null) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, problem);
    }

    /// <summary>The first band rule a title's stored fields break, or null (the validator's band, subtext and fade rules at the JSON level).</summary>
    public static string? StoredProblem(JsonObject item)
    {
        bool hasBand = item["band"] is not null;
        if (item["band"] is { } bandNode)
        {
            if (bandNode is not JsonObject band) return "band must be an object";
            if (!InRange(band["x"], 0, 1)) return "band.x must be in [0, 1]";
            if (!InRange(band["y"], 0, 1)) return "band.y must be in [0, 1]";
            if (!InRange(band["w"], 0.01, 1)) return "band.w must be in [0.01, 1]";
            if (!InRange(band["h"], 0.01, 1)) return "band.h must be in [0.01, 1]";
            if (band["textHeight"] is not null && !InRange(band["textHeight"], 0.005, 0.5)) return "band.textHeight must be in [0.005, 0.5]";
            if (Num(band["x"]) + Num(band["w"]) > 1 + 1e-9) return "band.w must end inside the canvas (x + w <= 1)";
            if (Num(band["y"]) + Num(band["h"]) > 1 + 1e-9) return "band.h must end inside the canvas (y + h <= 1)";
            if (band.ContainsKey("edge") && !(band["edge"] is JsonValue ev && ev.TryGetValue(out string? edge) && EditTimelineValidator.TitleBandEdges.Contains(edge)))
            {
                return $"band.edge '{band["edge"]}' is not top, center or bottom";
            }

            if (item["text"] is JsonValue tv && tv.TryGetValue(out string? text))
            {
                if (text.Length > EditTimelineValidator.MaxBandTextChars) return $"a band title's text is at most {EditTimelineValidator.MaxBandTextChars} characters";
                if (OverlayTextSanitizer.Sanitize(text, int.MaxValue).Length == 0) return "a band title's text must have something that renders";
            }

            foreach (string stored in new[] { "template", "position", "transform" })
            {
                if (item[stored] is not null) return StoredFieldMessage(stored);
            }
        }

        if (item["subtext"] is { } subtextNode)
        {
            if (!hasBand) return "subtext needs a band";
            if (subtextNode is not JsonValue sv || !sv.TryGetValue(out string? subtext) || subtext.Length > EditTimelineValidator.MaxBandTextChars || OverlayTextSanitizer.Sanitize(subtext, int.MaxValue).Length == 0)
            {
                return $"subtext must be 1 to {EditTimelineValidator.MaxBandTextChars} characters with something that renders";
            }
        }

        if (item["fadeMs"] is { } fadeNode && (!hasBand || !IsNumber(fadeNode) || Num(fadeNode) != Math.Floor(Num(fadeNode)) || Num(fadeNode) is < 0 or > 5000))
        {
            return "fadeMs must be between 0 and 5000, on a band title";
        }

        return null;
    }

    private static bool InRange(JsonNode? node, double lo, double hi) => node is not null && IsNumber(node) && Num(node) is var v && double.IsFinite(v) && v >= lo && v <= hi;

    private static bool IsNumber(JsonNode node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static double Num(JsonNode? node) => node is null ? double.NaN : double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    private static double Round4(double v) => Math.Round(v * 1e4, MidpointRounding.AwayFromZero) / 1e4;

    private static TimelinePrimitiveException Refuse(PrimitiveRefusalReason reason, string message) => new(reason, message, "setProperty");
}
