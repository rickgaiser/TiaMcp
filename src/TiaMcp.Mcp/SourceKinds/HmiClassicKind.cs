using TiaMcp.Openness;
using static TiaMcp.Mcp.SourceTree;

namespace TiaMcp.Mcp;

// Classic WinCC (Comfort/Advanced/RT Advanced) objects. They have no typed model in Openness, only
// an XML export. Screens, templates and pop-ups are converted from and to that XML as YAML in the
// style of the Unified screens, in a folder per screen (see ScreenYaml.Classic.cs), with the XML as
// the raw format; the others are in the tree as that XML. Graphic lists are left out: exporting
// one crashes TIA Portal V21.
internal sealed class HmiClassicKind : ISourceKind
{
    // In write order: text lists, tag tables, templates and pop-ups, then screens.
    public static readonly HmiClassicKind TextList = new("HMI text list", "Text lists", HmiClassicKinds.TextList);
    public static readonly HmiClassicKind TagTable = new("HMI tag table", "HMI tags", HmiClassicKinds.TagTable);
    public static readonly HmiClassicKind ScreenTemplate = new("HMI screen template", "Screen templates", HmiClassicKinds.ScreenTemplate);
    public static readonly HmiClassicKind PopupScreen = new("HMI pop-up screen", "Pop-up screens", HmiClassicKinds.PopupScreen);
    public static readonly HmiClassicKind Screen = new("HMI screen", "Screens", HmiClassicKinds.Screen);

    // The kind as HmiClassicKinds (and so TiaConnection) names it.
    private readonly string _classicKind;

    private HmiClassicKind(string name, string section, string classicKind)
    {
        Name = name;
        Section = section;
        _classicKind = classicKind;
        Formats = HmiClassicKinds.IsScreen(classicKind) ? new[] { SourceFormat.HmiYml, SourceFormat.Xml } : new[] { SourceFormat.Xml };
    }

    public string Name { get; }
    public string Section { get; }
    public DeviceFamily Family => DeviceFamily.HmiClassic;
    public string? FixedName => null;
    public bool XmlNeedsCompile => false;
    public MarkTarget? MarkTarget => null;
    public IReadOnlyList<string> Formats { get; }

    public async Task<IReadOnlyList<ListedEntry>> List(TiaSession session, string hmi) =>
        (await session.ListHmiClassicObjectsAsync(hmi))
            .Where(o => o.Kind == _classicKind)
            .OrderBy(o => Label(o.FolderPath, o.Name), StringComparer.OrdinalIgnoreCase)
            .Select(o => new ListedEntry(o.FolderPath, o.Name, Describe(Name, o.FolderPath, o.Name), Formats))
            .ToList();

    public async Task Export(TiaSession session, string hmi, Func<string, string, IReadOnlyCollection<string>?> formats, ExportOptions options, List<ExportedItem> items, ExportingItem? exporting)
    {
        // The YAML is made from an export without default values, the raw XML is one with them.
        var found = new Dictionary<(string Folder, string Name), ExportedItem>();
        ExportedItem Item(HmiClassicObjectXml o)
        {
            if (found.TryGetValue((o.FolderPath, o.Name), out var item)) return item;
            item = new ExportedItem(hmi, Name, o.FolderPath, o.Name, new List<(string, string, bool)>(), o.Xml == null ? o.Error ?? "export failed" : null, Formats);
            found[(o.FolderPath, o.Name)] = item;
            items.Add(item);
            return item;
        }
        bool Wants(string folder, string name, string format) =>
            formats(folder, name) is { } wanted && (wanted.Contains(format) || !wanted.Any(Formats.Contains) && Formats[0] == format);

        // What can't be converted is read as XML after all.
        var onlyXml = new HashSet<(string Folder, string Name)>();
        // Only the export with default values can tell for sure that objects are missing.
        var maybeIncomplete = new HashSet<(string Folder, string Name)>();
        if (Formats.Contains(SourceFormat.HmiYml))
        {
            foreach (var o in await session.ReadHmiClassicObjectsAsync(hmi, (kind, folder, name) => kind == _classicKind && Wants(folder, name, SourceFormat.HmiYml), exporting, withDefaults: false))
            {
                var item = Item(o);
                if (o.Xml == null) continue;
                if (ScreenYaml.MissingTabNumbers(o.Xml).Count > 0) maybeIncomplete.Add((o.FolderPath, o.Name));
                try
                {
                    var folder = ItemFolder(ItemDir(hmi, Name, o.FolderPath), o.Name);
                    item.Files.AddRange(ScreenYaml.FromXml(o.Xml, Sanitize(o.Name)).Files.Select(f => ($"{folder}/{f.Name}", f.Content, false)));
                }
                catch (FormatException ex)
                {
                    item.Notes.Add($"its YAML, so it has the raw .xml: {ex.Message}");
                    onlyXml.Add((o.FolderPath, o.Name));
                }
            }
        }
        foreach (var o in await session.ReadHmiClassicObjectsAsync(hmi, (kind, folder, name) => kind == _classicKind && (Wants(folder, name, SourceFormat.Xml) || onlyXml.Contains((folder, name)) || maybeIncomplete.Contains((folder, name))), exporting))
        {
            var item = Item(o);
            if (o.Xml == null || !item.Ok) continue;
            if (HmiClassicKinds.IsScreen(_classicKind) && ScreenYaml.MissingTabNumbers(o.Xml) is { Count: > 0 } missing)
                item.Notes.Add($"{Hidden(missing)}. write_source_tree refuses to overwrite it: that would delete them");
            if (Wants(o.FolderPath, o.Name, SourceFormat.Xml) || onlyXml.Contains((o.FolderPath, o.Name)))
                item.Files.Add((MainFile(ItemDir(hmi, Name, o.FolderPath), o.Name, SourceFormat.Xml), o.Xml, false));
        }
    }

