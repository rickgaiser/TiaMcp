using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Siemens.Engineering;
using Siemens.Engineering.HmiUnified;
using Siemens.Engineering.HmiUnified.UI.Base;
using Siemens.Engineering.HmiUnified.UI.Controls;
using Siemens.Engineering.HmiUnified.UI.Enum;
using Siemens.Engineering.HmiUnified.UI.ScreenGroup;
using Siemens.Engineering.HmiUnified.UI.Screens;
using Siemens.Engineering.Library.Types;

namespace TiaMcp.Openness;

public sealed partial class TiaConnection
{
    // ---- WinCC Unified screens ----
    // Same layout as HMI tag tables: a flat root composition plus a group tree, names unique per
    // HMI. From V21.1 Openness exports and imports a screen as a set of files (ExportHmiScreen,
    // ImportHmiScreen). V21 has neither: there its content goes through HmiScreenConverter (JSON).

    private const string ScratchScreenPrefix = "__TiaMcp_Scratch_";
    private static readonly JsonSerializerOptions ScreenJsonOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Property values of a freshly created screen/item, per HMI and type (+ ContainedType for
    // faceplates), so a read can leave out everything still at its default - per HMI, as defaults
    // can follow from the device (e.g. its screen size). Null = sampling failed.
    private readonly Dictionary<string, JsonObject?> _screenDefaults = new(StringComparer.Ordinal);

    // The same for a screen that is read to be written as YAML: its texts hold every language.
    private readonly Dictionary<string, JsonObject?> _screenYamlDefaults = new(StringComparer.Ordinal);

    private HmiScreenConverter NewScreenConverter() => new(_project!.LanguageSettings.EditingLanguage);

    private static string DefaultsKey(HmiSoftware software, Type type, string? containedType) => $"{software.Name}|{type.FullName}|{containedType}";

    public IReadOnlyList<HmiScreenSummary> ListHmiScreens(string hmiName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var result = new List<HmiScreenSummary>();
        WalkHmiScreens(hmiName, software.Screens, software.ScreenGroups, "", result);
        return result;
    }

    private static void WalkHmiScreens(string hmiName, HmiScreenComposition screens, HmiScreenGroupComposition groups, string groupPath, List<HmiScreenSummary> result)
    {
        foreach (HmiScreen screen in screens)
        {
            if (screen.Name.StartsWith(ScratchScreenPrefix, StringComparison.Ordinal)) continue;
            result.Add(new HmiScreenSummary(hmiName, groupPath, screen.Name, screen.ScreenNumber, screen.Width, screen.Height, screen.ScreenItems.Count));
        }
        foreach (HmiScreenGroup group in groups)
        {
            WalkHmiScreens(hmiName, group.Screens, group.Groups, string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}", result);
        }
    }

    // All screen group paths, including empty groups that ListHmiScreens can't reveal.
    public IReadOnlyList<string> ListHmiScreenGroups(string hmiName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var result = new List<string>();
        WalkHmiScreenGroups(software.ScreenGroups, "", result);
        return result;
    }

    private static void WalkHmiScreenGroups(HmiScreenGroupComposition groups, string groupPath, List<string> result)
    {
        foreach (HmiScreenGroup group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            result.Add(childPath);
            WalkHmiScreenGroups(group.Groups, childPath, result);
        }
    }

    // Accepts the bare name or the "<group path>/<name>" form list_project shows, like FindBlockByName.
    private static HmiScreen? FindHmiScreenByName(HmiScreenComposition screens, HmiScreenGroupComposition groups, string name)
    {
        var bareName = name.Substring(name.LastIndexOf('/') + 1);
        var direct = screens.Find(bareName);
        if (direct != null) return direct;

        foreach (HmiScreenGroup group in groups)
        {
            var found = FindHmiScreenByName(group.Screens, group.Groups, bareName);
            if (found != null) return found;
        }
        return null;
    }

    public bool HmiScreenGroupExists(string hmiName, string groupPath)
    {
        EnsureConnected();
        return ResolveHmiScreenGroup(GetHmiSoftware(hmiName), groupPath) != null;
    }

    private static (HmiScreenComposition Screens, HmiScreenGroupComposition Groups)? ResolveHmiScreenGroup(HmiSoftware software, string groupPath)
    {
        if (string.IsNullOrEmpty(groupPath))
        {
            return (software.Screens, software.ScreenGroups);
        }

        var group = FindHmiScreenGroupByPath(software.ScreenGroups, groupPath);
        if (group == null) return null;
        return (group.Screens, group.Groups);
    }

    private static HmiScreenGroup? FindHmiScreenGroupByPath(HmiScreenGroupComposition rootGroups, string path) =>
        FindByPath<HmiScreenGroup>(path, rootGroups.Find, g => g.Groups.Find);

    public SimpleResult CreateHmiScreen(string hmiName, string groupPath, string screenName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);

        if (FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName) != null)
        {
            return new SimpleResult(false, $"A screen named '{screenName}' already exists in HMI '{hmiName}' (screen names are unique per-HMI, not per-group).");
        }

