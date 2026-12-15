using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace TiaMcp.Formats;

// What to write to make a screen what its files say. An import by TIA Portal replaces a screen;
// where Openness has none, only the differences go to the object model. That is faster, and what
// Openness doesn't show (groups, layers, a font it has no name for) stays as it is.
public static partial class ScreenYaml
{
    public sealed class ChangeSet
    {
        public ChangeSet(JsonObject json, IReadOnlyList<string> notes, IReadOnlyList<string> errors) { Json = json; Notes = notes; Errors = errors; }

        /// <summary>The changed properties, and per changed or new item its own (see <see cref="ScreenJson"/>).</summary>
        public JsonObject Json { get; }

        /// <summary>Changes that can't be written, and are left out.</summary>
        public IReadOnlyList<string> Notes { get; }

        /// <summary>Why the files can't be written at all.</summary>
        public IReadOnlyList<string> Errors { get; }
    }

    /// <summary>
    /// wanted, current: the screen of the edited files and of the project as it is, both from
    /// <see cref="ToJson"/>; current is null for a new screen. defaultsOf: the values of a fresh
    /// screen (no "type") or item: what a property gets back that is no longer in the files.
    /// </summary>
    public static ChangeSet Changes(JsonObject wanted, JsonObject? current, Func<JsonObject, JsonObject?> defaultsOf) =>
        new Differ(defaultsOf).Compare(wanted, current ?? new JsonObject());

    private sealed class Differ
    {
        private static readonly string[] Keyed = { "dynamizations", "events", "propertyEvents" };
        private readonly Func<JsonObject, JsonObject?> _defaultsOf;
        private readonly List<string> _notes = new();
        private readonly List<string> _errors = new();
        private readonly Dictionary<string, List<string>> _unwritable = new(StringComparer.Ordinal);
        private readonly List<string> _noDefault = new();

        public Differ(Func<JsonObject, JsonObject?> defaultsOf) => _defaultsOf = defaultsOf;

        public ChangeSet Compare(JsonObject wanted, JsonObject current)
        {
            var patch = Object(wanted, current, _defaultsOf(wanted), "screen");
            var old = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var item in Items(current)) old[Name(item)] = item;

            var items = new JsonArray();
            foreach (var item in Items(wanted))
            {
                var name = Name(item);
                if (!old.TryGetValue(name, out var was) || !Same(item, was, ScreenJson.TypeKey) || !Same(item, was, ScreenJson.ContainedTypeKey))
                {
                    if (item[GroupKey] is { } group) _errors.Add($"'{name}' is a new item in group '{group}': this TIA Portal version can't put items in a group");
                    if (item[LayerKey] is { } layer) _notes.Add($"'{name}' goes to the first layer instead of '{layer}': this TIA Portal version can't set an item's layer.");
                    items.Add(Object(item, new JsonObject(), null, name, whole: true));
                    continue;
                }
                var changes = Object(item, was, _defaultsOf(item), name);
                if (changes.Count == 0) continue;
                changes[ScreenJson.NameKey] = name;
                items.Add(changes);
            }
            patch[ScreenJson.ItemsKey] = items;

            var wantedNames = Items(wanted).Select(Name).ToList();
            // What a write gives: the items there are keep their order, new ones come on top.
            var names = new HashSet<string>(wantedNames, StringComparer.Ordinal);
            var written = Items(current).Select(Name).Where(names.Contains).Concat(wantedNames.Where(n => !old.ContainsKey(n)));
            if (Items(wanted).All(i => i[GroupKey] == null && i[LayerKey] == null)
                && !wantedNames.SequenceEqual(written))
                _notes.Add("The order of the items (which is on top) is not written: in this TIA Portal version items keep their place and new ones come on top.");
            foreach (var kv in _unwritable)
                _notes.Add($"{kv.Key} of {Some(kv.Value)} is not written: this TIA Portal version doesn't give access to it.");
            if (_noDefault.Count > 0)
                _notes.Add($"No longer in the file, but the default isn't known, so left as it is: {Some(_noDefault)}. Write the value you want in the file.");
            return new ChangeSet(patch, _notes, _errors);
        }

