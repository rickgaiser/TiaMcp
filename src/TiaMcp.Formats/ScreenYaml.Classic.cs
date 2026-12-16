using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace TiaMcp.Formats;

/// <summary>
/// Classic WinCC (Comfort/Advanced) screens, screen templates and pop-up screens in the style of
/// the Unified screen files: a '.screen.hmi.yml' with a text and a font library next to it. TIA
/// Portal has no such format for classic, so this is a notation of its Openness XML, with
/// classic's own object, property and collection names:
/// - an object is named after its Name/ObjectName; one without a name is 'Entry_0', 'Entry_1', ...
/// - ObjectType is left out where the collection already says it;
/// - a link to another object is 'Tag: Pump.run', or 'X AS Link: ...' for a property that isn't
///   always a link; a link to an object of the screen itself is 'X AS Ref: '@Screen/...'';
/// - what follows from other values is left out: the position and size of a line, polyline or
///   polygon (from its points), the radius of a circle or ellipse (from its size);
/// - the parameters of a function in a function list are written as 'Name AS Type: value'.
/// What has no notation makes <see cref="FromXml"/> fail, so a conversion never loses anything:
/// the XML stays available as the raw format.
/// </summary>
public static partial class ScreenYaml
{
    private const string EngineeringKey = "Engineering";
    private const string ClassicTypeKey = "ObjectType";
    private const string As = " AS ";
    private const string SelfRef = "@Screen";
    private const string OpenLink = "@OpenLink";
    private const string FontType = "Hmi.Globalization.MultiLingualFont";
    private const string FontItemType = "Hmi.Globalization.FontItem";
    private const string TextType = "MultilingualText";
    private const string TextItemType = "MultilingualTextItem";
    private const string ParameterType = "Hmi.Event.FunctionListEntryParameter";

    private static readonly HashSet<string> ClassicScreenTypes = new(StringComparer.Ordinal)
    {
        "Hmi.Screen.Screen", "Hmi.Screen.ScreenTemplate", "Hmi.Screen.ScreenPopup",
    };

    // The type of the objects in a collection that only holds one.
    private static readonly Dictionary<string, string> ElementTypes = new(StringComparer.Ordinal)
    {
        ["Layers"] = "Hmi.Screen.ScreenLayer",
        ["SoftKeys"] = "Hmi.Screen.SoftKey",
        ["Properties"] = "Hmi.Screen.Property",
        ["Interface"] = "Hmi.Screen.InterfacePropertySimple",
        ["Events"] = "Hmi.Event.Event",
        ["EventHandler"] = "Hmi.Event.FunctionListEventHandler",
        ["FunctionListEntries"] = "Hmi.Event.FunctionListEntry",
        ["Parameters"] = ParameterType,
        ["RangeValues"] = "Hmi.Dynamic.Range",
        ["SingleBitPropertyValues"] = "Hmi.Dynamic.SingleBitPropertyValue",
        ["Dynamic"] = "Hmi.Dynamic.TagConnectionDynamic",
        ["RangeTag"] = "Hmi.Dynamic.TagElementTrigger",
        ["SingleBitTag"] = "Hmi.Dynamic.TagElementTrigger",
        ["VisibilityTag"] = "Hmi.Dynamic.TagElementTrigger",
        ["ObjectEnablingTag"] = "Hmi.Dynamic.TagElementTrigger",
    };

    // Not a collection, but one object.
    private static readonly HashSet<string> SingleObjects = new(StringComparer.Ordinal)
    {
        "EventHandler", "Dynamic", "RangeTag", "SingleBitTag", "VisibilityTag", "ObjectEnablingTag",
    };

    private static readonly HashSet<string> LinkNames = new(StringComparer.Ordinal)
    {
        "Tag", "Template", "Picture", "PictureOn", "PictureOff", "PictureList", "TextList", "Authorization", "StyleItem",
    };

    // Texts with a layout (<body><p>..</p></body>); the others are plain.
    private static readonly HashSet<string> FormattedTexts = new(StringComparer.Ordinal) { "Text", "TextOn", "TextOff" };

    // The attribute an object is named by.
    private static string NameAttribute(string type) =>
        type.StartsWith("Hmi.Screen.", StringComparison.Ordinal) && !ClassicScreenTypes.Contains(type)
        && type is not ("Hmi.Screen.ScreenLayer" or "Hmi.Screen.Property" or "Hmi.Screen.InterfacePropertySimple") ? "ObjectName" : "Name";

    private static readonly Regex UnnamedKey = new(@"^(?:Entry|Layer)_\d+$");
    private static readonly Regex LibraryReference = new(@"^(?:TextLibrary\.Text|FontLibrary\.Font)_\d+$");
    private static readonly Regex Rgb = new(@"^(\d{1,3}), (\d{1,3}), (\d{1,3})$");

    /// <summary>
    /// The files of a classic screen, template or pop-up from its Openness XML. FormatException:
    /// it holds something that has no notation.
    /// </summary>
    public static Result FromXml(string xml, string stem)
    {
        var root = ParseXml(xml);
        const string Refusal = " can't be written as YAML; read it as xml instead";
        List<(string, string)> files;
        try { files = new ClassicWriter(stem).Write(root); }
        catch (FormatException ex) { throw new FormatException(ex.Message + Refusal, ex); }
        string? difference;
        try { difference = Difference(WithDependentValues(root), ParseXml(ToXml(files))); }
        catch (FormatException ex) { throw new FormatException(ex.Message + Refusal, ex); }
        if (difference != null) throw new FormatException(difference + Refusal);
        return new Result(files, Array.Empty<string>());
    }