    // A screen's number is checked against the other screens before the import (a duplicate makes
    // TIA Portal V21 terminate itself); write_source_tree resets the numbers it caches once per write.
    public async Task<WriteLog> Write(WriteContext context, IReadOnlyList<ImportListItem> items)
    {
        var log = new WriteLog();
        var objects = (await context.Session.ListHmiClassicObjectsAsync(context.Device)).Where(o => o.Kind == _classicKind).ToList();
        var existing = new HashSet<string>(objects.Select(o => o.Name), StringComparer.Ordinal);
        var folders = objects.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().FolderPath, StringComparer.OrdinalIgnoreCase);

        // An import replaces the whole screen, so it deletes the objects the export leaves out.
        var incomplete = new Dictionary<string, string>(StringComparer.Ordinal);
        if (HmiClassicKinds.IsScreen(_classicKind) && context.OverwriteExisting)
        {
            var names = new HashSet<string>(items.Select(i => i.ItemName).Where(existing.Contains), StringComparer.Ordinal);
            if (names.Count > 0)
                foreach (var o in await context.Session.ReadHmiClassicObjectsAsync(context.Device, (kind, _, name) => kind == _classicKind && names.Contains(name)))
                    if (o.Xml != null && ScreenYaml.MissingTabNumbers(o.Xml) is { Count: > 0 } missing) incomplete[o.Name] = Hidden(missing);
        }

        foreach (var item in items)
        {
            var label = Describe(Name, item.GroupPath, item.ItemName) + (Formats.Count > 1 ? FromXml(item) : "");
            var xml = item.Format == SourceFormat.HmiYml ? ReadYaml(context, item, label, log) : ReadXml(context, this, item, log);
            if (xml == null) continue;
            if (HmiClassicKinds.IsScreen(_classicKind) && Contradiction(xml) is { } contradiction)
            {
                log.Failed.Add($"{label}: nothing was written, it would make TIA Portal terminate itself - {contradiction}");
                continue;
            }

            // A second object with the same name makes TIA Portal V21 terminate itself too.
            if (folders.TryGetValue(item.ItemName, out var folder) && ItemDir(context.Device, Name, folder) != ItemDir(context.Device, Name, item.GroupPath))
            {
                log.Failed.Add($"{label}: nothing was written, the HMI already has it as {Describe(Name, folder, item.ItemName)}, and a name can be used once. Give it another name, or move it in TIA Portal.");
                continue;
            }

            var exists = existing.Contains(item.ItemName);
            if (exists && !context.OverwriteExisting) { log.Skipped.Add($"{label} - already exists, overwriteExisting=false"); continue; }
            if (!exists && !context.CreateMissing) { log.Skipped.Add($"{label} - does not exist, createMissing=false"); continue; }
            if (exists && incomplete.TryGetValue(item.ItemName, out var hidden))
            {
                log.Failed.Add($"{label}: nothing was written, it would delete objects from the screen - it has {hidden}. Change this screen in TIA Portal.");
                continue;
            }
            if (context.DryRun) { (exists ? log.Updated : log.Created).Add($"{label} (dry run)"); continue; }

            var result = await context.Session.WriteHmiClassicObjectAsync(context.Device, _classicKind, item.GroupPath, item.ItemName, xml, create: !exists);
            if (!result.Success) { log.Failed.Add($"{label}: {result.Error}"); continue; }
            (exists ? log.Updated : log.Created).Add(label);
            existing.Add(item.ItemName);
            folders[item.ItemName] = item.GroupPath;
            context.Written.Add(item);
        }
        return log;
    }

    private static string Hidden(IReadOnlyList<int> missing) =>
        $"{missing.Count} object(s) that TIA Portal doesn't export, such as a trend or alarm view (tab order number {string.Join(", ", missing.Take(10))})";

    private static string? Contradiction(string xml)
    {
        try { return ScreenYaml.FindContradiction(xml); }
        catch (FormatException) { return null; } // not XML: the import says so
    }

    // The XML of a screen's YAML files, or null after logging what is wrong with them.
    private string? ReadYaml(WriteContext context, ImportListItem item, string label, WriteLog log)
    {
        var files = ScreenFiles(context.Root, ItemDir(context.Device, Name, item.GroupPath), item.ItemName)
            .Select(f => (Path.GetFileName(f), File.ReadAllText(Path.Combine(context.Root, f)))).ToList();
        if (ScreenDocuments.Check(Sanitize(item.ItemName), item.ItemName, files) is { } problem)
        {
            log.Failed.Add($"{label}: {problem}. Nothing was written.");
            return null;
        }
        try { return ScreenYaml.ToXml(files); }
        catch (FormatException ex)
        {
            log.Failed.Add($"{label}: {ex.Message}. Nothing was written.");
            return null;
        }
    }
}
