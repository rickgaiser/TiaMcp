using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Siemens.Engineering;
using Siemens.Engineering.HmiUnified.UI.Screens;

namespace TiaMcp.Openness;

/// <summary>
/// Adds to the JSON of a screen what <see cref="ScreenYaml"/> needs and only the Openness types
/// know: the type of every nested object, and which values are texts. Needs the Openness
/// assemblies, not a running TIA Portal.
/// </summary>
internal static class ScreenJsonTypes
{
    // languages: for a text that is still a plain string (JSON that holds only the editing language).
    // classify: what the string value of a faceplate interface property is (one of ScreenYaml's
    // value objects), or null for a plain string.
    public static void Annotate(JsonObject screen, IReadOnlyList<string> languages, Func<string, string, JsonObject?> classify)
    {
        Annotate(screen, typeof(HmiScreen), languages, classify);
        foreach (var item in (screen[ScreenJson.ItemsKey] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (HmiScreenConverter.ResolveItemType(item[ScreenJson.TypeKey]?.ToString() ?? "") is { } type)
                Annotate(item, type, languages, classify);
        }
    }

    private static void Annotate(JsonObject json, Type type, IReadOnlyList<string> languages, Func<string, string, JsonObject?> classify)
    {
        foreach (var key in json.Select(kv => kv.Key).ToList())
        {
            var value = json[key];
            if (key == HmiScreenConverter.DynamizationsKey && value is JsonObject dynamizations)
            {
                // What a text's conditions show are texts as well.
                foreach (var dynamization in dynamizations.ToList())
                    if (HmiScreenConverter.Prop(type, dynamization.Key)?.PropertyType == typeof(MultilingualText) && dynamization.Value is JsonObject o) TextEntries(o, languages);
                continue;
            }
            if (value == null || HmiScreenConverter.Prop(type, key)?.PropertyType is not { } declared) continue;

            if (declared == typeof(MultilingualText))
            {
                if (value is JsonValue) json[key] = Text(value.ToString(), languages);
            }
            else if (HmiScreenConverter.IsComposition(declared) && HmiScreenConverter.IsInterfaceComposition(declared) && value is JsonObject iface)
            {
                foreach (var name in iface.Select(kv => kv.Key).ToList())
                    if (iface[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String && classify(name, v.ToString()) is { } classified) iface[name] = classified;
            }
            else if (HmiScreenConverter.IsComposition(declared) && value is JsonArray array)
            {
                var elementType = HmiScreenConverter.IndexerType(declared);
                foreach (var element in array.OfType<JsonObject>())
                {
                    var t = element[ScreenJson.TypeKey]?.ToString() is { } subtype
                        ? elementType?.Assembly.GetType($"{elementType.Namespace}.Hmi{subtype}") ?? elementType?.Assembly.GetType($"{elementType.Namespace}.{subtype}")
                        : elementType;
                    if (t == null) continue;
                    element[ScreenYaml.ObjectTypeKey] = t.Name;
                    Annotate(element, t, languages, classify);
                }
            }
            else if (!HmiScreenConverter.IsLeafType(declared) && value is JsonObject part)
            {
                part[ScreenYaml.ObjectTypeKey] = declared.Name;
                Annotate(part, declared, languages, classify);
            }
        }
    }

    private static void TextEntries(JsonObject dynamization, IReadOnlyList<string> languages)
    {
        if ((dynamization["ValueConverter"] as JsonObject)?["MappingTable"] is not JsonObject { } table || table["Entries"] is not JsonArray entries) return;
        foreach (var entry in entries.OfType<JsonObject>())
            foreach (var key in new[] { "Value", "AlternateValue" })
                if (entry[key] is JsonValue v) entry[key] = Text(v.ToString(), languages);
    }

    public static JsonObject Text(string value, IReadOnlyList<string> languages)
    {
        var texts = new JsonObject();
        foreach (var language in languages) texts[language] = value;
        return new JsonObject { [ScreenYaml.TextKey] = texts };
    }
}