    /// <summary>The Openness XML of the screen in these files. FormatException: what is wrong in them.</summary>
    public static string ToXml(IReadOnlyCollection<(string Name, string Content)> files) =>
        // Not indented: that would put white space into texts that start with a line break.
        new ClassicReader(files).Read().ToString(SaveOptions.DisableFormatting);

    private static XElement ParseXml(string xml)
    {
        try
        {
            return XDocument.Parse(xml, LoadOptions.PreserveWhitespace).Root!;
        }
        catch (XmlException ex) { throw new FormatException($"the screen XML can't be parsed: {ex.Message}", ex); }
    }

    /// <summary>
    /// The first place where two screen exports differ in content (an ID or indentation isn't), or null.
    /// </summary>
    public static string? ClassicDifference(string xml, string other) => Difference(ParseXml(xml), ParseXml(other));

    private static string? Difference(XElement a, XElement b)
    {
        var (left, right) = (Describe(a).ToList(), Describe(b).ToList());
        for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
        {
            if (i < left.Count && i < right.Count && left[i] == right[i]) continue;
            return i < left.Count ? $"'{left[i].Path}' ({left[i].Value})" : $"'{right[i].Path}' ({right[i].Value})";
        }
        return null;
    }

    private static IEnumerable<(string Path, string Value)> Describe(XElement root)
    {
        var paths = root.DescendantsAndSelf().Where(e => e.Attribute("ID") != null).GroupBy(e => e.Attribute("ID")!.Value).ToDictionary(g => "#" + g.Key, g => Position(g.First()));
        // The order of an object's attributes means nothing.
        static IEnumerable<XElement> Walk(XElement e) => new[] { e }.Concat((e.Name.LocalName == "AttributeList" ? e.Elements().OrderBy(a => a.Name.LocalName, StringComparer.Ordinal) : e.Elements()).SelectMany(Walk));
        foreach (var element in Walk(root))
        {
            if (element.Ancestors("Text").Any() || element.Name.LocalName == "DocumentInfo" || element.Ancestors("DocumentInfo").Any()) continue;
            var attributes = element.Attributes().Where(a => a.Name.LocalName != "ID").OrderBy(a => a.Name.LocalName, StringComparer.Ordinal)
                .Select(a => $"{a.Name.LocalName}={(a.Name.LocalName == "TargetID" && paths.TryGetValue(a.Value, out var target) ? target : a.Value)}");
            var value = element.Name.LocalName == "Text" ? TextOf(element).Text : element.HasElements ? "" : element.Value;
            yield return (Position(element), $"{string.Join(" ", attributes)} {value}".Trim());
        }
    }

    private static string Position(XElement element) =>
        string.Join("/", element.AncestorsAndSelf().Reverse().Skip(1).Select(e =>
        {
            var name = e.Element("AttributeList") is { } list ? (list.Element("ObjectName") ?? list.Element("Name") ?? list.Element("Culture"))?.Value : null;
            return name == null ? e.Name.LocalName : $"{e.Name.LocalName} '{name}'";
        }));

    // A text as it is in the library, and whether it has a layout. One with more layout than line
    // breaks is kept as the XML itself.
    private static (string Text, bool Formatted) TextOf(XElement text)
    {
        if (!text.HasElements) return (text.Value, false);
        var body = text.Elements().Count() == 1 ? text.Element("body") : null;
        var paragraph = body?.Elements().Count() == 1 ? body.Element("p") : null;
        if (paragraph != null && !body!.HasAttributes && !paragraph.HasAttributes
            && paragraph.Nodes().All(n => n is XText || n is XElement { Name.LocalName: "br", HasAttributes: false, IsEmpty: true }))
        {
            var first = paragraph.FirstNode;
            // Indentation of an XML that was formatted.
            var skip = first is XText t && first.NextNode is XElement && t.Value.Contains('\n') && t.Value.Trim().Length == 0 ? first : null;
            var lines = string.Concat(paragraph.Nodes().Where(n => n != skip).Select(n => n is XText x ? x.Value : "\n"));
            if (!paragraph.Nodes().OfType<XText>().Any(x => x != skip && x.Value.Contains('\n')) && !lines.StartsWith("<body", StringComparison.Ordinal)) return (lines, true);
        }
        return (string.Concat(text.Elements().Select(e => e.ToString(SaveOptions.DisableFormatting))), true);
    }

