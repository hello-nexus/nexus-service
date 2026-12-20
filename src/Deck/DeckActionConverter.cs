using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Nexus.Service.Deck;

/// <summary>
/// Hand-written AOT-safe converter for <see cref="DeckAction"/>. The TS union
/// (nexus-web's <c>deck/types.ts</c>) reuses the JSON key "action" for three
/// different shapes depending on the sibling "type": an object for
/// system/nexus, a plain string for power. System.Text.Json's source
/// generator cannot express "one key, three shapes keyed off a sibling
/// field" as a flat property list, so this converter reads/writes the wire
/// bytes directly while keeping the C# side as three distinct properties
/// (<see cref="DeckAction.SystemAction"/>, <see cref="DeckAction.NexusAction"/>,
/// <see cref="DeckAction.PowerAction"/>). nexus-web's api/streamdeck.ts passes
/// its native DeckConfig straight through with no adapter layer, so this
/// wire shape must match deck/types.ts exactly.
///
/// Every nested type (DeckSystemAction, DeckNexusAction, DeckToggleState,
/// List&lt;DeckSequenceStep&gt;, and DeckAction itself for toggle/sequence
/// recursion) is (de)serialized through the source-generated
/// <see cref="JsonTypeInfo{T}"/> resolved from <c>options</c> at the call
/// site, never a reflection-based overload, so this stays AOT-safe under
/// both AppJsonContext and PersistenceJsonContext.
/// </summary>
public sealed class DeckActionConverter : JsonConverter<DeckAction>
{
    public override DeckAction Read(ref Utf8JsonReader reader, System.Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        var action = new DeckAction();
        var consumed = new HashSet<string>();

        // A malformed action node (a raw string/array/number where an object
        // is expected, whether at the top level or nested via steps[].action
        // / on / off) would throw on the TryGetProperty calls below. Settings
        // persistence has no per-field recovery (JsonConfigStore.Load resets
        // every setting on any deserialization exception), so this returns an
        // empty/unknown action instead of throwing.
        if (root.ValueKind != JsonValueKind.Object)
        {
            return action;
        }

        if (root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("type");
            action.Type = typeEl.GetString() ?? "";
        }
        if (root.TryGetProperty("appId", out var appIdEl) && appIdEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("appId");
            action.AppId = appIdEl.GetString();
        }
        if (root.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("path");
            action.Path = pathEl.GetString();
        }
        if (root.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("url");
            action.Url = urlEl.GetString();
        }
        if (root.TryGetProperty("keys", out var keysEl) && keysEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("keys");
            action.Keys = keysEl.GetString();
        }
        if (root.TryGetProperty("keysMac", out var keysMacEl) && keysMacEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("keysMac");
            action.KeysMac = keysMacEl.GetString();
        }
        if (root.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("text");
            action.Text = textEl.GetString();
        }
        // A legacy "paste" key (pre-simplification text actions always
        // pasted-or-typed based on this flag) is intentionally never read -
        // the text action now always pastes, so old configs load fine with
        // the key silently dropped.
        if (root.TryGetProperty("deviceId", out var deviceIdEl) && deviceIdEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("deviceId");
            action.DeviceId = deviceIdEl.GetString();
        }
        if (root.TryGetProperty("op", out var opEl) && opEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("op");
            action.Op = opEl.GetString();
        }
        if (root.TryGetProperty("target", out var targetEl) && targetEl.ValueKind == JsonValueKind.Number &&
            targetEl.TryGetInt32(out var targetNum))
        {
            consumed.Add("target");
            action.Target = targetNum;
        }
        if (root.TryGetProperty("pageId", out var pageIdEl) && pageIdEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("pageId");
            action.PageId = pageIdEl.GetString();
        }
        if (root.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.Number &&
            valueEl.TryGetInt32(out var valueNum))
        {
            consumed.Add("value");
            action.Value = valueNum;
        }
        if (root.TryGetProperty("step", out var stepEl) && stepEl.ValueKind == JsonValueKind.Number &&
            stepEl.TryGetInt32(out var stepNum))
        {
            consumed.Add("step");
            action.Step = stepNum;
        }
        if (root.TryGetProperty("keysA", out var keysAEl) && keysAEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("keysA");
            action.KeysA = keysAEl.GetString();
        }
        if (root.TryGetProperty("keysB", out var keysBEl) && keysBEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("keysB");
            action.KeysB = keysBEl.GetString();
        }
        if (root.TryGetProperty("category", out var categoryEl) && categoryEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("category");
            action.Category = categoryEl.GetString();
        }
        if (root.TryGetProperty("sensor", out var sensorEl) && sensorEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("sensor");
            action.Sensor = sensorEl.GetString();
        }
        if (root.TryGetProperty("style", out var styleEl) && styleEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("style");
            action.Style = styleEl.GetString();
        }
        if (root.TryGetProperty("color", out var colorEl) && colorEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("color");
            action.Color = colorEl.GetString();
        }
        if (root.TryGetProperty("showName", out var showNameEl) &&
            (showNameEl.ValueKind == JsonValueKind.True || showNameEl.ValueKind == JsonValueKind.False))
        {
            consumed.Add("showName");
            action.ShowName = showNameEl.GetBoolean();
        }
        if (root.TryGetProperty("press", out var pressEl) && pressEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("press");
            action.Press = pressEl.GetString();
        }
        if (root.TryGetProperty("labelText", out var labelTextEl) && labelTextEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("labelText");
            action.LabelText = labelTextEl.GetString();
        }
        if (root.TryGetProperty("scale", out var scaleEl) && scaleEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("scale");
            action.Scale = scaleEl.GetString();
        }
        if (root.TryGetProperty("min", out var minEl) && minEl.ValueKind == JsonValueKind.Number &&
            minEl.TryGetDouble(out var minNum) && double.IsFinite(minNum))
        {
            consumed.Add("min");
            action.Min = minNum;
        }
        if (root.TryGetProperty("max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number &&
            maxEl.TryGetDouble(out var maxNum) && double.IsFinite(maxNum))
        {
            consumed.Add("max");
            action.Max = maxNum;
        }
        if (root.TryGetProperty("lat", out var latEl) && latEl.ValueKind == JsonValueKind.Number &&
            latEl.TryGetDouble(out var latNum) && double.IsFinite(latNum))
        {
            consumed.Add("lat");
            action.Lat = latNum;
        }
        if (root.TryGetProperty("lon", out var lonEl) && lonEl.ValueKind == JsonValueKind.Number &&
            lonEl.TryGetDouble(out var lonNum) && double.IsFinite(lonNum))
        {
            consumed.Add("lon");
            action.Lon = lonNum;
        }
        if (root.TryGetProperty("city", out var cityEl) && cityEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("city");
            action.City = cityEl.GetString();
        }
        if (root.TryGetProperty("cc", out var ccEl) && ccEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("cc");
            action.Cc = ccEl.GetString();
        }
        if (root.TryGetProperty("units", out var unitsEl) && unitsEl.ValueKind == JsonValueKind.String)
        {
            consumed.Add("units");
            action.Units = unitsEl.GetString();
        }
        if (root.TryGetProperty("volume", out var volumeEl) && volumeEl.ValueKind == JsonValueKind.Number &&
            volumeEl.TryGetInt32(out var volumeNum))
        {
            consumed.Add("volume");
            action.Volume = volumeNum;
        }
        if (root.TryGetProperty("soundIndex", out var soundIndexEl) && soundIndexEl.ValueKind == JsonValueKind.Number &&
            soundIndexEl.TryGetInt32(out var soundIndexNum))
        {
            consumed.Add("soundIndex");
            action.SoundIndex = soundIndexNum;
        }

        if (root.TryGetProperty("action", out var actionEl))
        {
            switch (action.Type)
            {
                case "system" when actionEl.ValueKind == JsonValueKind.Object:
                    action.SystemAction = actionEl.Deserialize(GetTypeInfo<DeckSystemAction>(options));
                    consumed.Add("action");
                    break;
                case "nexus" when actionEl.ValueKind == JsonValueKind.Object:
                    action.NexusAction = actionEl.Deserialize(GetTypeInfo<DeckNexusAction>(options));
                    consumed.Add("action");
                    break;
                case "power" when actionEl.ValueKind == JsonValueKind.String:
                    action.PowerAction = actionEl.GetString();
                    consumed.Add("action");
                    break;
            }
        }

        if (root.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
        {
            consumed.Add("steps");
            action.Steps = stepsEl.Deserialize(GetTypeInfo<List<DeckSequenceStep>>(options));
        }
        if (root.TryGetProperty("on", out var onEl) && onEl.ValueKind == JsonValueKind.Object)
        {
            consumed.Add("on");
            action.On = onEl.Deserialize(GetTypeInfo<DeckAction>(options));
        }
        if (root.TryGetProperty("off", out var offEl) && offEl.ValueKind == JsonValueKind.Object)
        {
            consumed.Add("off");
            action.Off = offEl.Deserialize(GetTypeInfo<DeckAction>(options));
        }
        if (root.TryGetProperty("state", out var stateEl) && stateEl.ValueKind == JsonValueKind.Object)
        {
            consumed.Add("state");
            action.State = stateEl.Deserialize(GetTypeInfo<DeckToggleState>(options));
        }

        // A member this build did not read is kept: a key it does not know, the shared "action" key of an action type it does
        // not know, and a known key whose value is not the expected kind or does not fit the property (a fractional or out-of-range number). "paste" is retired and dropped.
        action.ExtensionData = DeckUnknownFields.Capture(root, consumed, "paste");
        return action;
    }

    public override void Write(Utf8JsonWriter writer, DeckAction value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        var written = new HashSet<string>();
        written.Add("type");
        writer.WriteString("type", value.Type);

        if (value.AppId is not null)
        {
            written.Add("appId");
            writer.WriteString("appId", value.AppId);
        }
        if (value.Path is not null)
        {
            written.Add("path");
            writer.WriteString("path", value.Path);
        }
        if (value.Url is not null)
        {
            written.Add("url");
            writer.WriteString("url", value.Url);
        }
        if (value.Keys is not null)
        {
            written.Add("keys");
            writer.WriteString("keys", value.Keys);
        }
        if (value.KeysMac is not null)
        {
            written.Add("keysMac");
            writer.WriteString("keysMac", value.KeysMac);
        }
        if (value.Text is not null)
        {
            written.Add("text");
            writer.WriteString("text", value.Text);
        }
        if (value.DeviceId is not null)
        {
            written.Add("deviceId");
            writer.WriteString("deviceId", value.DeviceId);
        }
        if (value.Op is not null)
        {
            written.Add("op");
            writer.WriteString("op", value.Op);
        }
        if (value.Target is not null)
        {
            written.Add("target");
            writer.WriteNumber("target", value.Target.Value);
        }
        if (value.PageId is not null)
        {
            written.Add("pageId");
            writer.WriteString("pageId", value.PageId);
        }
        if (value.Value is not null)
        {
            written.Add("value");
            writer.WriteNumber("value", value.Value.Value);
        }
        if (value.Step is not null)
        {
            written.Add("step");
            writer.WriteNumber("step", value.Step.Value);
        }
        if (value.KeysA is not null)
        {
            written.Add("keysA");
            writer.WriteString("keysA", value.KeysA);
        }
        if (value.KeysB is not null)
        {
            written.Add("keysB");
            writer.WriteString("keysB", value.KeysB);
        }
        if (value.Category is not null)
        {
            written.Add("category");
            writer.WriteString("category", value.Category);
        }
        if (value.Sensor is not null)
        {
            written.Add("sensor");
            writer.WriteString("sensor", value.Sensor);
        }
        if (value.Style is not null)
        {
            written.Add("style");
            writer.WriteString("style", value.Style);
        }
        if (value.Color is not null)
        {
            written.Add("color");
            writer.WriteString("color", value.Color);
        }
        if (value.ShowName is not null)
        {
            written.Add("showName");
            writer.WriteBoolean("showName", value.ShowName.Value);
        }
        if (value.Press is not null)
        {
            written.Add("press");
            writer.WriteString("press", value.Press);
        }
        if (value.LabelText is not null)
        {
            written.Add("labelText");
            writer.WriteString("labelText", value.LabelText);
        }
        if (value.Scale is not null)
        {
            written.Add("scale");
            writer.WriteString("scale", value.Scale);
        }
        if (value.Min is not null)
        {
            written.Add("min");
            writer.WriteNumber("min", value.Min.Value);
        }
        if (value.Max is not null)
        {
            written.Add("max");
            writer.WriteNumber("max", value.Max.Value);
        }
        if (value.Lat is not null)
        {
            written.Add("lat");
            writer.WriteNumber("lat", value.Lat.Value);
        }
        if (value.Lon is not null)
        {
            written.Add("lon");
            writer.WriteNumber("lon", value.Lon.Value);
        }
        if (value.City is not null)
        {
            written.Add("city");
            writer.WriteString("city", value.City);
        }
        if (value.Cc is not null)
        {
            written.Add("cc");
            writer.WriteString("cc", value.Cc);
        }
        if (value.Units is not null)
        {
            written.Add("units");
            writer.WriteString("units", value.Units);
        }
        if (value.Volume is not null)
        {
            written.Add("volume");
            writer.WriteNumber("volume", value.Volume.Value);
        }
        if (value.SoundIndex is not null)
        {
            written.Add("soundIndex");
            writer.WriteNumber("soundIndex", value.SoundIndex.Value);
        }

        switch (value.Type)
        {
            case "system" when value.SystemAction is not null:
                written.Add("action");
                writer.WritePropertyName("action");
                JsonSerializer.Serialize(writer, value.SystemAction, GetTypeInfo<DeckSystemAction>(options));
                break;
            case "nexus" when value.NexusAction is not null:
                written.Add("action");
                writer.WritePropertyName("action");
                JsonSerializer.Serialize(writer, value.NexusAction, GetTypeInfo<DeckNexusAction>(options));
                break;
            case "power" when value.PowerAction is not null:
                written.Add("action");
                writer.WriteString("action", value.PowerAction);
                break;
        }

        if (value.Steps is not null)
        {
            written.Add("steps");
            writer.WritePropertyName("steps");
            JsonSerializer.Serialize(writer, value.Steps, GetTypeInfo<List<DeckSequenceStep>>(options));
        }
        if (value.On is not null)
        {
            written.Add("on");
            writer.WritePropertyName("on");
            JsonSerializer.Serialize(writer, value.On, GetTypeInfo<DeckAction>(options));
        }
        if (value.Off is not null)
        {
            written.Add("off");
            writer.WritePropertyName("off");
            JsonSerializer.Serialize(writer, value.Off, GetTypeInfo<DeckAction>(options));
        }
        if (value.State is not null)
        {
            written.Add("state");
            writer.WritePropertyName("state");
            JsonSerializer.Serialize(writer, value.State, GetTypeInfo<DeckToggleState>(options));
        }

        // A kept member is not written when its name was written above: the property now holds a value of the right kind.
        DeckUnknownFields.Write(writer, value.ExtensionData, written);
        writer.WriteEndObject();
    }

    private static JsonTypeInfo<T> GetTypeInfo<T>(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}
