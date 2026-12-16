using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiaMcp.Formats;

/// <summary>
/// The files of TIA Portal's own WinCC Unified screen export (V21.1 and later): the screen
/// ('.screen.hmi.yml'), its text and font lists, and the JavaScript of its script dynamizations
/// and events. A file that would be empty is left out of an export. The files refer to each other
/// by name, so they all start with the same stem. Kept exactly as TIA Portal writes them, apart
/// from <see cref="Normalize"/>.
/// </summary>
public static class ScreenDocuments
{
    public const string MainSuffix = ".screen.hmi.yml";

    private static readonly Regex FileName = new(@"^(?<stem>.+)\.screen(?:\.[A-Za-z0-9_]+)?\.hmi\.(?:yml|js)$", RegexOptions.IgnoreCase);

    public static bool IsScreenFile(string fileName) => FileName.IsMatch(fileName);

    /// <summary>Whether a file name belongs to the screen whose files start with stem.</summary>
    public static bool BelongsTo(string fileName, string stem) =>
        FileName.Match(fileName) is { Success: true } m && string.Equals(m.Groups["stem"].Value, stem, StringComparison.OrdinalIgnoreCase);

    // Each import adds an empty line before the closing brace of a function made from a function
    // list, so an unedited script would grow with every write.
    private static readonly Regex BlankLinesBeforeEnd = new(@"(?<=\n)(?:[ \t]*\r?\n){2,}(?=\}[ \t]*\r?(?:\n|$))");

    public static string Normalize(string fileName, string content)
    {
        if (!fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) return content;
        var newLine = content.Contains("\r\n") ? "\r\n" : "\n";
        return BlankLinesBeforeEnd.Replace(content, newLine);
    }

    /// <summary>
    /// What is wrong with a screen's files that TIA Portal would not say, or only say unclearly:
    /// the screen in the file must be the one the files are named after (an import creates or
    /// overwrites whatever screen the file names), and its script files must be there. Null when
    /// nothing is. files: file name and content.
    /// </summary>
    public static string? Check(string stem, string screenName, IReadOnlyCollection<(string Name, string Content)> files)
    {
        var mainName = stem + MainSuffix;
        var main = files.Where(f => string.Equals(f.Name, mainName, StringComparison.OrdinalIgnoreCase)).Select(f => f.Content).FirstOrDefault();
        if (main == null) return $"no {mainName} found";

        var names = ScreenNames(main);
        if (names.Count != 1) return $"{mainName} must hold exactly one screen below 'Screens:', but has {(names.Count == 0 ? "none" : string.Join(", ", names.Select(n => $"'{n}'")))}";
        if (names[0] != screenName)
            return $"{mainName} holds screen '{names[0]}', not '{screenName}'. Give the screen below 'Screens:' the name of its folder and files; to rename an existing screen, use rename_hmi_screen";

        var missing = Values(main, "ScriptFile").Where(s => !files.Any(f => string.Equals(f.Name, s, StringComparison.OrdinalIgnoreCase))).ToList();
        return missing.Count == 0 ? null
            : $"{mainName} refers to {string.Join(", ", missing.Select(s => $"'{s}'"))}, which is not in the screen's folder. The files of a copied screen must be renamed along with its ScriptFile entries";
    }

    /// <summary>The first line that isn't YAML as TIA Portal writes it ("line 12: ..."), or null.</summary>
    public static string? FindSyntaxError(string yaml)
    {
        try { SimpleYaml.Parse(yaml); return null; }
        catch (FormatException ex) { return ex.Message; }
    }

    /// <summary>The names of the screens in a '.screen.hmi.yml'.</summary>
    public static IReadOnlyList<string> ScreenNames(string main)
    {
        var names = new List<string>();
        var inScreens = false;
        var keyIndent = -1;
        foreach (var line in Lines(main))
        {
            var text = line.TrimStart(' ');
            if (text.Length == 0 || text[0] == '#') continue;
            var indent = line.Length - text.Length;
            if (indent == 0) { inScreens = text.TrimEnd() == "Screens:"; keyIndent = -1; continue; }
            if (!inScreens) continue;
            if (keyIndent < 0) keyIndent = indent;
            if (indent == keyIndent && text.TrimEnd().EndsWith(":")) names.Add(Unquote(text.TrimEnd().TrimEnd(':').TrimEnd()));
        }
        return names;
    }

