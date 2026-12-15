using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TiaMcp.Formats;

// The way back: Siemens' screen files to the JSON that HmiScreenConverter writes to the object
// model. Values stay as the file has them (a color 'Lime', a number '10') where only the Openness
// type of the property tells what they are; HmiScreenConverter converts them. What the object
// model has no place for is kept under a key that starts with '$', so that a change to it is seen.
public static partial class ScreenYaml
{
    /// <summary>The static value of a dynamized property, as its value converter has it.</summary>
    public const string DefaultKey = "$default";

    /// <summary>The group an item is in; its coordinates are relative to that.</summary>
    public const string GroupKey = "$group";

    /// <summary>The layer an item is in, when that isn't the first one.</summary>
    public const string LayerKey = "$layer";

    // What a file says of an object that the object model doesn't show.
    private static readonly HashSet<string> NotInObjectModel = new(StringComparer.Ordinal) { "Mapping", "SelectedTrend", "TimeAxis", "YValueAxis", "Systems" };

    /// <summary>The screen in these files (name and content). FormatException: what is wrong in them.</summary>
    public static JsonObject ToJson(IReadOnlyCollection<(string Name, string Content)> files) => new Reader(files).Read();

    /// <summary>A color as the files write it ('Lime', 'Yellow 70%', '0xB3FFFF00') as '#AARRGGBB', or null.</summary>
    public static string? ParseColor(string text)
    {
        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb) ? "#" + argb.ToString("X8", CultureInfo.InvariantCulture) : null;
        if (ColorValue.IsMatch(text)) return text.ToUpperInvariant();
        var match = NamedColor.Match(text);
        if (!match.Success || Color.FromName(match.Groups["name"].Value) is not { IsKnownColor: true, IsSystemColor: false } color) return null;
        // TIA Portal truncates: 70% is 0xB2.
        var alpha = match.Groups["percent"] is { Success: true } p ? (int)Math.Min(255, int.Parse(p.Value, CultureInfo.InvariantCulture) * 2.55) : color.A;
        return $"#{alpha:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private static readonly Regex NamedColor = new(@"^(?<name>[A-Za-z]+)(?: (?<percent>\d{1,3})%)?$");

    private sealed class Reader
    {
        private sealed class Script
        {
            public string Code = "";
            public bool Async;
            public bool FunctionList;
        }

        private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, JsonObject> _texts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _fonts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Script> _functions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _globals = new(StringComparer.Ordinal);
        private YMap? _converters;

        public Reader(IReadOnlyCollection<(string Name, string Content)> files)
        {
            foreach (var (name, content) in files) _files[name] = content;
        }

        public JsonObject Read()
        {
            foreach (var file in _files.Keys.Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)))
            {
                var root = Parse(file);
                foreach (var library in Children(root.Get("TextLibraries")))
                {
                    var languages = Values(library.Map.Get("Languages"));
                    foreach (var entry in Children(library.Map.Get("Entries")))
                    {
                        var values = Values(entry.Map.Get("Text"));
                        var texts = new JsonObject();
                        for (var i = 0; i < languages.Count; i++) texts[languages[i]] = i < values.Count ? values[i] : "";
                        _texts[$"{library.Name}.{entry.Name}"] = texts;
                    }
                }
                foreach (var library in Children(root.Get("FontDescLibraries")))
                    foreach (var entry in Children(library.Map.Get("Entries")))
                        _fonts[$"{library.Name}.{entry.Name}"] = Values(entry.Map.Get("FontDescription")).FirstOrDefault() ?? "";
            }

            var main = _files.Keys.FirstOrDefault(n => n.EndsWith(ScreenDocuments.MainSuffix, StringComparison.OrdinalIgnoreCase)) ?? throw new FormatException($"no {ScreenDocuments.MainSuffix} file");
            var (screenName, screen) = Children(Parse(main).Get("Screens")).FirstOrDefault();
            if (screen == null) throw new FormatException($"{main} holds no screen");
            _converters = screen.Get("ValueConverters") as YMap;
            foreach (var module in Children(screen.Get("ScriptModules"))) ReadModule(module.Name, Text(module.Map, "ScriptFile"));

