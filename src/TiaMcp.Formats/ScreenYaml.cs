using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TiaMcp.Formats;

/// <summary>
/// Writes a screen read from the Openness object model (see <see cref="ScreenJson"/>) as the files
/// TIA Portal V21.1 itself exports (see <see cref="ScreenDocuments"/>), so that a screen has one
/// format in every version. The JSON must say what the object model knows and plain JSON doesn't:
/// <see cref="ObjectTypeKey"/> on every nested object, and the objects <see cref="TextKey"/>,
/// <see cref="AuthorizationKey"/>, <see cref="TagKey"/> and <see cref="TextListKey"/> for such values
/// (a text in all languages; what a faceplate property refers to).
/// </summary>
public static partial class ScreenYaml
{
    public const string ObjectTypeKey = "$type";
    public const string TextKey = "$text";
    public const string AuthorizationKey = "$authorization";
    public const string TagKey = "$tag";
    public const string StructureTagKey = "$structureTag";
    public const string TextListKey = "$textList";
    public const string DataTypeKey = "$dataType";

    private const string Header = "#Version: 2.0\r\n#DirectExport\r\n\r\n";
    private const string NewLine = "\r\n";
    private const string TriggerModule = "VirtualTriggerModule";
    private const string EventModule = "VirtualEventModule";
    private const string AuthorizationPrefix = "Default function right container for the device .";

    private static readonly HashSet<string> Authorizations = new(StringComparer.Ordinal) { "Authorization" };
    private static readonly HashSet<string> Graphics = new(StringComparer.Ordinal) { "Graphic", "AlternateGraphic", "BackGraphic", "Icon", "MarkerGraphic" };

    // Enumerations that combine: TIA Portal writes a combination as its number.
    private static readonly Dictionary<string, string[]> Flags = new(StringComparer.Ordinal)
    {
        ["ActiveAlarmsViewSetup"] = VisibleAlarms,
        ["AlarmDefinitionViewSetup"] = VisibleAlarms,
        ["DialMode"] = ScaleModes,
        ["ScaleMode"] = ScaleModes,
        ["EditMode"] = new[] { "Update", "Create", "Delete" },
        ["GridLines"] = new[] { "VerticalMajor", "HorizontalMajor", "VerticalMinor", "HorizontalMinor" },
        ["GridLineVisibility"] = new[] { "Vertical", "Horizontal" },
        ["PeakIndicators"] = new[] { "Low", "High" },
        ["SupportedNavigation"] = new[] { "Backward", "Foreward" },
        ["ThresholdIndicators"] = new[] { "Lines", "Markers" },
        ["WindowFlags"] = new[] { "ShowCaption", "ShowBorder", "AlwaysOnTop", "CanSize", "CanMove", "CanMaximize", "CanClose", "AlwaysInParent" },
    };

    private static string[] VisibleAlarms => new[] { "UnSuppressed", "Disabled", "SuppressedByDesign", "Shelved" };
    private static string[] ScaleModes => new[] { "Labels", "Ticks" };

    // The object model gives every value of a list element (a column, an axis, a trend), where an
    // export leaves out these. (For other objects the JSON already leaves the defaults out.)
    private const string ColumnDefaults = """{"AllowSort":true,"BackColor":"#00000000","Enabled":true,"ForeColor":"#00000000","MaximumWidth":0,"MinimumWidth":0,"OutputFormat":"","SortDirection":"None","SortOrder":0,"UseAlarmColors":true,"Content":{"ContentMode":"Text","GraphicStretchMode":"None","HorizontalTextAlignment":"Left","Spacing":5,"SplitRatio":0.5,"TextPosition":"Left","TextTrimming":"None","VerticalTextAlignment":"Center"}}""";
    private const string BarElementDefaults = """{"AlternateBackColor":"#FF6F8BBF","AlternateBorderColor":"#FF000000","BackColor":"#FF7B92A2","BorderColor":"#00000000","BorderWidth":2,"CustomID":0,"Enabled":true,"ForeColor":"#FFFFFFFF","Height":40,"HotKey":0,"IsAlternateState":false,"MaximumHeight":0,"MaximumWidth":0,"MinimumHeight":0,"MinimumWidth":0,"Width":44,"Padding":{"Bottom":2,"Left":2,"Right":2,"Top":2},"Content":{"ContentMode":"Graphic","GraphicStretchMode":"Uniform","HorizontalTextAlignment":"Left","Spacing":5,"SplitRatio":0.5,"TextPosition":"Left","TextTrimming":"None","VerticalTextAlignment":"Center"}}""";