        var resolved = ResolveHmiScreenGroup(software, groupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in HMI '{hmiName}'. Create the group first, or pass an empty groupPath for the root.");
        }

        try
        {
            resolved.Value.Screens.Create(screenName);
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult DeleteHmiScreen(string hmiName, string screenName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null)
        {
            return new SimpleResult(false, $"Screen '{screenName}' not found in HMI '{hmiName}'.");
        }

        try
        {
            screen.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult RenameHmiScreen(string hmiName, string screenName, string newName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null)
        {
            return new SimpleResult(false, $"Screen '{screenName}' not found in HMI '{hmiName}'.");
        }
        if (FindHmiScreenByName(software.Screens, software.ScreenGroups, newName) != null)
        {
            return new SimpleResult(false, $"A screen named '{newName}' already exists in HMI '{hmiName}' (screen names are unique per-HMI).");
        }

        try
        {
            screen.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult CreateHmiScreenGroup(string hmiName, string parentGroupPath, string groupName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var resolved = ResolveHmiScreenGroup(software, parentGroupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Parent group '{parentGroupPath}' not found in HMI '{hmiName}'.");
        }

        try
        {
            resolved.Value.Groups.Create(groupName);
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult DeleteHmiScreenGroup(string hmiName, string groupPath)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var group = FindHmiScreenGroupByPath(software.ScreenGroups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in HMI '{hmiName}'.");
        }

        try
        {
            group.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult RenameHmiScreenGroup(string hmiName, string groupPath, string newName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var group = FindHmiScreenGroupByPath(software.ScreenGroups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in HMI '{hmiName}'.");
        }

        try
        {
            group.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    // Whether the connected TIA Portal exports and imports Unified screens itself (V21.1+).
    public static bool HasHmiScreenDocuments => OpennessFeatures.HasScreenDocuments;

    // TIA Portal's own export of a screen, its files named after stem (see ScreenDocuments).
    public ExportResult ExportHmiScreen(string hmiName, string screenName, string stem)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null) return new ExportResult(false, Array.Empty<BlockDocument>(), $"Screen '{screenName}' not found in HMI '{hmiName}'.");

        try
        {
            return WithScreenDirectory(directory =>
            {
                OpennessFeatures.ExportScreen(screen, directory, stem);
                var documents = directory.GetFiles().OrderBy(f => f.Name.EndsWith(ScreenDocuments.MainSuffix, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(f => f.Name, StringComparer.Ordinal)
                    .Select(f => new BlockDocument(f.Name, ScreenDocuments.Normalize(f.Name, File.ReadAllText(f.FullName)))).ToList();
                return documents.Any(d => d.FileName.EndsWith(ScreenDocuments.MainSuffix, StringComparison.OrdinalIgnoreCase))
                    ? new ExportResult(true, documents, null)
                    : new ExportResult(false, Array.Empty<BlockDocument>(), $"the export of the screen gave no {ScreenDocuments.MainSuffix} file.");
            });
        }
        catch (Exception ex) when (!IsLostProject(ex))
        {
            return new ExportResult(false, Array.Empty<BlockDocument>(), DescribeException(ex));
        }
    }

    // Imports a screen from its files: an existing one is replaced where it is, a new one is made
    // in groupPath, which must exist. TIA Portal imports all of it or nothing.
    public SimpleResult ImportHmiScreen(string hmiName, string groupPath, string screenName, string stem, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screens = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName) is { } existing
            ? (existing.Parent as HmiScreenGroup)?.Screens ?? software.Screens
            : ResolveHmiScreenGroup(software, groupPath)?.Screens;
        if (screens == null) return new SimpleResult(false, $"Group '{groupPath}' not found in HMI '{hmiName}'.");

        try
        {
            return WithScreenDirectory(directory =>
            {
                foreach (var document in documents)
                    File.WriteAllText(Path.Combine(directory.FullName, document.FileName), document.Content, new UTF8Encoding(false));
                return OpennessFeatures.ImportScreen(screens, directory, stem + ScreenDocuments.MainSuffix)
                    ? new SimpleResult(true, null)
                    : new SimpleResult(false, "TIA Portal did not import the screen, and gave no reason.");
            });
        }
        catch (Exception ex) when (!IsLostProject(ex))
        {
            // "Error when calling method 'Import' ..." says nothing; what follows it does.
            var error = Regex.Replace(Regex.Replace(DescribeException(ex), @"^Error when calling method [^\n]*\n\s*-?", ""), @"\s+", " ").Trim();
            if (error.IndexOf("No HmiScreen entities found", StringComparison.OrdinalIgnoreCase) >= 0
                && ScreenDocuments.FindSyntaxError(documents.First(d => d.FileName.EndsWith(ScreenDocuments.MainSuffix, StringComparison.OrdinalIgnoreCase)).Content) is { } syntax)
                error += $" (The YAML is probably wrong at {syntax}.)";
            if (error.IndexOf("value converter", StringComparison.OrdinalIgnoreCase) >= 0)
                error += " (An entry below ValueConverters that nothing uses any more must be removed too.)";
            return new SimpleResult(false, error);
        }
    }

    private static T WithScreenDirectory<T>(Func<DirectoryInfo, T> action)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "TiaMcp", "hmi-screens", Guid.NewGuid().ToString("N")));
        try
        {
            return action(directory);
        }
        finally
        {
            try { directory.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // The Openness type of each ObjectType in a screen export, by name; types it doesn't have
    // (a group, a dynamization) are not in it. Null until first used.
    private static Dictionary<string, HashSet<string>>? _hmiTypeProperties;

    private static HashSet<string>? HmiTypeProperties(string objectType)
    {
        if (_hmiTypeProperties == null)
        {
            Type?[] types;
            try { types = typeof(HmiScreen).Assembly.GetTypes(); }
            catch (System.Reflection.ReflectionTypeLoadException ex) { types = ex.Types; }
            _hmiTypeProperties = types.Where(t => t?.Namespace?.StartsWith("Siemens.Engineering.HmiUnified.UI", StringComparison.Ordinal) == true && t.IsClass)
                .GroupBy(t => t!.Name).ToDictionary(g => g.Key, g => new HashSet<string>(g.SelectMany(t => t!.GetProperties()).Select(p => p.Name), StringComparer.Ordinal));
        }
        return _hmiTypeProperties.TryGetValue(objectType, out var properties) ? properties : null;
    }

    // What an import of this '.screen.hmi.yml' drops without a word: a property name TIA Portal
    // doesn't know, as "item.Property".
    public static IReadOnlyList<string> FindUnknownHmiProperties(string main) =>
        ScreenDocuments.Properties(main).Where(p => HmiTypeProperties(p.ObjectType) is { } known && !known.Contains(p.Property))
            .Select(p => $"{p.Object}.{p.Property}").Distinct().ToList();

    // The tag references (see ScreenDocuments.Tags) that start with no HMI tag of this HMI: an
    // import accepts those without a word.
    public IReadOnlyList<string> FindUnknownHmiTags(string hmiName, IReadOnlyList<string> references)
    {
        EnsureConnected();
        var tags = GetHmiSoftware(hmiName).Tags;
        var known = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string name) => known.TryGetValue(name, out var exists) ? exists : known[name] = tags.Find(name) != null;
        return references.Where(r => !ScreenDocuments.TagCandidates(r).Any(Exists)).ToList();
    }

    public HmiScreenResult ReadHmiScreen(string hmiName, string screenName, bool includeDefaults = false)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null)
        {
            return new HmiScreenResult(false, null, $"Screen '{screenName}' not found in HMI '{hmiName}'.");
        }

        try
        {
            var json = SerializeScreen(software, screen, NewScreenConverter(), includeDefaults ? null : _screenDefaults);
            return new HmiScreenResult(true, json.ToJsonString(ScreenJsonOptions), null);
        }
        catch (Exception ex) when (!IsLostProject(ex))
        {
            return new HmiScreenResult(false, null, ex.Message);
        }
    }

    // defaultsCache: null to leave every value in.
    private JsonObject SerializeScreen(HmiSoftware software, HmiScreen screen, HmiScreenConverter converter, Dictionary<string, JsonObject?>? defaultsCache)
    {
        if (defaultsCache == null) return converter.SerializeScreen(screen, null);
        var needed = new List<(Type, string?)> { (typeof(HmiScreen), null) };
        foreach (HmiScreenItemBase item in screen.ScreenItems)
            needed.Add((item.GetType(), (item as HmiContainerBase)?.ContainedType));
        EnsureScreenDefaults(software, needed, converter, defaultsCache);
        return converter.SerializeScreen(screen, (type, containedType) => defaultsCache.TryGetValue(DefaultsKey(software, type, containedType), out var d) ? d : null);
    }

    // The screen as the files TIA Portal V21.1 exports, made from the object model (see
    // ScreenYaml), for a TIA Portal without that export. notes: what the files lack.
    public ExportResult BuildHmiScreenDocuments(string hmiName, string screenName, string stem, out IReadOnlyList<string> notes)
    {
        notes = Array.Empty<string>();
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null) return new ExportResult(false, Array.Empty<BlockDocument>(), $"Screen '{screenName}' not found in HMI '{hmiName}'.");

        try
        {
            var result = BuildScreenYaml(software, screen, stem);
            notes = result.Notes;
            return new ExportResult(true, result.Files.Select(f => new BlockDocument(f.Name, f.Content)).ToList(), null);
        }
        catch (Exception ex) when (!IsLostProject(ex))
        {
            return new ExportResult(false, Array.Empty<BlockDocument>(), DescribeException(ex));
        }
    }

    private HmiScreenConverter NewYamlConverter() => new(_project!.LanguageSettings.EditingLanguage, _project!.LanguageSettings.ActiveLanguages.ToList());

    private ScreenYaml.Result BuildScreenYaml(HmiSoftware software, HmiScreen screen, string stem)
    {
        var settings = _project!.LanguageSettings;
        var names = settings.ActiveLanguages.Select(l => l.Culture.Name).ToList();
        var json = SerializeScreen(software, screen, NewYamlConverter(), _screenYamlDefaults);
        var classified = new Dictionary<string, string?>(StringComparer.Ordinal);
        ScreenJsonTypes.Annotate(json, names, (property, value) =>
        {
            // Function rights can't be listed through Openness: the property's name must tell.
            if (value.Length > 0 && property.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0) return new JsonObject { [ScreenYaml.AuthorizationKey] = value };
            if (!classified.TryGetValue(value, out var kind)) classified[value] = kind = ClassifyInterfaceValue(software, value);
            return kind == null ? null : new JsonObject { [kind] = value };
        });
        return ScreenYaml.FromJson(json, stem, names, settings.ReferenceLanguage.Culture.Name);
    }

    // Writes a screen from TIA Portal V21.1's files through the object model, for a TIA Portal
    // that can't import them. As an import does, this makes the screen what the files say; but only
    // the differences with the screen as it is are written (see ScreenYaml.Changes). A screen that
    // doesn't exist is created in groupPath once the files are known to be good.
    // Messages: FAILED ... for what went wrong, WARNING ... for what Openness can't do.
    public WriteHmiScreenResult WriteHmiScreenDocuments(string hmiName, string groupPath, string screenName, string stem, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        WriteHmiScreenResult Failed(params string[] errors) => new(false, 0, 0, 0, errors.Select(e => $"FAILED {e}").ToList());
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);

        JsonObject wanted;
        try { wanted = ScreenYaml.ToJson(documents.Select(d => (d.FileName, d.Content)).ToList()); }
        catch (FormatException ex) { return Failed($"{ex.Message}. Nothing was written."); }

        var current = screen == null ? null : ScreenYaml.ToJson(BuildScreenYaml(software, screen, stem).Files.ToList());
        var converter = NewYamlConverter();
        (Type Type, string? ContainedType)? TypeOf(JsonObject node) =>
            node[ScreenJson.TypeKey]?.ToString() is not { } typeName ? (typeof(HmiScreen), null)
            : HmiScreenConverter.ResolveItemType(typeName) is { } type ? (type, node[ScreenJson.ContainedTypeKey]?.ToString())
            : null;
        var changes = ScreenYaml.Changes(wanted, current, node =>
        {
            // An existing screen's defaults were sampled to read it, just now.
            return TypeOf(node) is { } t && _screenYamlDefaults.TryGetValue(DefaultsKey(software, t.Type, t.ContainedType), out var d) ? d : null;
        });
        if (changes.Errors.Count > 0) return Failed(changes.Errors.Concat(new[] { "Nothing was written." }).ToArray());

        if (screen == null)
        {
            var created = CreateHmiScreen(hmiName, groupPath, screenName);
            if (!created.Success) return Failed(created.Error!);
            screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName)!;
        }
        var stats = converter.WriteScreen(screen, wanted, deleteMissing: true, patch: changes.Json);
        var messages = stats.Messages.Concat(changes.Notes.Select(n => $"WARNING {n}")).ToList();
        return new WriteHmiScreenResult(!messages.Any(m => m.StartsWith("FAILED", StringComparison.Ordinal)), stats.Created, stats.Updated, stats.Deleted, messages);
    }

    // Openness gives a faceplate property that refers to something as the bare name of it, not
    // what kind of thing it is: ScreenYaml's key for that, or null for a plain string.
    private static string? ClassifyInterfaceValue(HmiSoftware software, string value)
    {
        if (value.Length == 0) return null;
        foreach (var candidate in ScreenDocuments.TagCandidates(value))
        {
            if (software.Tags.Find(candidate) is not { } tag) continue;
            return candidate == value && tag.Members.Count > 0 ? ScreenYaml.StructureTagKey : ScreenYaml.TagKey;
        }
        return software.HmiTextLists.Find(value) != null ? ScreenYaml.TextListKey : null;
    }

    // baseJsonText: the screen as last read, still matching the project - only what differs from
    // it is written (see HmiScreenConverter.ChangedSince). Without it every key is written.
    public WriteHmiScreenResult WriteHmiScreen(string hmiName, string screenName, string jsonText, bool deleteMissing = false, string? baseJsonText = null)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var screen = FindHmiScreenByName(software.Screens, software.ScreenGroups, screenName);
        if (screen == null)
        {
            return new WriteHmiScreenResult(false, 0, 0, 0, new[] { $"Screen '{screenName}' not found in HMI '{hmiName}'." });
        }

        JsonObject json;
        try
        {
            json = JsonNode.Parse(jsonText) as JsonObject ?? throw new FormatException("the top level must be a JSON object.");
        }
        catch (Exception ex)
        {
            return new WriteHmiScreenResult(false, 0, 0, 0, new[] { $"Invalid JSON: {ex.Message} Nothing was written." });
        }

        JsonObject? baseJson = null;
        try { if (baseJsonText != null) baseJson = JsonNode.Parse(baseJsonText) as JsonObject; }
        catch (JsonException) { /* no usable base: write everything */ }

        // The read left out what equals a fresh object's value: the change check needs those
        // defaults to see that a value set to its default is no change (sampled at read time,
        // normally still cached).
        Func<JsonObject, JsonObject?>? defaultsOf = null;
        if (baseJson != null)
        {
            (Type Type, string? ContainedType)? TypeOf(JsonObject node) =>
                node[ScreenJson.TypeKey]?.ToString() is not { } typeName ? (typeof(HmiScreen), null)
                : HmiScreenConverter.ResolveItemType(typeName) is { } type ? (type, node[ScreenJson.ContainedTypeKey]?.ToString())
                : null;
            var needed = new List<(Type, string?)> { (typeof(HmiScreen), null) };
            if (json[ScreenJson.ItemsKey] is JsonArray items)
                foreach (var node in items)
                    if (node is JsonObject item && TypeOf(item) is { } t) needed.Add(t);
            try { EnsureScreenDefaults(software, needed, NewScreenConverter(), _screenDefaults); } catch { /* no defaults: every difference counts */ }
            defaultsOf = node => TypeOf(node) is { } t && _screenDefaults.TryGetValue(DefaultsKey(software, t.Type, t.ContainedType), out var d) ? d : null;
        }

        var stats = NewScreenConverter().WriteScreen(screen, json, deleteMissing, baseJson, defaultsOf);
        var name = json[HmiScreenConverter.NameKey]?.ToString();
        if (name != null && !string.Equals(name, screen.Name, StringComparison.Ordinal))
            stats.Messages.Add($"\"name\" '{name}' ignored - use rename_hmi_screen to rename a screen.");
        var success = !stats.Messages.Any(m => m.StartsWith("FAILED", StringComparison.Ordinal));
        return new WriteHmiScreenResult(success, stats.Created, stats.Updated, stats.Deleted, stats.Messages);
    }

