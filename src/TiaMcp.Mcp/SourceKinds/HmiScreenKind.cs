using TiaMcp.Openness;
using static TiaMcp.Mcp.SourceTree;

namespace TiaMcp.Mcp;

// WinCC Unified screens: a folder per screen with its YAML, text, font and script files (see
// ScreenDocuments). From TIA Portal V21.1 those are TIA Portal's own export and import; V21 has
// none, so there they are made from and written to the object model (see ScreenYaml). The raw
// format is that object model as JSON (see HmiScreenConverter and ScreenJson).
// Classic WinCC screens share the kind name and folder, but are an HmiClassicKind.
internal sealed class HmiScreenKind : ISourceKind
{
    public string Name => "HMI screen";
    public string Section => "Screens";
    public DeviceFamily Family => DeviceFamily.HmiUnified;
    public string? FixedName => null;
    public bool XmlNeedsCompile => false;
    public MarkTarget? MarkTarget => Openness.MarkTarget.HmiScreen;
    public IReadOnlyList<string> Formats { get; } = new[] { SourceFormat.HmiYml, SourceFormat.Json };

    public async Task<IReadOnlyList<ListedEntry>> List(TiaSession session, string hmi)
    {
        var screens = await session.ListHmiScreensAsync(hmi);
        var entries = screens.Select(s => new ListedEntry(s.GroupPath, s.Name, Describe(Name, s.GroupPath, s.Name), Formats)).ToList();
        entries.AddRange(EmptyGroups(screens.Select(s => s.GroupPath), await session.ListHmiScreenGroupsAsync(hmi))
            .Select(g => new ListedEntry(g, "", $"HMI screen group '{g}' (empty)", Array.Empty<string>(), isItem: false)));
        return entries;
    }

    public async Task Export(TiaSession session, string hmi, Func<string, string, IReadOnlyCollection<string>?> formats, ExportOptions options, List<ExportedItem> items, ExportingItem? exporting)
    {
        var screens = (await session.ListHmiScreensAsync(hmi)).Select(s => (Screen: s, Formats: formats(s.GroupPath, s.Name))).Where(s => s.Formats != null).ToList();
        foreach (var (entry, i) in screens.Select((s, i) => (s, i)))
        {
            var screen = entry.Screen;
            exporting?.Invoke(i + 1, screens.Count, screen.GroupPath, screen.Name);

            var wanted = entry.Formats!.Where(Formats.Contains).ToList();
            if (wanted.Count == 0) wanted.Add(Formats[0]);
            var dir = ItemDir(hmi, Name, screen.GroupPath);
            var files = new List<(string, string, bool)>();
            IReadOnlyList<string> notes = Array.Empty<string>();
            string? error = null;
            if (wanted.Contains(SourceFormat.HmiYml))
            {
                ExportResult result;
                if (session.HasHmiScreenDocuments) result = await session.ExportHmiScreenAsync(hmi, screen.Name, Sanitize(screen.Name));
                else (result, notes) = await session.BuildHmiScreenDocumentsAsync(hmi, screen.Name, Sanitize(screen.Name));
                if (result.Success) files.AddRange(result.Documents.Select(d => ($"{ItemFolder(dir, screen.Name)}/{d.FileName}", d.Content, false)));
                else error = result.Error ?? "export failed";
            }
            if (error == null && wanted.Contains(SourceFormat.Json))
            {
                var result = await session.ReadHmiScreenAsync(hmi, screen.Name);
                if (result.Success) files.Add((MainFile(dir, screen.Name, SourceFormat.Json), result.Json!, false));
                else error = result.Error ?? "export failed";
            }
            if (error != null) files.Clear();
            var item = new ExportedItem(hmi, Name, screen.GroupPath, screen.Name, files, error, Formats);
            item.Notes.AddRange(notes);
            items.Add(item);
        }
    }

    public async Task<WriteLog> Write(WriteContext context, IReadOnlyList<ImportListItem> items)
    {
        var log = new WriteLog();
        var session = context.Session;
        var hmi = context.Device;
        var existingScreens = (await session.ListHmiScreensAsync(hmi)).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ensuredGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var index = 0;
        foreach (var item in items)
        {
            index++;
            var label = Describe(Name, item.GroupPath, item.ItemName);
            if (item.Format == null)
            {
                var dir = ItemDir(hmi, Name, item.GroupPath);
                log.Failed.Add($"{label}: no file found at {string.Join(" or ", Formats.Select(f => MainFile(dir, item.ItemName, f)))}");
                continue;
            }

            var exists = existingScreens.Contains(item.ItemName);
            if (exists && !context.OverwriteExisting) { log.Skipped.Add($"{label} - already exists, overwriteExisting=false"); continue; }
            if (!exists && !context.CreateMissing) { log.Skipped.Add($"{label} - does not exist, createMissing=false"); continue; }

            var documents = item.Format == SourceFormat.HmiYml ? ReadDocuments(context, item) : null;
            if (documents != null && ScreenDocuments.Check(Sanitize(item.ItemName), item.ItemName, documents.Select(d => (d.FileName, d.Content)).ToList()) is { } problem)
            {
                log.Failed.Add($"{label}: {problem}. Nothing was written.");
                continue;
            }
            if (context.DryRun) { (exists ? log.Updated : log.Created).Add($"{label} (dry run)"); continue; }
            if (context.Progress.Cancelled) { log.Skipped.Add($"{label} - not written, the call was cancelled"); continue; }
            context.Progress.Item($"{hmi}: {Name}", index, items.Count, Label(item.GroupPath, item.ItemName));

            if (!exists)
                await EnsureGroupPath(item.GroupPath, path => session.HmiScreenGroupExistsAsync(hmi, path), (parent, segment) => session.CreateHmiScreenGroupAsync(hmi, parent, segment), ensuredGroups);
            var written = documents != null
                ? await WriteDocuments(context, item, documents, label, exists, log)
                : await WriteJson(context, item, label, exists, log);
            if (written) existingScreens.Add(item.ItemName);
        }

        return log;
    }