    private static readonly Dictionary<string, JsonObject> ElementDefaults = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["HmiControlBarButtonPart"] = BarElementDefaults,
        ["HmiControlBarToggleSwitchPart"] = BarElementDefaults,
        ["HmiHelpLinePart"] = """{"Value":0,"Visible":true}""",
        ["HmiTimeAxisPart"] = """{"AlwaysShowRecent":true,"AutoScaling":true,"AxisColor":"#FF21292F","LabelColor":"#FF21292F","OutputFormat":"","PointCount":120,"RangeType":"TimeRange","TickColor":"#FF1C1F30","TimeRangeFactor":1,"Visible":true}""",
        ["HmiTrendAreaPart"] = """{"BackColor":"#FFFAFBFC","GridLines":"VerticalMajor, HorizontalMajor","MajorGridLinesColor":"#FFCDD9E1","MinorGridLinesColor":"#FFD9D9D9","SizeFactor":1,"Visible":true,"Ruler":{"Width":2},"StatisticRulers":{"Width":2}}""",
        ["HmiTrendPart"] = """{"AggregationMode":"TimeAverageStepped","AlternateBackColor":"#FFC5E876","BackColor":"#FF239196","BackFillPattern":"Transparent","DashType":"Solid","LineColor":"#FF239196","LineWidth":1,"MarkerColor":"#FF000000","MarkerDimension":3,"MarkerType":"None","ShowLoggedDataImmediately":true,"TrendMode":"Interpolated","Visible":true,"DataSourceY":{"Source":"","VisualizeQuality":true},"QualityVisualization":{"BadColor":"#FF000000","UncertainColor":"#F0000000","Visible":true}}""",
        ["HmiYValueAxisPart"] = """{"ApplyScalingEntries":false,"AutoRange":true,"AutoScaling":true,"BeginValue":0,"EndValue":100,"LabelColor":"#FF21292F","OutputFormat":"{I}","ScaleMode":"Labels","ScalingType":"Linear","ShowScalingDisplayNames":false,"TickColor":"#FF1C1F30","Visible":true}""",
    }.ToDictionary(kv => kv.Key, kv => (JsonObject)JsonNode.Parse(kv.Value)!, StringComparer.Ordinal);

    private static readonly JsonObject Columns = (JsonObject)JsonNode.Parse(ColumnDefaults)!;

    private static void PruneElement(JsonObject element, string type)
    {
        if (type.EndsWith("ColumnPart", StringComparison.Ordinal)) PruneElement(element, Columns);
        else PruneElement(element, ElementDefaults.TryGetValue(type, out var defaults) ? defaults : new JsonObject());
        // A column's header has a content of its own.
        if (element["Header"] is JsonObject header) PruneElement(header, Columns);
    }

    private static void PruneElement(JsonObject element, JsonObject defaults)
    {
        foreach (var key in element.Select(kv => kv.Key).ToList())
        {
            var value = element[key];
            if (value is JsonObject text && text[TextKey] is JsonObject texts)
            {
                if (texts.All(t => t.Value?.ToString().Length is null or 0)) element.Remove(key);
            }
            else if (value is JsonObject part && defaults[key] is JsonObject partDefaults)
            {
                PruneElement(part, partDefaults);
                if (part.All(kv => kv.Key == ObjectTypeKey)) element.Remove(key);
            }
            else if (defaults.TryGetPropertyValue(key, out var def) && JsonNode.DeepEquals(value, def)) element.Remove(key);
        }
    }

    // What the elements of a control's bar do ("Mapping"). The object model doesn't show it, but
    // it has them in this fixed order (exported from new controls by TIA Portal V21.1).
    private static readonly Dictionary<string, string> BarElements = new(StringComparer.Ordinal)
    {
        ["HmiAlarmControl.StatusBar"] = "TimeBase Date Time PendingAlarms Alarms PendingAcknowledgeableAlarms PendingShelvedAlarms Selection DisplayOption Disabled HasPendingShelvedAlarms ConnectionStatus StartTime EndTime CurrentContextHint StatusText PendingResettableAlarms",
        ["HmiAlarmControl.ToolBar"] = "ShowActiveAlarms ShowLoggedAlarms ShowLoggedAlarmsUpdated ShowDefinedAlarms AlarmStatisticsView AlarmAnnunciator FirstLine PreviousLine NextLine LastLine MoveToNextAcknowledgeableAlarm PreviousPage NextPage SingleAcknowledgment GroupAcknowledgment SingleReset AlwaysShowRecent InfoTextSetup CommentsSetup StatisticsSetup DisableAlarm EnableAlarm ShelveAlarm UnshelveAlarm CopyLines TimeBaseSetup SelectionDisplay SortSetup DisplayOptionsSetup DisabledAlarmsSetup Export SelectContext UserProfileSettings",
        ["HmiDetailedParameterControl.StatusBar"] = "StatusText",
        ["HmiDetailedParameterControl.ToolBar"] = "Create Save SaveAs Rename WriteToPLC ReadFromPLC Import Export Cancel Delete 55",
        ["HmiFunctionTrendControl.StatusBar"] = "ConnectionStatus StatusText",
        ["HmiFunctionTrendControl.ToolBar"] = "StartStop ZoomXAxisPlusMinus ZoomArea ZoomPlusMinus ZoomYAxisPlusMinus OriginalView PreviousTrend NextTrend Ruler MoveTrendArea MoveAxesArea SelectTimeRange SelectTrends SelectDataConnection Print Export UserProfileSettings",
        ["HmiMediaControl.StatusBar"] = "StatusText",
        ["HmiMediaControl.ToolBar"] = "Play Pause Stop SeekForward SeekBackward Mute",
        ["HmiProcessDiagnosisGraphOverviewControl.StatusBar"] = "CriteriaAnalysis ConnectionStatus",
        ["HmiProcessDiagnosisGraphOverviewControl.ToolBar"] = "NextStep JumpToAlarmControl JumpToPlcCodeViewer JumpToTiaPortal",
        ["HmiProcessDiagnosisOverviewControl.StatusBar"] = "Information ConnectionStatus",
        ["HmiProcessDiagnosisOverviewControl.ToolBar"] = "JumpToAlarmControl",
        ["HmiProcessDiagnosisPlcCodeViewerControl.StatusBar"] = "ConnectionStatus StatusText",
        ["HmiProcessDiagnosisPlcCodeViewerControl.ToolBar"] = "Previous Next ZoomIn ZoomOut ToggleGRAPHMode ToggleDetailView ToggleCriteriaAnalysis",
        ["HmiSystemDiagnosisControl.StatusBar"] = "ConnectionStatus Path",
        ["HmiSystemDiagnosisControl.ToolBar"] = "Home Reload 2 3 FirstLine PreviousLine NextLine LastLine SplitView Back ShowDiagnosticBuffer",
        ["HmiTrendCompanion.StatusBar"] = "TimeBase Date Time Column Row Source ConnectionStatus StatusText",
        ["HmiTrendCompanion.ToolBar"] = "CalculateStatistics DefineStatisticsArea RulerWindow Print Export",
        ["HmiTrendControl.StatusBar"] = "TimeBase Date Time ConnectionStatus StartTime EndTime CurrentContextHint StatusText",
        ["HmiTrendControl.ToolBar"] = "FirstRecord PreviousRecord StartStop NextRecord LastRecord PreviousTrend NextTrend Ruler ZoomTimeAxisPlusMinus ZoomValueAxisPlusMinus ZoomArea ZoomPlusMinus MoveTrendArea MoveAxesArea OriginalView SelectTimeRange SelectTrends SelectDataConnection DefineStatisticsArea CalculateStatistics Print Export SelectContext UserProfileSettings",
        ["HmiWebControl.StatusBar"] = "StatusText",
        ["HmiWebControl.ToolBar"] = "Home Reload Address",
    };

    /// <summary>Files: name and content. Notes: what could not be written.</summary>
    public sealed class Result
    {
        public Result(IReadOnlyList<(string Name, string Content)> files, IReadOnlyList<string> notes) { Files = files; Notes = notes; }
        public IReadOnlyList<(string Name, string Content)> Files { get; }
        public IReadOnlyList<string> Notes { get; }
    }

    public static Result FromJson(JsonObject screen, string stem, IReadOnlyList<string> languages, string defaultLanguage) =>
        new Writer(stem, languages, defaultLanguage).Write(screen);

    /// <summary>The name TIA Portal gives the script function of an object ("100 - Main" -> "_00___Main").</summary>
    public static string Identifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' ? c : '_');
        if (sb.Length > 0 && char.IsDigit(sb[0])) sb[0] = '_';
        return sb.ToString();
    }

    private static readonly Regex ColorValue = new("^#[0-9A-Fa-f]{8}$");
    private static readonly Dictionary<int, string> ColorNames = BuildColorNames();

    private static Dictionary<int, string> BuildColorNames()
    {
        var names = new Dictionary<int, string>();
        foreach (KnownColor known in Enum.GetValues(typeof(KnownColor)))
        {
            var color = Color.FromKnownColor(known);
            // Two names for one color (Fuchsia and Magenta): TIA Portal uses the last one.
            if (!color.IsSystemColor) names[color.ToArgb()] = color.Name;
        }
        return names;
    }

    private static string FormatColor(string value)
    {
        var argb = int.Parse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (ColorNames.TryGetValue(argb, out var name)) return name;
        // "Yellow 70%": a named color that is partly transparent. TIA Portal rounds it like this.
        var percent = (int)Math.Round(((argb >> 24) & 0xFF) / 2.55);
        if (percent > 0 && ColorNames.TryGetValue(argb | unchecked((int)0xFF000000), out name)) return $"{name} {percent}%";
        return "0x" + argb.ToString("X", CultureInfo.InvariantCulture);
    }

    private sealed class Writer
    {
        private readonly string _stem;
        private readonly IReadOnlyList<string> _languages;
        private readonly string _defaultLanguage;
        private readonly List<string> _notes = new();
        private readonly List<IReadOnlyList<string>> _texts = new();
        private readonly List<string> _fonts = new();
        // Written after the rest of the screen, as TIA Portal does: their texts are numbered last.
        private readonly List<(string Name, JsonObject? Converter, string Property, JsonNode? Default)> _converters = new();
        private readonly Dictionary<string, StringBuilder> _functions = new() { [TriggerModule] = new(), [EventModule] = new() };
        private readonly Dictionary<string, List<string>> _globals = new() { [TriggerModule] = new(), [EventModule] = new() };
        private readonly HashSet<string> _functionNames = new(StringComparer.Ordinal);
        private bool _hasScripts;
        private int _faceplateTexts;

        public Writer(string stem, IReadOnlyList<string> languages, string defaultLanguage)
        {
            _stem = stem;
            _languages = languages;
            _defaultLanguage = defaultLanguage;
        }

        public Result Write(JsonObject json)
        {
            var name = json[ScreenJson.NameKey]!.ToString();
            var screen = Object("HmiScreen", json, name, name);
            var items = new YMap();
            foreach (var item in (json[ScreenJson.ItemsKey] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var itemName = item[ScreenJson.NameKey]!.ToString();
                items.Set(itemName, Object(ItemType(item), item, itemName, itemName));
            }

            if (_hasScripts)
            {
                var modules = new YMap();
                foreach (var module in new[] { TriggerModule, EventModule })
                    modules.Set(module, Map(("ObjectType", "HmiScriptModule"), ("ScriptFile", ScriptFile(module))));
                screen.Set("ScriptModules", modules);
            }
            if (_converters.Count > 0)
            {
                var converters = new YMap();
                foreach (var (converter, value, property, def) in _converters) converters.Set(converter, Converter(name, value, property, def));
                screen.Set("ValueConverters", converters);
            }
            var layer = Map(("ObjectType", "HmiLayerPart"));
            if (items.Entries.Count > 0) layer.Set("Items", items);
            screen.Set("Layers", Map("Layer_0", layer));

            var files = new List<(string, string)> { (_stem + ScreenDocuments.MainSuffix, Emit(Map("Screens", Map(name, screen)))) };
            if (_texts.Count > 0)
                files.Add((_stem + ".screen.TextLibrary.hmi.yml", Library("TextLibraries", "TextLibrary", "HmiTextLibrary", "Text", "HmiText", "Text", _texts)));
            if (_fonts.Count > 0)
                files.Add((_stem + ".screen.FontLibrary.hmi.yml", Library("FontDescLibraries", "FontLibrary", "HmiFontDescLibrary", "Font", "HmiFont", "FontDescription",
                    _fonts.Select(f => (IReadOnlyList<string>)_languages.Select(_ => f).ToList()).ToList())));
            if (_hasScripts)
            {
                files.Add((ScriptFile(TriggerModule), Script(TriggerModule)));
                files.Add((ScriptFile(EventModule), Script(EventModule)));
            }
            if (_faceplateTexts > 0)
                _notes.Add($"Openness gives a text of a faceplate property in the editing language only; {_faceplateTexts} such text(s) have that text in every language.");
            return new Result(files, _notes);
        }

        private string ScriptFile(string module) => $"{_stem}.screen.{module}.hmi.js";

        private static string ItemType(JsonObject item) => item[ScreenJson.TypeKey]!.ToString() switch
        {
            "Text" => "HmiTextItem",
            var type => "Hmi" + type,
        };

        // owner: what a script function is named after; path: for the notes.
        private YMap Object(string type, JsonObject json, string owner, string path)
        {
            var map = Map(("ObjectType", type));
            var nested = new List<KeyValuePair<string, YNode>>();
            foreach (var kv in json)
            {
                var (key, value) = (kv.Key, kv.Value);
                if (value == null || key[0] == '$' || key is ScreenJson.NameKey or ScreenJson.TypeKey or ScreenJson.ItemsKey or "dynamizations" or "events" or "propertyEvents") continue;
                switch (value)
                {
                    case JsonObject text when text[TextKey] is JsonObject texts:
                        map.Set(key, Text(texts));
                        break;
                    case JsonObject font when key is "Font" || (font[ObjectTypeKey]?.ToString() == "HmiFontPart"):
                        nested.Add(new(key, Map(("ObjectType", "HmiFontPart"), ("Description", Font(font)))));
                        break;
                    case JsonObject part when key == "Interface":
                        map.Set(".CustomProperties", Interface(type, part, owner, path));
                        break;
                    case JsonObject part:
                        if (key is "ToolBar" or "StatusBar") MapBarElements(type, key, part, $"{path}.{key}");
                        nested.Add(new(key, Object(PartType(part, key), part, $"{owner}_{key}", $"{path}.{key}")));
                        break;
                    case JsonArray points when key == "Points":
                        map.Set(key, Sequence(points.OfType<JsonObject>().Select(p => $"{Number(p["X"])},{Number(p["Y"])}")));
                        break;
                    case JsonArray list when list.All(e => e is JsonObject):
                        if (key == "Trends" && type == "HmiTrendAreaPart") AssignAxes(json, list, path);
                        nested.Add(new(key, List(key, list, owner, path)));
                        break;
                    case JsonArray values:
                        map.Set(key, Sequence(values.Select(v => v?.ToString() ?? "")));
                        break;
                    default:
                        if (Leaf(key, value) is { } leaf) map.Set(key == "ProcessValue" ? $"ProcessValue AS {DataType(value)}" : key, leaf);
                        break;
                }
            }

            if (json["dynamizations"] is JsonObject { Count: > 0 } dynamizations) map.Set("Dynamics", Dynamics(dynamizations, json, owner, path));
            var events = Events(json["events"] as JsonObject, json["propertyEvents"] as JsonObject, owner, path);
            if (events.Entries.Count > 0) map.Set("EventHandlers", events);
            foreach (var kv in nested) map.Set(kv.Key, kv.Value);
            return map;
        }

        private void MapBarElements(string control, string bar, JsonObject part, string path)
        {
            if (part["Elements"] is not JsonArray { Count: > 0 } elements) return;
            var mapping = BarElements.TryGetValue($"{control}.{bar}", out var known) ? known.Split(' ') : Array.Empty<string>();
            if (mapping.Length != elements.Count)
            {
                Note(path, "what its elements do");
                part.Remove("Elements");
                return;
            }
            for (var i = 0; i < mapping.Length; i++)
                if (elements[i] is JsonObject element) element["Mapping"] = mapping[i];
        }

        // The object model doesn't show which axes a trend uses; a trend needs them.
        private void AssignAxes(JsonObject area, JsonArray trends, string path)
        {
            foreach (var (property, lists) in new[] { ("TimeAxis", new[] { "BottomTimeAxes", "TopTimeAxes" }), ("YValueAxis", new[] { "LeftValueAxes", "RightValueAxes" }) })
            {
                var axes = lists.SelectMany(l => (area[l] as JsonArray ?? new JsonArray()).Select(a => $".{l}.{a?["Name"]}")).ToList();
                if (axes.Count == 0) continue;
                foreach (var trend in trends.OfType<JsonObject>()) trend[property] = axes[0];
                if (axes.Count > 1) _notes.Add($"'{path}': Openness doesn't show which {property} a trend uses; all got the first one.");
            }
        }

        private void Note(string path, string what) => _notes.Add($"'{path}': {what} can't be written in this format yet.");

        private static string PartType(JsonObject part, string key) =>
            part[ObjectTypeKey]?.ToString() ?? (part[ScreenJson.TypeKey] is { } t ? "Hmi" + t : throw new InvalidOperationException($"no {ObjectTypeKey} for '{key}'"));

        // A part list is a mapping: by the elements' own names, else "<List>_<index>".
        private YMap List(string key, JsonArray list, string owner, string path)
        {
            var map = new YMap();
            var index = 0;
            foreach (var element in list.OfType<JsonObject>())
            {
                var name = element["Name"]?.ToString();
                var fallback = $"{key}_{index++}";
                if (string.IsNullOrEmpty(name) || map.Get(name!) != null) name = fallback;
                var body = (JsonObject)element.DeepClone();
                body.Remove("Name");
                PruneElement(body, PartType(element, key));
                map.Set(name!, Object(PartType(element, key), body, $"{owner}_{name}", $"{path}.{key}.{name}"));
            }
            return map;
        }

        // ---- values ----

        // Null for a reference to nothing, which TIA Portal leaves out.
        private static YScalar? Leaf(string key, JsonNode value)
        {
            var text = Scalar(value);
            if (Authorizations.Contains(key)) return text is "" or "None" ? null : new YScalar(AuthorizationPrefix + text);
            if (Graphics.Contains(key)) return text.Length == 0 ? null : new YScalar("GraphicCollection." + text);
            if (key == "ResourceList") return text.Length == 0 ? null : new YScalar("@Default." + text);
            if (key == "ContainedType") return new YScalar(ContainedType(text));
            if (Flags.TryGetValue(key, out var flags)) return new YScalar(FlagValue(flags, text));
            if (value.GetValueKind() != JsonValueKind.String) return new YScalar(text, ' ');
            return ColorValue.IsMatch(text) ? new YScalar(FormatColor(text), ' ') : new YScalar(text);
        }

        private static string FlagValue(string[] flags, string text)
        {
            var names = text.Split(',').Select(n => n.Trim()).ToList();
            return names.Count == 1 ? text : names.Sum(n => 1 << Array.IndexOf(flags, n)).ToString(CultureInfo.InvariantCulture);
        }

        private static readonly Regex FaceplateVersion = new(@"^V(?<version>[0-9.]+)\\(?<name>.+)$");

        private static string ContainedType(string value) =>
            FaceplateVersion.Match(value) is { Success: true } m ? $"{m.Groups["name"].Value}_V_{m.Groups["version"].Value.Replace('.', '_')}" : value;

        private static string Scalar(JsonNode value) => value.GetValueKind() switch
        {
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            JsonValueKind.Number => Number(value),
            _ => value.ToString(),
        };

        private static string Number(JsonNode? value) => value == null ? "0" : value.ToJsonString();

        private static bool IsColor(JsonNode? value) => value?.GetValueKind() == JsonValueKind.String && ColorValue.IsMatch(value.ToString());

        // The type in a key such as "Value AS Color".
        private static string DataType(JsonNode value) => value.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => "Bool",
            JsonValueKind.Number => "DInt",
            JsonValueKind.Object => "Ref",
            _ => IsColor(value) ? "Color" : "String",
        };

        private YScalar Text(JsonObject texts)
        {
            _texts.Add(_languages.Select(l => texts[l]?.ToString() ?? "").ToList());
            return new YScalar($"TextLibrary.Text_{_texts.Count}", ' ');
        }

        private string Font(JsonObject font)
        {
            static string Flag(JsonNode? value) => value?.GetValueKind() == JsonValueKind.True ? "1" : "0";
            var name = font["Name"]?.ToString() switch
            {
                null or "SiemensSans" => "Siemens Sans",
                "TimesNewRoman" => "Times New Roman",
                var other => other,
            };
            var weight = font["Weight"]?.ToString() switch { "Light" => 300, "SemiBold" => 600, "Bold" => 700, _ => 400 };
            var size = font["Size"] is { } s ? Number(s) : "13";
            var description = $"{name};{size};{Flag(font["Italic"])};{Flag(font["Underline"])};{Flag(font["StrikeOut"])};{weight}";
            var index = _fonts.IndexOf(description);
            if (index < 0) { index = _fonts.Count; _fonts.Add(description); }
            return $"FontLibrary.Font_{index + 1}";
        }

        // ---- faceplate interface ----

        private YMap Interface(string type, JsonObject json, string owner, string path)
        {
            var map = Map(("ObjectType", "HmiFaceplateInterfacePropertyCollection"));
            foreach (var kv in json)
            {
                if (kv.Value == null) continue;
                YMap property;
                switch (kv.Value)
                {
                    case JsonObject o when o[StructureTagKey] is { } tag:
                        property = Map(("ObjectType", "HmiFaceplateStructureTagProperty"), ("Tag", tag.ToString()));
                        break;
                    case JsonObject o when o[TagKey] is { } tag:
                        property = Map(("ObjectType", "HmiFaceplateTagProperty"), ("Tag", tag.ToString()));
                        break;
                    case JsonObject o when o[AuthorizationKey] is { } right:
                        property = Simple(new YScalar(right.ToString().Length == 0 ? "" : AuthorizationPrefix + right), "Ref");
                        break;
                    case JsonObject o when o[TextListKey] is { } list:
                        property = Simple(new YScalar("@Default." + list), "Ref");
                        break;
                    case JsonObject o when o[TextKey] is JsonObject texts:
                        if (_languages.Count > 1 && texts.Any(t => t.Value?.ToString().Length > 0)) _faceplateTexts++;
                        property = Simple(Text(texts), "Ref");
                        break;
                    case JsonObject o when o["Value"] is { } value && o[DataTypeKey] is { } dataType:
                        property = Simple(Leaf("Value", value)!, dataType.ToString());
                        break;
                    case JsonObject o when o[ScreenJson.TypeKey] != null:
                        Note($"{path}.{kv.Key}", "a dynamized faceplate property");
                        continue;
                    default:
                        property = Simple(Leaf("Value", kv.Value)!, DataType(kv.Value));
                        break;
                }
                map.Set("." + kv.Key, property);
            }
            return map;
        }

        private static YMap Simple(YScalar value, string dataType)
        {
            var map = Map(("ObjectType", "HmiFaceplateSimpleProperty"));
            map.Set("Value", value);
            map.Set("DataType", new YScalar(dataType));
            return map;
        }

        // ---- dynamizations ----

        private YMap Dynamics(JsonObject json, JsonObject owner, string ownerName, string path)
        {
            var map = new YMap();
            foreach (var kv in json)
            {
                var dynamization = kv.Value as JsonObject ?? new JsonObject { [ScreenJson.TypeKey] = "Tag", ["Tag"] = kv.Value?.ToString() };
                switch (dynamization[ScreenJson.TypeKey]?.ToString())
                {
                    case "Tag":
                        var converter = AddConverter(dynamization, kv.Key, owner);
                        map.Set(kv.Key, Map(
                            ("ObjectType", "HmiTagDynamic"), ("Tag", dynamization["Tag"]?.ToString() ?? ""),
                            ("Indirect", IsTrue(dynamization["UseIndirectAddressing"]) ? "True" : "False"),
                            ("Direction", IsTrue(dynamization["ReadOnly"]) ? "toTag" : "biDirectional"),
                            ("ValueConverter", converter), ("Property", kv.Key)));
                        break;
                    case "Script":
                        map.Set(kv.Key, ScriptDynamic(dynamization, $"{ownerName}_{kv.Key}_Trigger", kv.Key, $"{path}.{kv.Key}"));
                        break;
                    case "ResourceList":
                        map.Set(kv.Key, Map(("ObjectType", "HmiResourceListDynamic"), ("ResourceList", "@Default." + dynamization["ResourceList"]),
                            ("Tag", dynamization["Tag"]?.ToString() ?? ""), ("Property", kv.Key)));
                        break;
                    case "Flashing":
                        var flashing = Map(("ObjectType", "HmiFlashingDynamic"));
                        Typed(flashing, "Value", dynamization["Color"]);
                        Typed(flashing, "AlternateValue", dynamization["AlternateColor"]);
                        foreach (var key in new[] { "FlashingCondition", "FlashingRate" })
                            if (dynamization[key] is { } setting) flashing.Set(key, new YScalar(setting.ToString()));
                        flashing.Set("Property", new YScalar(kv.Key));
                        map.Set(kv.Key, flashing);
                        break;
                    case var type:
                        Note($"{path}.{kv.Key}", $"a dynamization of type {type}");
                        break;
                }
            }
            return map;
        }

        private string AddConverter(JsonObject dynamization, string property, JsonObject owner)
        {
            var name = _converters.Count == 0 ? "ValueConverter" : $"ValueConverter_{_converters.Count}";
            _converters.Add((name, dynamization["ValueConverter"] as JsonObject, property, owner[property]));
            return name;
        }

        private YMap ScriptDynamic(JsonObject dynamization, string function, string property, string path)
        {
            var trigger = dynamization["Trigger"] as JsonObject;
            var type = trigger?["Type"]?.ToString();
            var cycle = type switch { null or "None" or "Disabled" or "Tags" or "AutomaticTags" => null, "CustomCycle" => trigger!["CustomDuration"]?.ToString(), _ => type };
            var map = Map(("ObjectType", "HmiScriptDynamic"), ("Script", Function(TriggerModule, function, cycle != null ? "item" : "item, triggerDataSet", dynamization)));
            if (type == "AutomaticTags") map.Set("TagTriggerMode", new YScalar("Automatic"));
            map.Set("Property", new YScalar(property));

            var triggers = new YMap();
            if (cycle != null)
                triggers.Set("Trigger_0", Map(("ObjectType", "HmiCyclicTrigger"), ("Cycle", cycle), ("TriggerType", "Cyclic")));
            if (type == "Tags")
            {
                var tags = trigger!["Tags"] is JsonArray list ? list.Select(t => t?.ToString() ?? "") : new[] { trigger["Tags"]?.ToString() ?? "" };
                foreach (var tag in tags.Where(t => t.Length > 0))
                    triggers.Set($"Trigger_{triggers.Entries.Count}", Map(("ObjectType", "HmiTagTrigger"), ("Tag", tag), ("TriggerType", "Tag")));
            }
            if (triggers.Entries.Count > 0) map.Set("Triggers", triggers);
            return map;
        }

        private static bool IsTrue(JsonNode? value) => value?.GetValueKind() == JsonValueKind.True;

        private YMap Converter(string path, JsonObject? converter, string property, JsonNode? def)
        {
            var table = converter?["MappingTable"] as JsonObject;
            var entries = table?["Entries"] as JsonArray;
            var condition = table?["ConditionType"]?.ToString();
            var map = Map(("ObjectType", "HmiValueConverter"), ("ConditionType", condition switch { null or "None" => "Undefined", "Singlebit" => "SingleBit", _ => condition }));
            // A formula that isn't selected is a leftover that TIA Portal doesn't export either.
            if (IsTrue(converter?["IsFormulaSelected"])) Note(path, "the formula of a tag dynamization");
            if (def is JsonObject text && text[TextKey] is JsonObject texts) map.Set("Default AS Ref", Text(texts));
            else if (def is JsonValue) map.Set($"Default AS {(def.GetValueKind() == JsonValueKind.Number ? "String" : DataType(def))}", Leaf(property, def) ?? new YScalar(""));
            if (entries == null) return map;

            var result = new YMap();
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var type = entry[ScreenJson.TypeKey]?.ToString();
                // The table keeps the entries of a condition type it had before; those aren't in use.
                if ((type == "MappingTableEntryRange" && condition is "Singlebit" or "Bitmask") || (type == "MappingTableEntryBitmask" && condition == "Range")) continue;
                YMap e;
                if (type == "MappingTableEntryRange")
                {
                    e = Map(("ObjectType", "HmiRangeValueConverterEntry"), ("RangeType", entry["RangeType"]?.ToString() ?? "Range"));
                    Typed(e, "From", entry["From"] ?? JsonValue.Create(0));
                    Typed(e, "To", entry["To"] ?? JsonValue.Create(0));
                }
                else if (type == "MappingTableEntryBitmask" && entry["BitDynamizationType"]?.ToString() == "SingleBit")
                {
                    e = Map(("ObjectType", "HmiBitValueConverterEntry"), ("ConditionPattern", "b" + entry["Condition"]));
                }
                else
                {
                    Note(path, $"a {type} condition of the dynamization of {property}");
                    continue;
                }
                Typed(e, "Value", entry["Value"]);
                if (IsColor(entry["Value"]))
                {
                    e.Set("Flashing", new YScalar(IsTrue(entry["Flashing"]) ? "True" : "False", ' '));
                    Typed(e, "AlternateValue", entry["AlternateValue"]);
                    e.Set("Rate", new YScalar(entry["FlashingRate"]?.ToString() ?? "Medium"));
                }
                result.Set($"Entry_{result.Entries.Count}", e);
            }
            if (result.Entries.Count > 0) map.Set("Entries", result);
            return map;
        }

        private void Typed(YMap map, string key, JsonNode? value)
        {
            if (value is JsonObject o && o[TextKey] is JsonObject texts) map.Set(key + " AS Ref", Text(texts));
            else if (value is JsonValue) map.Set($"{key} AS {DataType(value)}", Leaf(key, value)!);
        }

        // ---- scripts ----

        private YMap Events(JsonObject? events, JsonObject? propertyEvents, string owner, string path)
        {
            var map = new YMap();
            foreach (var kv in events ?? new JsonObject())
            {
                var script = kv.Value as JsonObject ?? new JsonObject { ["ScriptCode"] = kv.Value?.ToString() };
                var function = Function(EventModule, $"{owner}_On{kv.Key}", EventParameters(kv.Key), script);
                var handler = Map(("ObjectType", "HmiScriptEventHandler"), ("EventName", kv.Key), ("Type", "Script"), ("Script", function));
                if (IsFunctionList(script)) handler.Set("ESOrigin", new YScalar("FunctionList"));
                map.Set($"EventHandler_{map.Entries.Count}", handler);
            }
            foreach (var kv in propertyEvents ?? new JsonObject())
            {
                var parts = kv.Key.Split(':');
                if (parts.Length > 1 && parts[1] != "Change") { Note($"{path}.{parts[0]}", $"a script on its {parts[1]}"); continue; }
                var script = kv.Value as JsonObject ?? new JsonObject { ["ScriptCode"] = kv.Value?.ToString() };
                map.Set($"EventHandler_{map.Entries.Count}", Map(("ObjectType", "HmiScriptEventHandler"), ("EventName", "PropertyChange"), ("Property", parts[0]), ("Type", "Script"),
                    ("Script", Function(EventModule, $"{owner}_{parts[0]}_OnPropertyChanged", "item, value", script))));
            }
            return map;
        }

        private static string EventParameters(string eventName) => eventName switch
        {
            "Down" or "Up" or "Tapped" or "ContextTapped" => "item, x, y, modifiers, trigger",
            "KeyDown" or "KeyUp" => "item, keyCode, modifiers",
            "CommandFired" => "item, commandId, custom",
            "GestureDetected" => "item, gesture",
            "StateChanged" => "item, isAlternate",
            _ => "item",
        };

        internal const string FunctionListModule = "// [FunctionListModule]";

        // A list of system functions, edited in TIA Portal as such, rather than a script.
        private static bool IsFunctionList(JsonObject script) =>
            IsTrue(script["Async"]) && script["GlobalDefinitionAreaScriptCode"]?.ToString().Trim() is null or FunctionListModule;

        private string Function(string module, string name, string parameters, JsonObject script)
        {
            _hasScripts = true;
            var identifier = Identifier(name);
            for (var i = 1; !_functionNames.Add(module + "." + identifier); i++) identifier = $"{Identifier(name)}_{i}";

            var code = (script["ScriptCode"]?.ToString() ?? "").Replace("\r\n", "\n");
            if (!code.StartsWith("\n")) code = "\n" + code;
            if (!code.EndsWith("\n")) code += "\n";
            var sb = _functions[module];
            if (IsFunctionList(script))
                sb.Append("\n/**\n * @functionList: *autogenerated* indicates the function is handled as list of functions\n*/\n");
            sb.Append("export ").Append(IsTrue(script["Async"]) ? "async " : "").Append("function ").Append(identifier).Append('(').Append(parameters).Append(") {").Append(code).Append("}\n");

            var global = (script["GlobalDefinitionAreaScriptCode"]?.ToString() ?? "").Replace("\r\n", "\n");
            if (global.IndexOf(EndOfGlobals, StringComparison.Ordinal) is var end and >= 0) global = global.Substring(0, end);
            global = global.Trim('\n');
            if (global.Trim().Length > 0 && global.Trim() != FunctionListModule && global.Trim() != Placeholder(module) && !_globals[module].Contains(global)) _globals[module].Add(global);
            return $"{module}.{identifier}";
        }

        internal static string Placeholder(string module) =>
            module == TriggerModule ? "//Insert definitions for script dynamizations here" : "//Insert definitions for events here";

        // Separates the global definitions, which are shared by the scripts of a screen, from the functions.
        internal const string EndOfGlobals = "/*<auto-generated>\n***End of Global definition area***";

        private string Script(string module)
        {
            var sb = new StringBuilder();
            sb.Append(_globals[module].Count == 0 ? Placeholder(module) : string.Join("\n", _globals[module])).Append("\n\n")
                .Append(EndOfGlobals).Append("\nChanges to this comment may cause incorrect behavior during document based import.\n</auto-generated>*/\n")
                .Append(_functions[module]);
            var name = ScriptFile(module);
            return ScreenDocuments.Normalize(name, sb.ToString().Replace("\n", NewLine));
        }

        // ---- libraries ----

        private string Library(string root, string name, string type, string kind, string entryType, string valueKey, IReadOnlyList<IReadOnlyList<string>> values)
        {
            var library = Map(("ObjectType", type), ("Type", kind));
            library.Set("Languages", Sequence(_languages));
            library.Set("DefaultLanguage", new YScalar(_defaultLanguage));
            var entries = new YMap();
            for (var i = 0; i < values.Count; i++)
            {
                var entry = Map(("ObjectType", entryType));
                entry.Set(valueKey, Sequence(values[i]));
                entries.Set($"{kind}_{i + 1}", entry);
            }
            library.Set("Entries", entries);
            return Emit(Map(root, Map(name, library)));
        }

        // ---- YAML ----

        private static string Emit(YMap root) => SimpleYaml.Emit(new SimpleYaml.Document(Header, root, NewLine)) + NewLine;

        private static YMap Map(params (string Key, string Value)[] entries)
        {
            var map = new YMap();
            foreach (var (key, value) in entries) map.Set(key, value is "True" or "False" ? new YScalar(value, ' ') : new YScalar(value));
            return map;
        }

        private static YMap Map(string key, YNode value)
        {
            var map = new YMap();
            map.Set(key, value);
            return map;
        }

        private static YSeq Sequence(IEnumerable<string> values)
        {
            var seq = new YSeq();
            foreach (var v in values)
            {
                var value = v.Replace("\r\n", "\n");
                seq.Items.Add(value.Contains('\n') && value.Trim('\n').Length > 0 && !value.Any(c => c < ' ' && c != '\n') ? new YScalar(value, '|') : new YScalar(value));
            }
            return seq;
        }
    }
}