            var json = new JsonObject { [ScreenJson.NameKey] = screenName };
            Fill(json, screen, screenName);
            var items = new JsonArray();
            var first = true;
            foreach (var layer in Children(screen.Get("Layers")))
            {
                AddItems(items, layer.Map.Get("Items"), null, first ? null : layer.Name);
                first = false;
            }
            json[ScreenJson.ItemsKey] = items;
            return json;
        }

        private YMap Parse(string file)
        {
            try { return SimpleYaml.Parse(_files[file]).Root; }
            catch (FormatException ex) { throw new FormatException($"{file}: {ex.Message}"); }
        }

        private void AddItems(JsonArray items, YNode? node, string? group, string? layer)
        {
            foreach (var (name, map) in Children(node))
            {
                var type = Text(map, "ObjectType");
                if (type == "HmiGroup") { AddItems(items, map.Get("Items"), name, layer); continue; }
                var item = new JsonObject { [ScreenJson.NameKey] = name, [ScreenJson.TypeKey] = type == "HmiTextItem" ? "Text" : type.StartsWith("Hmi", StringComparison.Ordinal) ? type.Substring(3) : type };
                if (group != null) item[GroupKey] = group;
                if (layer != null) item[LayerKey] = layer;
                Fill(item, map, name);
                items.Add(item);
            }
        }

        // The properties come first, then dynamizations and events: those need the object complete.
        private void Fill(JsonObject json, YMap map, string path)
        {
            foreach (var entry in map.Entries)
            {
                var key = entry.Key.Value;
                var value = entry.Value;
                if (key is "ObjectType" or "Layers" or "Items" or "ScriptModules" or "ValueConverters" or "Dynamics" or "EventHandlers") continue;
                if (NotInObjectModel.Contains(key)) { json["$" + key] = value is YScalar s ? s.Value : SimpleYaml.Emit(new SimpleYaml.Document("", Wrap(key, value), "\n")); continue; }
                if (key == ".CustomProperties") { json["Interface"] = Interface(value as YMap, path); continue; }
                switch (value)
                {
                    case YScalar scalar:
                        var typed = key.IndexOf(" AS ", StringComparison.Ordinal);
                        if (typed > 0) json[key.Substring(0, typed)] = Typed(key.Substring(typed + 4), scalar.Value, $"{path}.{key}");
                        else json[key] = Leaf(key, scalar.Value, $"{path}.{key}");
                        break;
                    case YSeq sequence when key == "Points":
                        json[key] = new JsonArray(Values(sequence).Select(v => (JsonNode?)Point(v, path)).ToArray());
                        break;
                    case YSeq sequence:
                        json[key] = new JsonArray(Values(sequence).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
                        break;
                    case YMap part when part.Get("ObjectType") is YScalar { Value: "HmiFontPart" }:
                        json[key] = Font(Text(part, "Description"), path);
                        break;
                    case YMap part when part.Get("ObjectType") is YScalar type:
                        var nested = new JsonObject { [ObjectTypeKey] = type.Value };
                        Fill(nested, part, $"{path}.{key}");
                        json[key] = nested;
                        break;
                    case YMap list:
                        json[key] = List(key, list, $"{path}.{key}");
                        break;
                }
            }

            var dynamizations = new JsonObject();
            foreach (var (name, dynamic) in Children(map.Get("Dynamics")))
                dynamizations[Optional(dynamic, "Property") ?? name] = Dynamization(dynamic, $"{path}.{name}");
            if (dynamizations.Count > 0) json["dynamizations"] = dynamizations;

            var (events, propertyEvents) = (new JsonObject(), new JsonObject());
            foreach (var (name, handler) in Children(map.Get("EventHandlers")))
            {
                var eventName = Text(handler, "EventName");
                var script = ScriptOf(handler, $"{path}.{name}");
                if (eventName == "PropertyChange") propertyEvents[Text(handler, "Property") + ":Change"] = script;
                else events[eventName] = script;
            }
            if (events.Count > 0) json["events"] = events;
            if (propertyEvents.Count > 0) json["propertyEvents"] = propertyEvents;
        }

        private JsonArray List(string key, YMap list, string path)
        {
            var array = new JsonArray();
            foreach (var (name, map) in Children(list))
            {
                var element = new JsonObject { [ObjectTypeKey] = Text(map, "ObjectType") };
                // "<List>_<index>" is what an element without a name of its own is called.
                if (!Regex.IsMatch(name, $"^{Regex.Escape(key)}_[0-9]+$")) element["Name"] = name;
                Fill(element, map, $"{path}.{name}");
                array.Add(element);
            }
            return array;
        }

        // ---- values ----

        private JsonNode Leaf(string key, string text, string path)
        {
            if (TextOf(text, path) is { } known) return known;
            if (Authorizations.Contains(key)) return Without(AuthorizationPrefix, text);
            if (Graphics.Contains(key)) return Without("GraphicCollection.", text);
            if (key == "ResourceList") return Without("@Default.", text);
            if (key == ScreenJson.ContainedTypeKey)
                return FaceplateFile.Match(text) is { Success: true } m ? $"V{m.Groups["version"].Value.Replace('_', '.')}\\{m.Groups["name"].Value}" : text;
            if (Flags.TryGetValue(key, out var flags) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) && bits > 0)
                return string.Join(", ", flags.Where((_, i) => (bits & (1 << i)) != 0));
            return text;
        }

        private static readonly Regex FaceplateFile = new(@"^(?<name>.+)_V_(?<version>[0-9]+(?:_[0-9]+)*)$");

        private static string Without(string prefix, string text) => text.StartsWith(prefix, StringComparison.Ordinal) ? text.Substring(prefix.Length) : text;

        // A reference into the text library; null for any other value.
        private JsonObject? TextOf(string value, string path)
        {
            if (_texts.TryGetValue(value, out var texts)) return new JsonObject { [TextKey] = texts.DeepClone() };
            if (value.StartsWith("TextLibrary.Text_", StringComparison.Ordinal)) throw new FormatException($"'{path}' refers to {value}, which the screen's text library doesn't have");
            return null;
        }

        private JsonNode Typed(string type, string value, string path)
        {
            switch (type)
            {
                case "Ref":
                    return TextOf(value, path) ?? (JsonNode)Without("@Default.", Without(AuthorizationPrefix, value));
                case "Bool":
                    return string.Equals(value, "True", StringComparison.OrdinalIgnoreCase);
                case "Color":
                    return ParseColor(value) ?? throw new FormatException($"'{path}': '{value}' is not a color");
                case "String" or "WString":
                    return value;
                default:
                    return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? JsonValue.Create(number) : value;
            }
        }

        private static JsonObject Point(string value, string path)
        {
            var parts = value.Split(',');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var x) || !int.TryParse(parts[1], out var y)) throw new FormatException($"'{path}': a point is written as 'x,y', not '{value}'");
            return new JsonObject { ["X"] = x, ["Y"] = y };
        }

        // "Siemens Sans;13;0;0;0;400": name, size, italic, underline, strikeout, weight.
        private JsonObject Font(string reference, string path)
        {
            if (!_fonts.TryGetValue(reference, out var description)) throw new FormatException($"'{path}' refers to {reference}, which the screen's font library doesn't have");
            var parts = description.Split(';');
            if (parts.Length != 6) throw new FormatException($"{reference}: a font is written as 'name;size;italic;underline;strikeout;weight', not '{description}'");
            return new JsonObject
            {
                [ObjectTypeKey] = "HmiFontPart",
                ["Name"] = parts[0].Replace(" ", ""),
                ["Size"] = parts[1],
                ["Italic"] = parts[2] == "1",
                ["Underline"] = parts[3] == "1",
                ["StrikeOut"] = parts[4] == "1",
                ["Weight"] = parts[5] switch { "300" => "Light", "600" => "SemiBold", "700" => "Bold", _ => "Normal" },
            };
        }

        private JsonObject Interface(YMap? map, string path)
        {
            var json = new JsonObject();
            foreach (var (name, property) in Children(map))
            {
                var key = name.TrimStart('.');
                json[key] = Optional(property, "Tag") is { } tag ? tag
                    : Typed(Optional(property, "DataType") ?? "String", Optional(property, "Value") ?? "", $"{path}.{key}");
            }
            return json;
        }

        // ---- dynamizations ----

        private JsonObject Dynamization(YMap map, string path)
        {
            switch (Text(map, "ObjectType"))
            {
                case "HmiTagDynamic":
                    var tag = new JsonObject
                    {
                        [ScreenJson.TypeKey] = "Tag",
                        ["Tag"] = Text(map, "Tag"),
                        ["UseIndirectAddressing"] = Optional(map, "Indirect") == "True",
                        ["ReadOnly"] = Optional(map, "Direction") == "toTag",
                    };
                    if (Optional(map, "ValueConverter") is { Length: > 0 } name)
                        Converter(tag, _converters?.Get(name) as YMap ?? throw new FormatException($"'{path}' refers to {name}, which the screen has no entry for below ValueConverters"), path);
                    return tag;
                case "HmiScriptDynamic":
                    var script = ScriptOf(map, path);
                    script[ScreenJson.TypeKey] = "Script";
                    script["Trigger"] = Trigger(map);
                    return script;
                case "HmiResourceListDynamic":
                    return new JsonObject { [ScreenJson.TypeKey] = "ResourceList", ["ResourceList"] = Without("@Default.", Text(map, "ResourceList")), ["Tag"] = Optional(map, "Tag") ?? "" };
                case "HmiFlashingDynamic":
                    var flashing = new JsonObject { [ScreenJson.TypeKey] = "Flashing" };
                    foreach (var (key, to) in new[] { ("Value AS Color", "Color"), ("AlternateValue AS Color", "AlternateColor") })
                        if (Optional(map, key) is { } color) flashing[to] = Typed("Color", color, path);
                    foreach (var key in new[] { "FlashingCondition", "FlashingRate" })
                        if (Optional(map, key) is { } setting) flashing[key] = setting;
                    return flashing;
                case var type:
                    throw new FormatException($"'{path}': a dynamization of type {type} can't be written to this TIA Portal version");
            }
        }

        private void Converter(JsonObject dynamization, YMap converter, string path)
        {
            foreach (var entry in converter.Entries)
                if (entry.Key.Value.StartsWith("Default AS ", StringComparison.Ordinal) && entry.Value is YScalar def)
                    dynamization[DefaultKey] = Typed(entry.Key.Value.Substring(11), def.Value, path);

            var entries = new JsonArray();
            foreach (var (name, map) in Children(converter.Get("Entries")))
            {
                var entry = new JsonObject();
                switch (Text(map, "ObjectType"))
                {
                    case "HmiRangeValueConverterEntry":
                        entry[ScreenJson.TypeKey] = "MappingTableEntryRange";
                        break;
                    case "HmiBitValueConverterEntry" when Regex.Match(Optional(map, "ConditionPattern") ?? "", "^b([0-9]+)$") is { Success: true } bit:
                        entry[ScreenJson.TypeKey] = "MappingTableEntryBitmask";
                        entry["BitDynamizationType"] = "SingleBit";
                        entry["Condition"] = int.Parse(bit.Groups[1].Value, CultureInfo.InvariantCulture);
                        break;
                    case var type:
                        throw new FormatException($"'{path}': condition {name} ({type}) can't be written to this TIA Portal version");
                }
                foreach (var value in map.Entries)
                {
                    var key = value.Key.Value;
                    if (value.Value is not YScalar scalar) continue;
                    var typed = key.IndexOf(" AS ", StringComparison.Ordinal);
                    if (typed > 0) entry[key.Substring(0, typed)] = Typed(key.Substring(typed + 4), scalar.Value, $"{path}.{name}");
                    else if (key == "Flashing") entry[key] = scalar.Value == "True";
                    else if (key == "Rate") entry["FlashingRate"] = scalar.Value;
                }
                entries.Add(entry);
            }
            var condition = Optional(converter, "ConditionType") switch { null or "Undefined" => "None", "SingleBit" => "Singlebit", var other => other };
            if (condition == "None" && entries.Count == 0) return;
            dynamization["ValueConverter"] = new JsonObject { ["MappingTable"] = new JsonObject { ["ConditionType"] = condition, ["Entries"] = entries } };
        }

        private static readonly HashSet<string> Cycles = new(StringComparer.Ordinal) { "T100ms", "T250ms", "T500ms", "T1s", "T2s", "T5s", "T10s" };

        private static JsonObject Trigger(YMap map)
        {
            if (Optional(map, "TagTriggerMode") == "Automatic") return new JsonObject { ["Type"] = "AutomaticTags" };
            var tags = new JsonArray();
            foreach (var (_, trigger) in Children(map.Get("Triggers")))
            {
                if (Optional(trigger, "Cycle") is { } cycle)
                    return Cycles.Contains(cycle) ? new JsonObject { ["Type"] = cycle } : new JsonObject { ["Type"] = "CustomCycle", ["CustomDuration"] = cycle };
                if (Optional(trigger, "Tag") is { } tag) tags.Add(tag);
            }
            return tags.Count == 0 ? new JsonObject { ["Type"] = "Disabled" } : new JsonObject { ["Type"] = "Tags", ["Tags"] = tags };
        }

        // ---- scripts ----

        private static readonly Regex FunctionStart = new(@"^export (?<async>async )?function (?<name>\w+)\([^)\n]*\) \{", RegexOptions.Multiline);
        private static readonly Regex FunctionListComment = new(@"/\*\*\n \* @functionList:[^/]*\*/\s*$");

        private void ReadModule(string module, string file)
        {
            if (!_files.TryGetValue(file, out var content)) throw new FormatException($"the screen's script file {file} is missing");
            var text = content.Replace("\r\n", "\n");
            var starts = FunctionStart.Matches(text).Cast<Match>().ToList();
            var before = starts.Count > 0 ? text.Substring(0, starts[0].Index) : text;
            var listed = FunctionListComment.IsMatch(before);
            for (var i = 0; i < starts.Count; i++)
            {
                var name = starts[i].Groups["name"].Value;
                var from = starts[i].Index + starts[i].Length;
                var body = text.Substring(from, (i + 1 < starts.Count ? starts[i + 1].Index : text.Length) - from);
                var next = FunctionListComment.Match(body);
                if (next.Success) body = body.Substring(0, next.Index);
                body = body.TrimEnd();
                if (!body.EndsWith("}", StringComparison.Ordinal)) throw new FormatException($"{file}: function {name} doesn't end with a '}}' of its own");
                _functions[$"{module}.{name}"] = new Script { Code = body.Substring(0, body.Length - 1).Replace("\n", NewLine), Async = starts[i].Groups["async"].Success, FunctionList = listed };
                listed = next.Success;
            }

            before = before.IndexOf(Writer.EndOfGlobals, StringComparison.Ordinal) is var end and >= 0 ? before.Substring(0, end) : FunctionListComment.Replace(before, "");
            before = before.Trim('\n');
            _globals[module] = before.Trim().Length == 0 || before.Trim() == Writer.Placeholder(module) ? null : before.Replace("\n", NewLine);
        }

        private JsonObject ScriptOf(YMap map, string path)
        {
            var reference = Text(map, "Script");
            if (!_functions.TryGetValue(reference, out var script)) throw new FormatException($"'{path}' calls {reference}, which the screen's script file doesn't have");
            var json = new JsonObject { ["ScriptCode"] = script.Code, ["Async"] = script.Async };
            var global = script.FunctionList ? Writer.FunctionListModule : _globals[reference.Substring(0, reference.IndexOf('.'))];
            if (global != null) json["GlobalDefinitionAreaScriptCode"] = global;
            return json;
        }

        // ---- YAML ----

        private static IEnumerable<(string Name, YMap Map)> Children(YNode? node) =>
            (node as YMap)?.Entries.Where(e => e.Value is YMap).Select(e => (e.Key.Value, (YMap)e.Value)) ?? Enumerable.Empty<(string, YMap)>();

        private static List<string> Values(YNode? node) => node switch
        {
            YSeq sequence => sequence.Items.OfType<YScalar>().Select(s => s.Value).ToList(),
            YScalar scalar => new List<string> { scalar.Value },
            _ => new List<string>(),
        };

        private static string? Optional(YMap map, string key) => (map.Get(key) as YScalar)?.Value;

        private static string Text(YMap map, string key) => Optional(map, key) ?? throw new FormatException($"an object without '{key}'");

        private static YMap Wrap(string key, YNode value)
        {
            var map = new YMap();
            map.Set(key, value);
            return map;
        }
    }
}