    public static string DescribeHmiItemType(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return "Screen item types (the \"type\" of an item): " + string.Join(", ", HmiScreenConverter.ItemTypes.Keys.OrderBy(k => k, StringComparer.Ordinal)) +
                   "\nPass one of these (or 'Screen' for the screen's own properties) to see its properties, events and dynamization options.";
        }
        if (string.Equals(typeName, "Screen", StringComparison.OrdinalIgnoreCase) || string.Equals(typeName, "HmiScreen", StringComparison.OrdinalIgnoreCase))
        {
            return HmiScreenConverter.Describe(typeof(HmiScreen));
        }
        var type = HmiScreenConverter.ResolveItemType(typeName!);
        return type == null
            ? $"Unknown item type '{typeName}'. Known types: {string.Join(", ", HmiScreenConverter.ItemTypes.Keys.OrderBy(k => k, StringComparer.Ordinal))}."
            : HmiScreenConverter.Describe(type);
    }

    // Samples defaults for every (type, ContainedType) not cached yet, in one go.
    private void EnsureScreenDefaults(HmiSoftware software, IEnumerable<(Type Type, string? ContainedType)> needed, HmiScreenConverter converter, Dictionary<string, JsonObject?> cache)
    {
        var missing = needed.Distinct().Where(n => !cache.ContainsKey(DefaultsKey(software, n.Type, n.ContainedType))).ToList();
        if (missing.Count == 0) return;

        try
        {
            WithScratchScreen(software, scratch =>
            {
                var index = 0;
                foreach (var (type, containedType) in missing)
                {
                    var key = DefaultsKey(software, type, containedType);
                    try
                    {
                        cache[key] = type == typeof(HmiScreen)
                            ? converter.SerializeScreenRaw(scratch)
                            : converter.SerializeItemRaw(HmiScreenConverter.CreateItem(scratch.ScreenItems, type, $"Default_{index++}", containedType));
                    }
                    catch
                    {
                        cache[key] = null;
                    }
                }
                return true;
            });
        }
        catch
        {
            // No defaults then: the read just shows every property.
        }
    }

    // Runs action against a throw-away screen. Wrapped in a transaction that is never committed,
    // so TIA Portal rolls everything back (and the screen is deleted explicitly as well, in case
    // exclusive access/transactions aren't available). Used to sample defaults and to inspect a
    // faceplate type's interface, which Openness only exposes on a placed instance.
    private T WithScratchScreen<T>(HmiSoftware software, Func<HmiScreen, T> action)
    {
        ExclusiveAccess? access = null;
        Transaction? transaction = null;
        try
        {
            access = _tiaPortal!.ExclusiveAccess("TiaMcp: inspecting WinCC Unified screen defaults");
            transaction = access.Transaction(_project!, "TiaMcp scratch screen");
        }
        catch
        {
            transaction?.Dispose();
            access?.Dispose();
            transaction = null;
            access = null;
        }

        HmiScreen? scratch = null;
        try
        {
            scratch = software.Screens.Create(ScratchScreenPrefix + Guid.NewGuid().ToString("N").Substring(0, 8));
            return action(scratch);
        }
        finally
        {
            try { scratch?.Delete(); } catch { }
            transaction?.Dispose();
            access?.Dispose();
        }
    }

    // ---- Project library ----

    public IReadOnlyList<LibraryTypeSummary> ListProjectLibraryTypes(string? nameFilter = null)
    {
        EnsureConnected();
        var result = new List<LibraryTypeSummary>();
        WalkLibraryTypes(_project!.ProjectLibrary.TypeFolder, "", nameFilter, result);
        return result;
    }

    private static void WalkLibraryTypes(LibraryTypeFolder folder, string path, string? nameFilter, List<LibraryTypeSummary> result)
    {
        foreach (LibraryType type in folder.Types)
        {
            if (!string.IsNullOrEmpty(nameFilter) && type.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var versions = type.Versions
                .Select(v => new LibraryTypeVersionInfo(v.VersionNumber.ToString(), v.IsDefault, v.State.ToString(), FaceplateContainedType(type.Name, v.VersionNumber)))
                .ToArray();
            result.Add(new LibraryTypeSummary(path, type.Name, type.GetType().Name, versions));
        }
        foreach (LibraryTypeUserFolder child in folder.Folders)
        {
            WalkLibraryTypes(child, string.IsNullOrEmpty(path) ? child.Name : $"{path}/{child.Name}", nameFilter, result);
        }
    }

    // The ContainedType string a faceplate container refers to its library type version by, as
    // read back from placed faceplates: "V<version>\<type name>", e.g. "V0.0.35\FP_Motor".
    private static string FaceplateContainedType(string typeName, Version version) => $"V{version}\\{typeName}";

    // Openness exposes a faceplate type's interface only on a placed container, so this places
    // one on a scratch screen (rolled back afterwards) and reads it from there.
    public FaceplateTypeResult ReadFaceplateType(string hmiName, string containedType)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        try
        {
            var converter = NewScreenConverter();
            return WithScratchScreen(software, scratch =>
            {
                var container = (HmiFaceplateContainer)HmiScreenConverter.CreateItem(scratch.ScreenItems, typeof(HmiFaceplateContainer), "Inspect", containedType);
                _screenDefaults[DefaultsKey(software, typeof(HmiFaceplateContainer), container.ContainedType)] = converter.SerializeItemRaw(container);
                var iface = container.Interface
                    .Select(p => new FaceplateInterfaceInfo(p.PropertyName, p.Value?.GetType().Name, p.Value is string text ? text : HmiScreenConverter.LeafToJson(p.Value)?.ToJsonString()))
                    .ToArray();
                var events = Enum.GetNames(typeof(HmiFaceplateContainerEventType)).Where(n => n != "None").ToArray();
                return new FaceplateTypeResult(true, container.ContainedType, iface, events, null);
            });
        }
        catch (Exception ex)
        {
            return new FaceplateTypeResult(false, containedType, Array.Empty<FaceplateInterfaceInfo>(), Array.Empty<string>(),
                $"{ex.Message} (ContainedType must name a faceplate type version in the project library, as list_library_types shows it, e.g. 'V1.0.0\\MyFaceplate'.)");
        }
    }
}