        private static IEnumerable<JsonObject> Items(JsonObject screen) => (screen[ScreenJson.ItemsKey] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

        private static string Name(JsonObject item) => item[ScreenJson.NameKey]!.ToString();

        private static bool Same(JsonObject a, JsonObject b, string key) => JsonNode.DeepEquals(a[key], b[key]);

        private static bool IsPart(JsonNode? value) => value is JsonObject o && !o.ContainsKey(TextKey);

        private static bool IsList(JsonNode? value) => value is JsonArray { Count: > 0 } list && list.All(e => e is JsonObject o && o.ContainsKey(ObjectTypeKey));

        // whole: a new item, so also what says which it is.
        private JsonObject Object(JsonObject wanted, JsonObject current, JsonObject? defaults, string path, bool whole = false)
        {
            var patch = new JsonObject();
            // After the properties: those can need the object complete.
            var last = new List<KeyValuePair<string, JsonNode>>();
            foreach (var kv in wanted)
            {
                var (key, value, old) = (kv.Key, kv.Value, current[kv.Key]);
                if (key is ScreenJson.NameKey or ScreenJson.TypeKey)
                {
                    if (whole) patch[key] = value!.DeepClone();
                    continue;
                }
                if (key == ScreenJson.ItemsKey) continue;
                if (key[0] == '$') { Unwritable(key, value, old, path); continue; }
                if (JsonNode.DeepEquals(value, old)) continue;
                // A value the project's screen leaves out is at its default, which a file can also say.
                if (old == null && IsDefault(value, defaults?[key])) continue;
                if (key == "Name" && wanted[ObjectTypeKey]?.ToString() == "HmiFontPart" && !Fonts.Contains(value!.ToString())) { NotWritten($"font {value}", path); continue; }
                if (value is JsonObject keyed && Keyed.Contains(key))
                {
                    if (Scripts(keyed, old as JsonObject) is { Count: > 0 } changed) last.Add(new(key, changed));
                }
                else if (IsPart(value))
                {
                    if (Object((JsonObject)value!, old as JsonObject ?? new JsonObject(), defaults?[key] as JsonObject, $"{path}.{key}") is { Count: > 0 } changes) patch[key] = changes;
                }
                else if (IsList(value))
                {
                    patch[key] = List((JsonArray)value!, old as JsonArray, $"{path}.{key}");
                }
                else patch[key] = value?.DeepClone();
            }

            foreach (var kv in current)
            {
                var (key, old) = (kv.Key, kv.Value);
                if (wanted.ContainsKey(key) || key[0] == '$' || key is ScreenJson.NameKey or ScreenJson.ItemsKey or ScreenJson.TypeKey) continue;
                if (Keyed.Contains(key)) last.Add(new(key, Removed((JsonObject)old!)));
                else if (IsPart(old))
                {
                    if (Object(new JsonObject(), (JsonObject)old!, defaults?[key] as JsonObject, $"{path}.{key}") is { Count: > 0 } changes) patch[key] = changes;
                }
                else if (defaults?[key] is { } def) patch[key] = Plain(def);
                else if (old is JsonArray) patch[key] = new JsonArray();
                else NoDefault($"{path}.{key}");
            }

            StaticValues(patch, wanted, current);
            foreach (var kv in last) patch[kv.Key] = kv.Value;
            return patch;
        }

        // The fonts Openness has a name for.
        private static readonly HashSet<string> Fonts = new(StringComparer.Ordinal) { "Arial", "SiemensSans", "SimSun", "TimesNewRoman" };

        private static bool IsDefault(JsonNode? value, JsonNode? def)
        {
            if (value is not JsonValue || def is not JsonValue) return false;
            var (text, known) = (value.ToString(), def.ToString());
            return string.Equals(text, known, StringComparison.OrdinalIgnoreCase) || (known.StartsWith("#", StringComparison.Ordinal) && ParseColor(text) == known);
        }

        private void NotWritten(string what, string path)
        {
            if (!_unwritable.TryGetValue(what, out var objects)) _unwritable[what] = objects = new List<string>();
            objects.Add($"'{path}'");
        }

        private void NoDefault(string path) => _noDefault.Add($"'{path}'");

        private static string Some(IReadOnlyCollection<string> names) =>
            names.Count > 3 ? $"{names.Count} objects ({string.Join(", ", names.Take(3))}, ...)" : string.Join(", ", names);

        private static JsonObject Removed(JsonObject entries)
        {
            var removed = new JsonObject();
            foreach (var entry in entries) removed[entry.Key] = null;
            return removed;
        }

        // The static value of a dynamized property is in the files twice: at the property and as
        // the default of its value converter.
        private static void StaticValues(JsonObject patch, JsonObject wanted, JsonObject current)
        {
            foreach (var kv in wanted["dynamizations"] as JsonObject ?? new JsonObject())
            {
                if (kv.Value is not JsonObject dynamization || dynamization[DefaultKey] is not { } value || !Same(wanted, current, kv.Key)) continue;
                var old = (current["dynamizations"] as JsonObject)?[kv.Key] as JsonObject;
                if (!JsonNode.DeepEquals(value, old?[DefaultKey])) patch[kv.Key] = value.DeepClone();
            }
        }

        // A typed faceplate value (see HmiScreenConverter) as just the value.
        private static JsonNode Plain(JsonNode value) => (value is JsonObject o && o.ContainsKey(DataTypeKey) ? o["Value"]! : value).DeepClone();

        private void Unwritable(string key, JsonNode? wanted, JsonNode? current, string path)
        {
            // Without it in the project's own: a new object, or one whose value isn't known.
            if (NotInObjectModel.Contains(key.Substring(1)) && current != null && !JsonNode.DeepEquals(wanted, current)) NotWritten(key.Substring(1), path);
        }

        // Dynamizations and events: null removes one, one of another type is replaced as a whole.
        private static JsonObject Scripts(JsonObject wanted, JsonObject? current)
        {
            var patch = new JsonObject();
            foreach (var kv in wanted)
            {
                var value = (JsonObject)kv.Value!;
                if (current?[kv.Key] is not JsonObject old || !Same(value, old, ScreenJson.TypeKey))
                {
                    var whole = (JsonObject)value.DeepClone();
                    whole.Remove(DefaultKey);
                    patch[kv.Key] = whole;
                    continue;
                }
                var changes = new JsonObject();
                foreach (var entry in value)
                    if (entry.Key[0] != '$' && !JsonNode.DeepEquals(entry.Value, old[entry.Key]) && !(entry.Key == "ScriptCode" && entry.Value!.ToString().Trim() == old[entry.Key]?.ToString().Trim())) changes[entry.Key] = entry.Value?.DeepClone();
                if (old.ContainsKey("ValueConverter") && !value.ContainsKey("ValueConverter"))
                    changes["ValueConverter"] = new JsonObject { ["MappingTable"] = new JsonObject { ["Entries"] = new JsonArray(), ["ConditionType"] = "None" } };
                if (old.ContainsKey("GlobalDefinitionAreaScriptCode") && !value.ContainsKey("GlobalDefinitionAreaScriptCode"))
                    changes["GlobalDefinitionAreaScriptCode"] = "";
                if (changes.Count == 0) continue;
                if (value[ScreenJson.TypeKey] is { } type) changes[ScreenJson.TypeKey] = type.DeepClone();
                patch[kv.Key] = changes;
            }
            foreach (var kv in current ?? new JsonObject())
                if (!wanted.ContainsKey(kv.Key)) patch[kv.Key] = null;
            return patch;
        }

        // Lists are written by position, as a whole. A file leaves out an element's defaults, so
        // those are filled in where the element now at that position has something else.
        private JsonArray List(JsonArray wanted, JsonArray? current, string path)
        {
            var result = new JsonArray();
            for (var i = 0; i < wanted.Count; i++)
            {
                var element = (JsonObject)wanted[i]!.DeepClone();
                var old = current != null && i < current.Count ? current[i] as JsonObject : null;
                foreach (var kv in element.Where(kv => kv.Key[0] == '$')) Unwritable(kv.Key, kv.Value, old?[kv.Key], $"{path}[{i}]");
                var type = element[ObjectTypeKey]!.ToString();
                if (old != null) Complete(element, old, type.EndsWith("ColumnPart", StringComparison.Ordinal) ? Columns : ElementDefaults.TryGetValue(type, out var d) ? d : null, $"{path}[{i}]");
                result.Add(element);
            }
            return result;
        }

        private void Complete(JsonObject element, JsonObject old, JsonObject? defaults, string path)
        {
            foreach (var kv in old)
            {
                var (key, value) = (kv.Key, kv.Value);
                if (key[0] == '$' || key == "Name") continue;
                var partDefaults = defaults?[key] as JsonObject ?? (key == "Header" ? Columns : null);
                if (element[key] is { } present)
                {
                    if (IsPart(value) && IsPart(present) && !Keyed.Contains(key)) Complete((JsonObject)present, (JsonObject)value!, partDefaults, $"{path}.{key}");
                    else if (IsList(present) && IsList(value)) element[key] = List((JsonArray)present, (JsonArray)value!, $"{path}.{key}");
                }
                else if (Keyed.Contains(key)) element[key] = Removed((JsonObject)value!);
                else if (IsPart(value))
                {
                    var filled = new JsonObject();
                    Complete(filled, (JsonObject)value!, partDefaults, $"{path}.{key}");
                    if (filled.Count > 0) element[key] = filled;
                }
                else if (value is JsonObject text)
                {
                    var empty = new JsonObject();
                    foreach (var language in (JsonObject)text[TextKey]!) empty[language.Key] = "";
                    element[key] = new JsonObject { [TextKey] = empty };
                }
                else if (defaults?[key] is { } def) element[key] = def.DeepClone();
                else if (value is JsonArray) element[key] = new JsonArray();
                else NoDefault($"{path}.{key}");
            }
        }
    }
}