    private IReadOnlyList<BlockDocument> ReadDocuments(WriteContext context, ImportListItem item) =>
        ScreenFiles(context.Root, ItemDir(context.Device, Name, item.GroupPath), item.ItemName)
            .Select(f => new BlockDocument(Path.GetFileName(f), File.ReadAllText(Path.Combine(context.Root, f)))).ToList();

    // From V21.1 TIA Portal replaces the screen with what the files hold, or refuses them and leaves
    // it as it is. For V21 the differences go to the object model, which can partly fail.
    private static async Task<bool> WriteDocuments(WriteContext context, ImportListItem item, IReadOnlyList<BlockDocument> documents, string label, bool exists, WriteLog log)
    {
        var native = context.Session.HasHmiScreenDocuments;
        if (native)
        {
            var result = await context.Session.ImportHmiScreenAsync(context.Device, item.GroupPath, item.ItemName, Sanitize(item.ItemName), documents);
            if (!result.Success) { log.Failed.Add($"{label}: {result.Error}"); return false; }
            (exists ? log.Updated : log.Created).Add(label);
        }
        else
        {
            var result = await context.Session.WriteHmiScreenDocumentsAsync(context.Device, item.GroupPath, item.ItemName, Sanitize(item.ItemName), documents);
            var counts = exists ? $"{result.Created} item(s) created, {result.Updated} changed, {result.Deleted} deleted" : $"{result.Created} item(s)";
            var warnings = result.Messages.Where(m => m.StartsWith("WARNING ")).Select(m => m.Substring(8)).ToList();
            if (warnings.Count > 0) log.Notes.Add($"WARNING {label}: {string.Join(" | ", warnings.Take(10))}{(warnings.Count > 10 ? $" | and {warnings.Count - 10} more" : "")}");
            if (!result.Success)
            {
                // Partly applied: the file keeps the edit (see WriteContext.Touched).
                if (!result.Messages.Any(m => m.EndsWith("Nothing was written."))) context.Touched.Add(item);
                log.Failed.Add($"{label}: {counts}, but: {string.Join(" | ", result.Messages.Where(m => !m.StartsWith("WARNING ")))}");
                return false;
            }
            (exists ? log.Updated : log.Created).Add($"{label} ({counts})");
        }
        context.Written.Add(item);

        var main = documents.First(d => d.FileName.EndsWith(ScreenDocuments.MainSuffix, StringComparison.OrdinalIgnoreCase)).Content;
        var unknown = await context.Session.FindUnknownHmiTagsAsync(context.Device, ScreenDocuments.Tags(main));
        if (unknown.Count > 0)
            log.Notes.Add($"WARNING {label} uses {unknown.Count} HMI tag(s) that don't exist: {FirstOf(unknown)}. TIA Portal imports that without an error.");
        // The object model already names those itself.
        if (!native) return true;
        var dropped = await context.Session.FindUnknownHmiPropertiesAsync(main);
        if (dropped.Count > 0)
            log.Notes.Add($"WARNING {label} sets {dropped.Count} property(s) its objects don't have: {FirstOf(dropped)}. TIA Portal leaves those out without an error; describe_hmi_item_type lists the names.");
        return true;
    }

    private static string FirstOf(IReadOnlyList<string> names) => string.Join(", ", names.Take(10)) + (names.Count > 10 ? ", ..." : "");

    // Items are matched by name; in a working copy, items that the file no longer has are deleted.
    // With a baseline (see WriteContext.Baseline) only what changed since the read is written: a
    // whole screen goes property by property through Openness, which takes minutes for a large one.
    private async Task<bool> WriteJson(WriteContext context, ImportListItem item, string label, bool exists, WriteLog log)
    {
        var session = context.Session;
        var path = MainFile(ItemDir(context.Device, Name, item.GroupPath), item.ItemName, SourceFormat.Json);
        if (!exists)
        {
            var createResult = await session.CreateHmiScreenAsync(context.Device, item.GroupPath, item.ItemName);
            if (!createResult.Success) { log.Failed.Add($"{label}: {createResult.Error}"); return false; }
        }

        var baseJson = exists ? ReadBase(context, path) : null;
        var result = await session.WriteHmiScreenAsync(context.Device, item.ItemName, File.ReadAllText(Path.Combine(context.Root, path)), context.WorkingCopy, baseJson);
        var counts = !exists ? $"{result.Created} item(s)" : $"{result.Created} item(s) created, {result.Updated} {(baseJson == null ? "written" : "changed")}, {result.Deleted} deleted";
        if (result.Success)
        {
            (exists ? log.Updated : log.Created).Add($"{label} ({counts})");
            context.Written.Add(item);
        }
        else
        {
            // Partly applied: the file keeps the edit (see WriteContext.Touched).
            if (!exists || result.Created + result.Updated + result.Deleted > 0) context.Touched.Add(item);
            var errors = result.Messages.Where(m => m.StartsWith("FAILED") || m.StartsWith("Invalid JSON")).ToList();
            log.Failed.Add($"{label}{(exists ? "" : " (created)")}: {counts}, but: {string.Join(" | ", errors.Count > 0 ? errors : result.Messages)}");
        }
        return true;
    }
}