    /// <summary>
    /// The HMI tags a '.screen.hmi.yml' binds to (dynamizations, faceplate interfaces, trends),
    /// as written: a structure member as 'Tag.member'. Not the system tags ('@...').
    /// </summary>
    public static IReadOnlyList<string> Tags(string main) =>
        Values(main, "Tag").Where(t => t.Length > 0 && t[0] != '@').Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// The tag names that could be the HMI tag a reference starts with, longest first: a tag name
    /// can hold a '.' itself, so 'A.b.c' is tag 'A.b.c', a member of 'A.b', or of 'A'.
    /// </summary>
    public static IEnumerable<string> TagCandidates(string reference)
    {
        yield return reference;
        for (var i = reference.Length - 1; i > 0; i--)
            if (reference[i] is '.' or '[') yield return reference.Substring(0, i);
    }

    // What an export has below an object that isn't a property of its Openness type.
    private static readonly HashSet<string> Structure = new(StringComparer.Ordinal)
    {
        "ObjectType", "Layers", "Items", "ScriptModules", "ScriptFile", "ValueConverters", "Dynamics", "EventHandlers",
        "Description", "Mapping", "SelectedTrend", "TimeAxis", "YValueAxis", "Systems",
    };

    private static readonly Regex Key = new(@"^(?<key>'(?:[^']|'')*'|""[^""]*""|[^:]+):(?: +(?<value>.*))?$");

    /// <summary>
    /// The properties a '.screen.hmi.yml' sets on its objects: the object's name in the file, its
    /// ObjectType and the property name ('Text' for a 'Text AS String'). Structure (layers,
    /// dynamizations, ...) and faceplate interface properties ('.Name') are left out.
    /// </summary>
    public static IReadOnlyList<(string Object, string ObjectType, string Property)> Properties(string main)
    {
        var result = new List<(string, string, string)>();
        var path = new Stack<(int Indent, string Name, List<string> Keys)>();
        var types = new Dictionary<List<string>, (string Object, string Type)>();
        var order = new List<List<string>>();
        foreach (var line in Lines(main))
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] is '#' or '-' || Key.Match(text) is not { Success: true } m) continue;
            var indent = line.Length - line.TrimStart(' ').Length;
            while (path.Count > 0 && path.Peek().Indent >= indent) path.Pop();
            var key = Unquote(m.Groups["key"].Value);
            if (path.Count > 0)
            {
                var parent = path.Peek();
                if (key == "ObjectType") { types[parent.Keys] = (parent.Name, Unquote(m.Groups["value"].Value.Trim())); order.Add(parent.Keys); }
                else parent.Keys.Add(key);
            }
            path.Push((indent, key, new List<string>()));
        }
        foreach (var keys in order)
            foreach (var key in keys.Where(k => k[0] != '.' && !Structure.Contains(k)))
                result.Add((types[keys].Object, types[keys].Type, key.IndexOf(" AS ", StringComparison.Ordinal) is var i and > 0 ? key.Substring(0, i) : key));
        return result;
    }

    private static IEnumerable<string> Values(string yaml, string key) =>
        Lines(yaml).Select(l => l.Trim()).Where(l => l.StartsWith(key + ": ", StringComparison.Ordinal)).Select(l => Unquote(l.Substring(key.Length + 2).Trim()));

    private static IEnumerable<string> Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

    private static string Unquote(string text)
    {
        if (text.Length < 2 || text[0] != text[text.Length - 1]) return text;
        return text[0] switch
        {
            '\'' => text.Substring(1, text.Length - 2).Replace("''", "'"),
            '"' => text.Substring(1, text.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\"),
            _ => text,
        };
    }
}