    private static XElement TextElement(string text, bool formatted, string path)
    {
        if (!formatted) return text.Length == 0 ? new XElement("Text") : new XElement("Text", text);
        if (text.StartsWith("<body", StringComparison.Ordinal))
        {
            try { return XElement.Parse("<Text>" + text + "</Text>", LoadOptions.PreserveWhitespace); }
            catch (XmlException ex) { throw new FormatException($"'{path}': a text that starts with '<body' must be valid XML ({ex.Message})", ex); }
        }
        var paragraph = new XElement("p");
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) paragraph.Add(new XElement("br"));
            if (lines[i].Length > 0) paragraph.Add(new XText(lines[i]));
        }
        return new XElement("Text", new XElement("body", paragraph));
    }

    // A list of points is XML in a text: '<BOM><Item>10, 20</Item><Item>30, 20</Item>'.
    private const char Bom = (char)0xFEFF;
    private static readonly Regex PointList = new(@"^\uFEFF(?:<Item>(-?\d+), (-?\d+)</Item>)+$");
    private static readonly Regex Point = new(@"^(-?\d+) *, *(-?\d+)$");

    // The values of an object that follow from others: Left, Top, Width and Height of one drawn by
    // its points, the radius of a circle or ellipse. TIA Portal V21 refuses an import in which
    // these don't agree, and terminates itself shortly after (HmiNonRecoverableException).
    private static Dictionary<string, int> DependentValues(string type, IReadOnlyCollection<XElement> attributes)
    {
        int? Number(string name) => int.TryParse(attributes.FirstOrDefault(a => a.Name.LocalName == name)?.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
        List<int> xs, ys;
        if (attributes.FirstOrDefault(a => a.Name.LocalName == "Points") is { } points && PointList.Match(points.Value) is { Success: true } m)
        {
            xs = m.Groups[1].Captures.Cast<Capture>().Select(c => int.Parse(c.Value, CultureInfo.InvariantCulture)).ToList();
            ys = m.Groups[2].Captures.Cast<Capture>().Select(c => int.Parse(c.Value, CultureInfo.InvariantCulture)).ToList();
        }
        else if (Number("StartLeft") is { } x1 && Number("EndLeft") is { } x2 && Number("StartTop") is { } y1 && Number("EndTop") is { } y2)
        {
            xs = new List<int> { x1, x2 };
            ys = new List<int> { y1, y2 };
        }
        else if (type is "Hmi.Screen.Circle" or "Hmi.Screen.Ellipse" && Number("Width") is { } width && Number("Height") is { } height)
        {
            return type == "Hmi.Screen.Circle" ? new Dictionary<string, int> { ["Radius"] = Math.Min(width, height) / 2 }
                : new Dictionary<string, int> { ["RadiusWidth"] = width / 2, ["RadiusHeight"] = height / 2 };
        }
        else return new Dictionary<string, int>();
        return new Dictionary<string, int> { ["Left"] = xs.Min(), ["Top"] = ys.Min(), ["Width"] = xs.Max() - xs.Min(), ["Height"] = ys.Max() - ys.Min() };
    }

    private static string? DependentProblem(string type, IReadOnlyCollection<XElement> attributes)
    {
        foreach (var dependent in DependentValues(type, attributes))
        {
            var given = attributes.FirstOrDefault(a => a.Name.LocalName == dependent.Key)?.Value;
            if (given == null || given == dependent.Value.ToString(CultureInfo.InvariantCulture)) continue;
            return dependent.Key.StartsWith("Radius", StringComparison.Ordinal)
                ? $"{dependent.Key} is {given}, but by its Width and Height it is {dependent.Value}"
                : $"{dependent.Key} is {given}, but by its points it is {dependent.Value}: move or resize it by its points";
        }
        return null;
    }

    /// <summary>
    /// The first object in a classic screen's XML with values that contradict each other in a way
    /// that makes TIA Portal terminate itself, or null.
    /// </summary>
    public static string? FindContradiction(string xml)
    {
        foreach (var list in ParseXml(xml).Descendants("AttributeList"))
            if (DependentProblem(list.Parent!.Name.LocalName, list.Elements().ToList()) is { } problem) return $"'{list.Element("ObjectName")?.Value}': {problem}";
        return null;
    }

    /// <summary>
    /// The numbers missing from the tab order in a classic screen's XML. TIA Portal numbers it
    /// without gaps, so a missing number is an object that the Openness export leaves out (it does
    /// that silently, e.g. with a trend view), and that an import of this XML would delete. Not
    /// every such object is in the tab order, and the last one leaves no gap: none missing doesn't
    /// prove the export is complete. An export without default values also lacks the number 1.
    /// </summary>
    public static IReadOnlyList<int> MissingTabNumbers(string xml)
    {
        var used = new HashSet<int>(ParseXml(xml).Descendants("TabIndex")
            .Select(t => int.TryParse(t.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0).Where(n => n > 0));
        return used.Count == 0 ? Array.Empty<int>() : Enumerable.Range(1, used.Max()).Where(n => !used.Contains(n)).ToList();
    }

    // An export without default values can lack some of the dependent values.
    private static XElement WithDependentValues(XElement root)
    {
        var copy = new XElement(root);
        foreach (var list in copy.Descendants("AttributeList").ToList())
            foreach (var bound in DependentValues(list.Parent!.Name.LocalName, list.Elements().ToList()))
                if (list.Element(bound.Key) == null) list.Add(new XElement(bound.Key, bound.Value.ToString(CultureInfo.InvariantCulture)));
        return copy;
    }

    private static bool IsColorName(string property) => property.Contains("Color");

    private sealed class ClassicWriter
    {
        private readonly string _stem;
        private readonly List<(IReadOnlyList<string> Values, bool? Formatted)> _texts = new();
        private readonly List<(IReadOnlyList<string> Values, bool? Formatted)> _fonts = new();
        private IReadOnlyList<string>? _textLanguages;
        private IReadOnlyList<string>? _fontLanguages;
        private readonly Dictionary<XElement, string> _paths = new();
        private readonly List<(YMap Map, string Key, string TargetId)> _references = new();

        public ClassicWriter(string stem) => _stem = stem;

        public List<(string, string)> Write(XElement document)
        {
            var screen = document.Elements().FirstOrDefault(e => ClassicScreenTypes.Contains(e.Name.LocalName))
                ?? throw new FormatException("something else than a classic WinCC screen, screen template or pop-up screen");
            var name = screen.Element("AttributeList")?.Element("Name")?.Value ?? throw new FormatException("a screen without a name");

            _paths[screen] = SelfRef;
            var map = new YMap();
            Add(map, ClassicTypeKey, new YScalar(screen.Name.LocalName));
            Fill(map, screen, SelfRef, nameInKey: true);
            foreach (var (target, key, id) in _references)
            {
                var path = _paths.FirstOrDefault(p => p.Key.Attribute("ID")?.Value == id).Value ?? throw new FormatException($"a reference to an unknown object ({id})");
                target.Set(key, new YScalar(path));
            }

            var root = new YMap();
            if (document.Element("Engineering")?.Attribute("version")?.Value is { } version) Add(root, EngineeringKey, new YScalar(version));
            var screens = new YMap();
            Add(screens, name, map);
            Add(root, "Screens", screens);

            var files = new List<(string, string)> { (_stem + ScreenDocuments.MainSuffix, Emit(root)) };
            if (_textLanguages != null) files.Add((_stem + ".screen.TextLibrary.hmi.yml", Library("TextLibraries", "TextLibrary", "Text", "Text", _textLanguages!, _texts)));
            if (_fontLanguages != null) files.Add((_stem + ".screen.FontLibrary.hmi.yml", Library("FontDescLibraries", "FontLibrary", "Font", "FontDescription", _fontLanguages!, _fonts)));
            return files;
        }

        private void Fill(YMap map, XElement element, string path, bool nameInKey)
        {
            var type = element.Name.LocalName;
            foreach (var part in element.Elements())
                if (part.Name.LocalName is not ("AttributeList" or "LinkList" or "ObjectList")) throw new FormatException($"'{path}/{part.Name.LocalName}'");

            var dependent = DependentValues(type, element.Element("AttributeList")?.Elements().ToList() ?? new List<XElement>());
            foreach (var attribute in element.Element("AttributeList")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                if (nameInKey && attribute.Name.LocalName == NameAttribute(type)) continue;
                if (dependent.ContainsKey(attribute.Name.LocalName)) continue;
                if (attribute.Name.LocalName == "Points" && PointList.Match(attribute.Value) is { Success: true } points)
                {
                    var list = new YSeq();
                    for (var i = 0; i < points.Groups[1].Captures.Count; i++) list.Items.Add(new YScalar($"{points.Groups[1].Captures[i].Value}, {points.Groups[2].Captures[i].Value}"));
                    Add(map, "Points", list);
                    continue;
                }
                var (key, value) = Attribute(attribute, path);
                Add(map, key, value);
            }
            foreach (var link in element.Element("LinkList")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                var name = link.Name.LocalName;
                Link(map, LinkNames.Contains(name) ? name : name + As + "Link", name + As + "Ref", link, path);
            }
            foreach (var collection in (element.Element("ObjectList")?.Elements() ?? Enumerable.Empty<XElement>()).GroupBy(e => e.Attribute("CompositionName")?.Value ?? ""))
                Collection(map, collection.Key, collection.ToList(), path);
        }

        private static (string Key, YScalar Value) Attribute(XElement attribute, string path)
        {
            var name = attribute.Name.LocalName;
            if (attribute.HasElements || attribute.Attributes().Any(a => a.Name.LocalName != "Type")) throw new FormatException($"'{path}/{name}'");
            return (name + TypeSuffix(attribute) + (attribute.Attribute("Type") == null && LinkNames.Contains(name) ? As + "Attribute" : ""), Value(name, attribute.Value));
        }

        private static string TypeSuffix(XElement value) => value.Attribute("Type")?.Value switch
        {
            null => "",
            var t when t.StartsWith("System.", StringComparison.Ordinal) => As + t.Substring(7),
            var t => As + t,
        };

        private static YScalar Value(string name, string value)
        {
            if (value is "true" or "false") return new YScalar(value == "true" ? "True" : "False", ' ');
            if (IsColorName(name) && Rgb.Match(value) is { Success: true } m)
                return new YScalar(FormatColor($"#FF{Part(1):X2}{Part(2):X2}{Part(3):X2}"));
            return LibraryReference.IsMatch(value) ? new YScalar(value, '\'') : new YScalar(value);

            int Part(int group) => Math.Min(255, int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture));
        }

        private void Link(YMap map, string linkKey, string refKey, XElement link, string path)
        {
            var target = link.Attribute("TargetID")?.Value ?? "";
            if (target == OpenLink && link.Elements().Count() == 1 && link.Element("Name") is { } name)
            {
                Add(map, linkKey, new YScalar(name.Value));
            }
            else if (target.StartsWith("#", StringComparison.Ordinal) && !link.HasElements)
            {
                Add(map, refKey, new YScalar(""));
                _references.Add((map, refKey, target.Substring(1)));
            }
            else throw new FormatException($"'{path}/{link.Name.LocalName}'");
        }

        private void Collection(YMap map, string name, List<XElement> elements, string path)
        {
            var type = elements[0].Name.LocalName;
            if (type is TextType or FontType)
            {
                if (elements.Count != 1) throw new FormatException($"'{path}/{name}'");
                Add(map, name, type == TextType ? Text(elements[0], name, path) : Font(elements[0], name, path));
                return;
            }
            if (SingleObjects.Contains(name))
            {
                if (elements.Count != 1) throw new FormatException($"'{path}/{name}' with more than one object");
                Add(map, name, Object(elements[0], name, $"{path}/{name}", nameInKey: false));
                return;
            }

            var result = new YMap();
            var used = new HashSet<string>(elements.Select(NameOf).OfType<string>(), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var element in elements)
            {
                var objectName = NameOf(element);
                // The name is the key, unless that would be unclear; then it is a property.
                var named = !string.IsNullOrEmpty(objectName) && !UnnamedKey.IsMatch(objectName) && seen.Add(objectName!);
                if (named && element.Name.LocalName == ParameterType && Parameter(result, element, objectName!, $"{path}/{name}")) continue;
                string key;
                if (named) key = objectName!;
                else do key = $"{(name == "Layers" ? "Layer" : "Entry")}_{index++}"; while (used.Contains(key));
                Add(result, key, Object(element, name, $"{path}/{name}/{key}", named));
            }
            Add(map, name, result);
        }

        private static string? NameOf(XElement element) => element.Element("AttributeList")?.Element(NameAttribute(element.Name.LocalName))?.Value;

        // 'Value AS Double: 10' as one line; false for a parameter that is more or less than that.
        private bool Parameter(YMap map, XElement element, string name, string path)
        {
            if (element.Element("ObjectList") != null) return false;
            var values = element.Element("AttributeList")!.Elements().Where(e => e.Name.LocalName != "Name").ToList();
            var links = element.Element("LinkList")?.Elements().ToList() ?? new List<XElement>();
            if (values.Count + links.Count != 1 || values.Concat(links).Single().Name.LocalName != "Value" || name.Contains(As)) return false;
            if (links.Count == 1) Link(map, name + As + "Link", name + As + "Ref", links[0], $"{path}/{name}");
            else
            {
                if (values[0].Attribute("Type") == null || values[0].HasElements || values[0].Attributes().Count() != 1) return false;
                Add(map, name + TypeSuffix(values[0]), Value("", values[0].Value));
            }
            return true;
        }

        private YMap Object(XElement element, string collection, string path, bool nameInKey)
        {
            _paths[element] = path;
            var map = new YMap();
            var type = element.Name.LocalName;
            if (!ElementTypes.TryGetValue(collection, out var usual) || usual != type) Add(map, ClassicTypeKey, new YScalar(type));
            Fill(map, element, path, nameInKey);
            map.Flow = map.Entries.Count == 0;
            return map;
        }

        // ---- libraries ----

        private YScalar Text(XElement text, string name, string path)
        {
            var items = Items(text, TextItemType, $"{path}/{name}");
            _textLanguages = Languages(_textLanguages, items, $"{path}/{name}");
            var texts = items.Select(i => TextOf(i.Element("Text") ?? new XElement("Text"))).ToList();
            var usual = FormattedTexts.Contains(name);
            // A text that is empty in every language needs no entry in the library.
            if (texts.All(t => t.Text.Length == 0 && t.Formatted == usual)) return new YScalar("", '\'');
            var formatted = texts.Select(t => t.Formatted).Distinct().ToList();
            if (formatted.Count > 1) throw new FormatException($"'{path}/{name}' with a layout in only some of its languages");
            _texts.Add((texts.Select(t => t.Text).ToList(), formatted[0] == usual ? null : formatted[0]));
            return new YScalar($"TextLibrary.Text_{_texts.Count}", ' ');
        }

        private YScalar Font(XElement font, string name, string path)
        {
            var items = Items(font, FontItemType, $"{path}/{name}");
            _fontLanguages = Languages(_fontLanguages, items, $"{path}/{name}");
            var values = items.Select(i =>
            {
                if (i.Elements().Any(e => e.HasElements || e.Name.LocalName is not ("Culture" or "FontFamily" or "FontSize" or "FontStyle"))) throw new FormatException($"'{path}/{name}'");
                return string.Join(";", i.Element("FontFamily")?.Value, i.Element("FontSize")?.Value, i.Element("FontStyle")?.Value);
            }).ToList();
            var index = _fonts.FindIndex(f => f.Values.SequenceEqual(values));
            if (index < 0) { index = _fonts.Count; _fonts.Add((values, null)); }
            return new YScalar($"FontLibrary.Font_{index + 1}", ' ');
        }

        private static List<XElement> Items(XElement element, string type, string path)
        {
            var items = element.Element("ObjectList")?.Elements().ToList() ?? new List<XElement>();
            if (items.Any(i => i.Name.LocalName != type || i.Element("AttributeList")?.Element("Culture") == null)) throw new FormatException($"'{path}'");
            return items.Select(i => i.Element("AttributeList")!).ToList();
        }

        private static IReadOnlyList<string> Languages(IReadOnlyList<string>? known, List<XElement> items, string path)
        {
            var languages = items.Select(i => i.Element("Culture")!.Value).ToList();
            if (known != null && !known.SequenceEqual(languages)) throw new FormatException($"'{path}', which has other languages than the rest of the screen,");
            return languages;
        }

        private static string Library(string root, string name, string kind, string valueKey, IReadOnlyList<string> languages, IReadOnlyList<(IReadOnlyList<string> Values, bool? Formatted)> values)
        {
            var library = new YMap();
            Add(library, ClassicTypeKey, new YScalar($"Classic{name}"));
            Add(library, "Languages", Sequence(languages));
            var entries = new YMap();
            for (var i = 0; i < values.Count; i++)
            {
                var entry = new YMap();
                if (values[i].Formatted is { } formatted) Add(entry, "Formatted", new YScalar(formatted ? "True" : "False", ' '));
                Add(entry, valueKey, Sequence(values[i].Values));
                Add(entries, $"{kind}_{i + 1}", entry);
            }
            if (values.Count > 0) Add(library, "Entries", entries);
            var libraries = new YMap();
            Add(libraries, name, library);
            var document = new YMap();
            Add(document, root, libraries);
            return Emit(document);
        }

        private static YSeq Sequence(IEnumerable<string> values)
        {
            var sequence = new YSeq();
            foreach (var value in values)
                sequence.Items.Add(value.Contains('\n') && value.Trim('\n').Length > 0 && !value.Any(c => c < ' ' && c != '\n') ? new YScalar(value, '|') : new YScalar(value));
            return sequence;
        }

        private static string Emit(YMap root) =>
            SimpleYaml.Emit(new SimpleYaml.Document("#Version: 1.0" + NewLine + "#Classic WinCC, made from the Openness XML" + NewLine + NewLine, root, NewLine));

        private static void Add(YMap map, string key, YNode value)
        {
            if (map.Get(key) != null) throw new FormatException($"two values named '{key}' in one object");
            map.Entries.Add(new KeyValuePair<YScalar, YNode>(new YScalar(key), value));
        }
    }

    private sealed class ClassicReader
    {
        private readonly IReadOnlyCollection<(string Name, string Content)> _files;
        private readonly Dictionary<string, (IReadOnlyList<string> Values, bool? Formatted)> _texts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (IReadOnlyList<string> Values, bool? Formatted)> _fonts = new(StringComparer.Ordinal);
        private IReadOnlyList<string> _textLanguages = Array.Empty<string>();
        private IReadOnlyList<string> _fontLanguages = Array.Empty<string>();
        private readonly Dictionary<string, XElement> _objects = new(StringComparer.Ordinal);
        private readonly List<(XElement Link, string Path, string Target)> _references = new();

        public ClassicReader(IReadOnlyCollection<(string Name, string Content)> files) => _files = files;

        public XElement Read()
        {
            var main = Parse(ScreenDocuments.MainSuffix) ?? throw new FormatException($"no *{ScreenDocuments.MainSuffix} file");
            _textLanguages = ReadLibrary(".screen.TextLibrary.hmi.yml", "TextLibraries", "TextLibrary", "Text", _texts);
            _fontLanguages = ReadLibrary(".screen.FontLibrary.hmi.yml", "FontDescLibraries", "FontLibrary", "FontDescription", _fonts);

            if (main.Get("Screens") is not YMap { Entries.Count: 1 } screens || screens.Entries[0].Value is not YMap screen) throw new FormatException("there must be exactly one screen below 'Screens:'");
            var type = (screen.Get(ClassicTypeKey) as YScalar)?.Value ?? "";
            if (!ClassicScreenTypes.Contains(type))
                throw new FormatException($"'{screens.Entries[0].Key.Value}' is not a classic WinCC screen: its ObjectType is '{type}', not {string.Join(", ", ClassicScreenTypes)}");

            var document = new XElement("Document");
            if (main.Get(EngineeringKey) is YScalar version) document.Add(new XElement("Engineering", new XAttribute("version", version.Value)));
            document.Add(Object(screen, type, null, screens.Entries[0].Key.Value, SelfRef));

            Number(document);
            foreach (var (link, path, target) in _references)
            {
                if (!_objects.TryGetValue(target, out var element)) throw new FormatException($"'{path}': there is no '{target}' in this screen");
                link.SetAttributeValue("TargetID", "#" + element.Attribute("ID")!.Value);
            }
            return document;
        }

        // IDs count up in hex through the document, as in an export.
        private static void Number(XElement document)
        {
            var id = 0;
            foreach (var element in document.Descendants().Where(e => e.Attribute("ID") != null)) element.SetAttributeValue("ID", id++.ToString("X", CultureInfo.InvariantCulture));
        }

        private YMap? Parse(string suffix)
        {
            var (name, content) = _files.FirstOrDefault(f => f.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (name == null) return null;
            try { return SimpleYaml.Parse(content).Root; }
            catch (FormatException ex) { throw new FormatException($"{name}: {ex.Message}", ex); }
        }

        private IReadOnlyList<string> ReadLibrary(string suffix, string root, string name, string valueKey, Dictionary<string, (IReadOnlyList<string>, bool?)> entries)
        {
            if (Parse(suffix) is not { } document) return Array.Empty<string>();
            if ((document.Get(root) as YMap)?.Get(name) is not YMap library || library.Get("Languages") is not YSeq languages) throw new FormatException($"*{suffix}: no {root}/{name} with Languages");
            foreach (var entry in (library.Get("Entries") as YMap)?.Entries ?? new List<KeyValuePair<YScalar, YNode>>())
            {
                if (entry.Value is not YMap map || map.Get(valueKey) is not YSeq values) throw new FormatException($"*{suffix}: '{entry.Key.Value}' has no {valueKey} list");
                if (values.Items.Count != languages.Items.Count) throw new FormatException($"*{suffix}: '{entry.Key.Value}' has {values.Items.Count} value(s) for {languages.Items.Count} language(s)");
                bool? formatted = map.Get("Formatted") is YScalar f ? f.Value.Equals("True", StringComparison.OrdinalIgnoreCase) : null;
                entries[$"{name}.{entry.Key.Value}"] = (values.Items.Cast<YScalar>().Select(v => v.Value).ToList(), formatted);
            }
            return languages.Items.Cast<YScalar>().Select(l => l.Value).ToList();
        }

        private XElement Object(YMap map, string type, string? collection, string? name, string path)
        {
            if (!Regex.IsMatch(type, @"^[A-Za-z_][\w.]*$")) throw new FormatException($"'{path}': '{type}' is not an object type");
            var element = new XElement(type, new XAttribute("ID", ""));
            if (collection != null) element.Add(new XAttribute("CompositionName", collection));
            _objects[path] = element;
            var attributes = new List<XElement>();
            var links = new List<XElement>();
            var objects = new List<XElement>();
            foreach (var entry in map.Entries)
            {
                var key = entry.Key.Value;
                if (key == ClassicTypeKey) continue;
                var here = $"{path}/{key}";
                switch (entry.Value)
                {
                    case YMap m:
                        objects.AddRange(Collection(m, key, here));
                        break;
                    case YScalar { Style: ' ', Value.Length: 0 }:
                        // "Dynamic:" with nothing below it.
                        objects.AddRange(Collection(new YMap(), key, here));
                        break;
                    case YScalar s:
                        Scalar(key, s, here, attributes, links, objects);
                        break;
                    case YSeq list when key == "Points":
                        attributes.Add(Points(list, here));
                        break;
                    default:
                        throw new FormatException($"'{here}': a list is not expected here");
                }
            }
            if (name != null)
            {
                var nameAttribute = NameAttribute(type);
                if (attributes.Any(a => a.Name.LocalName == nameAttribute)) throw new FormatException($"'{path}': its name is its key, so it can't have a {nameAttribute} as well");
                attributes.Add(new XElement(nameAttribute, name));
            }
            if (DependentProblem(type, attributes) is { } problem) throw new FormatException($"'{path}': {problem}. Leave out {string.Join(", ", DependentValues(type, attributes).Keys)}");
            foreach (var dependent in DependentValues(type, attributes))
                if (attributes.All(a => a.Name.LocalName != dependent.Key)) attributes.Add(new XElement(dependent.Key, dependent.Value.ToString(CultureInfo.InvariantCulture)));
            // As in an export.
            attributes = attributes.OrderBy(a => a.Name.LocalName, StringComparer.Ordinal).ToList();
            if (attributes.Count > 0) element.Add(new XElement("AttributeList", attributes));
            if (links.Count > 0) element.Add(new XElement("LinkList", links));
            if (objects.Count > 0) element.Add(new XElement("ObjectList", objects));
            return element;
        }

        private void Scalar(string key, YScalar value, string path, List<XElement> attributes, List<XElement> links, List<XElement> objects)
        {
            var (name, notation) = SplitAs(key);
            if (!Regex.IsMatch(name, @"^[A-Za-z_]\w*$")) throw new FormatException($"'{path}': '{name}' is not a property name");
            if (notation == null && value.Style == ' ' && LibraryReference.IsMatch(value.Value)) objects.Add(FromLibrary(name, value.Value, path));
            else if (notation == null && value.Value.Length == 0 && IsText(name)) objects.Add(Text(name, _textLanguages.Select(_ => "").ToList(), FormattedTexts.Contains(name), path));
            else if (notation is "Link" or "Ref" || notation == null && LinkNames.Contains(name)) links.Add(Link(name, notation, value.Value, path));
            else attributes.Add(Value(name, name, notation == "Attribute" ? null : notation, value, path));
        }

        private static XElement Points(YSeq list, string path)
        {
            var items = list.Items.Select(i => i is YScalar s && Point.Match(s.Value) is { Success: true } m ? $"<Item>{m.Groups[1].Value}, {m.Groups[2].Value}</Item>"
                : throw new FormatException($"'{path}': a point is written as '- 10, 20' (left, top)"));
            return new XElement("Points", Bom + string.Concat(items));
        }

        private static (string Name, string? Notation) SplitAs(string key)
        {
            var index = key.LastIndexOf(As, StringComparison.Ordinal);
            return index < 0 ? (key, null) : (key.Substring(0, index), key.Substring(index + As.Length));
        }

        // The texts that can be empty in every language, which the file writes as ''.
        private static bool IsText(string name) =>
            FormattedTexts.Contains(name) || name is "HelpText" or "Caption" or "CaptionText" or "UnitText" or "Comment" or "DisplayName";

        private XElement Link(string name, string? notation, string value, string path)
        {
            if (notation != "Ref") return new XElement(name, new XAttribute("TargetID", OpenLink), new XElement("Name", value));
            var link = new XElement(name, new XAttribute("TargetID", ""));
            _references.Add((link, path, value));
            return link;
        }

        private static XElement Value(string element, string name, string? type, YScalar value, string path)
        {
            var result = new XElement(element);
            if (type != null) result.Add(new XAttribute("Type", type.StartsWith("Siemens.", StringComparison.Ordinal) ? type : "System." + type));
            var text = value.Value;
            if (value.Style == ' ' && text is "True" or "False") text = text.ToLowerInvariant();
            else if (type == null && value.Style == ' ' && IsColorName(name)) text = Color(text, path);
            if (text.Length > 0) result.Add(text);
            return result;
        }

        private static string Color(string text, string path)
        {
            if (ParseColor(text) is not { } color || text == "Transparent")
                return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? throw new FormatException($"'{path}': '{text}' is not a color") : text;
            var argb = uint.Parse(color.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (argb >> 24 != 0xFF) throw new FormatException($"'{path}': a classic WinCC color can't be transparent ('{text}'); write it as 0xFFRRGGBB or a color name");
            return $"{(argb >> 16) & 0xFF}, {(argb >> 8) & 0xFF}, {argb & 0xFF}";
        }

        private XElement FromLibrary(string name, string reference, string path)
        {
            if (reference.StartsWith("Text", StringComparison.Ordinal))
            {
                if (!_texts.TryGetValue(reference, out var text)) throw new FormatException($"'{path}': there is no '{reference}' in the text library");
                return Text(name, text.Values, text.Formatted ?? FormattedTexts.Contains(name), path);
            }
            if (!_fonts.TryGetValue(reference, out var font)) throw new FormatException($"'{path}': there is no '{reference}' in the font library");
            return Multilingual(FontType, FontItemType, name, _fontLanguages, i =>
            {
                var parts = font.Values[i].Split(';');
                if (parts.Length != 3) throw new FormatException($"'{reference}': a font is written as 'family;size;style', not '{font.Values[i]}'");
                return new[] { "FontFamily", "FontSize", "FontStyle" }.Select((key, p) => new XElement(key, parts[p])).Where((_, p) => parts[p].Length > 0);
            });
        }

        private XElement Text(string name, IReadOnlyList<string> values, bool formatted, string path) =>
            Multilingual(TextType, TextItemType, name, _textLanguages, i => new[] { TextElement(values[i], formatted, path) });

        private static XElement Multilingual(string type, string itemType, string name, IReadOnlyList<string> languages, Func<int, IEnumerable<XElement>> content)
        {
            var items = languages.Select((language, i) =>
                new XElement(itemType, new XAttribute("ID", ""), new XAttribute("CompositionName", "Items"), new XElement("AttributeList", new XElement("Culture", language), content(i)))).ToList();
            var element = new XElement(type, new XAttribute("ID", ""), new XAttribute("CompositionName", name));
            if (items.Count > 0) element.Add(new XElement("ObjectList", items));
            return element;
        }

        private IEnumerable<XElement> Collection(YMap map, string name, string path)
        {
            if (SingleObjects.Contains(name))
            {
                yield return Object(map, TypeOf(map, name, path), name, null, path);
                yield break;
            }
            foreach (var entry in map.Entries)
            {
                var key = entry.Key.Value;
                var here = $"{path}/{key}";
                if (entry.Value is YScalar { Value.Length: > 0 } or YScalar { Style: not ' ' } && name == "Parameters")
                {
                    yield return Parameter(key, (YScalar)entry.Value, name, here);
                    continue;
                }
                var item = entry.Value as YMap ?? (entry.Value is YScalar { Style: ' ', Value.Length: 0 } ? new YMap() : throw new FormatException($"'{here}': an object is expected here, not a value"));
                yield return Object(item, TypeOf(item, name, here), name, UnnamedKey.IsMatch(key) ? null : key, here);
            }
        }

        private XElement Parameter(string key, YScalar value, string collection, string path)
        {
            var (name, notation) = SplitAs(key);
            if (notation == null) throw new FormatException($"'{path}': say what the value is, e.g. '{key} AS Double', '{key} AS String' or '{key} AS Link' (a tag, screen, ...)");
            var element = new XElement(ParameterType, new XAttribute("ID", ""), new XAttribute("CompositionName", collection));
            var attributes = new XElement("AttributeList", new XElement("Name", name));
            element.Add(attributes);
            if (notation is "Link" or "Ref") element.Add(new XElement("LinkList", Link("Value", notation, value.Value, path)));
            else attributes.Add(Value("Value", "", notation, value, path));
            return element;
        }

        private static string TypeOf(YMap map, string collection, string path) =>
            (map.Get(ClassicTypeKey) as YScalar)?.Value
            ?? (ElementTypes.TryGetValue(collection, out var type) ? type : throw new FormatException($"'{path}' has no ObjectType"));
    }
}
