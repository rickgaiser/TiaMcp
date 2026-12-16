using System.Text.RegularExpressions;
using TiaMcp.Openness;

namespace TiaMcp.Mcp;

// The project's hardware configuration, as TIA Portal V21.1 exports it: one fixed file for the whole
// project, 'Devices & networks/Hardware.yml' (see HardwareYaml), with TIA Portal's names in a
// .tia.lock.json and the devices it doesn't support in a .skipped.txt. It is the only item of a
// "device" of its own, which is there only when TIA Portal has the export.
internal sealed class HardwareKind : ISourceKind
{
    // As TIA Portal's project tree names it; also the folder in the source tree.
    public const string DeviceName = "Devices & networks";

    public const string KindName = "hardware configuration";
    public const string NeedsV21_1 = "TIA Portal gives access to the hardware configuration from V21.1 on; open the project in V21.1 or later";

    public string Name => KindName;
    public string Section => "";
    public DeviceFamily Family => DeviceFamily.Project;
    public string? FixedName => "Hardware";
    public bool XmlNeedsCompile => false;
    public MarkTarget? MarkTarget => null;
    public IReadOnlyList<string> Formats { get; } = new[] { SourceFormat.Yml };

    public Task<IReadOnlyList<ListedEntry>> List(TiaSession session, string device) =>
        Task.FromResult<IReadOnlyList<ListedEntry>>(new[] { new ListedEntry("", FixedName!, Name, Formats) });

    public async Task Export(TiaSession session, string device, Func<string, string, IReadOnlyCollection<string>?> formats, ExportOptions options, List<ExportedItem> items, ExportingItem? exporting)
    {
        if (formats("", "") == null) return;
        exporting?.Invoke(1, 1, "", "");
        var files = new List<(string Path, string Content, bool Bom)>();
        var export = await session.ExportHardwareAsync();
        if (export.Error != null)
        {
            items.Add(new ExportedItem(device, Name, "", "", files, export.Error, Formats));
            return;
        }

        files.Add((MainPath, export.Yaml, false));
        files.Add((LockPath, export.Lock, false));
        if (export.Skipped.Count > 0) files.Add((SkippedPath, HardwareYaml.FormatSkipped(export.Skipped, export.DeviceCount), false));
        var item = new ExportedItem(device, Name, "", "", files, null, Formats);
        if (export.Skipped.Count > 0)
        {
            item.Notes.Add($"{export.Skipped.Count} of {export.DeviceCount} devices, which TIA Portal's export doesn't support ({string.Join(", ", export.Skipped.Take(5).Select(d => d.Name))}" +
                           $"{(export.Skipped.Count > 5 ? ", ..." : "")}; {SkippedPath} lists them with the reason)");
        }
        items.Add(item);
    }

    // Only changed values are written, all of them or none: TIA Portal's own import takes nothing
    // but an empty project.
    public async Task<WriteLog> Write(WriteContext context, IReadOnlyList<ImportListItem> items)
    {
        var log = new WriteLog();
        var file = Path.Combine(context.Root, MainPath);
        if (!File.Exists(file)) { log.Failed.Add($"{Name}: no .yml file found at {file}"); return log; }
        if (!context.OverwriteExisting) { log.Skipped.Add($"{Name} - already exists, overwriteExisting=false"); return log; }

        // The project still matches the last read, or it is exported now to compare with.
        var (current, names) = (SourceTree.ReadBase(context, MainPath), SourceTree.ReadBase(context, LockPath));
        if (current == null || names == null)
        {
            var export = await context.Session.ExportHardwareAsync();
            if (export.Error != null) { log.Failed.Add($"{Name}: {export.Error}"); return log; }
            (current, names) = (export.Yaml, export.Lock);
        }

        HardwareDiff diff;
        try { diff = HardwareYaml.Compare(current, names, File.ReadAllText(file)); }
        catch (FormatException ex) { log.Failed.Add($"{Name}: {ex.Message}"); return log; }
        if (diff.Refused.Count > 0)
        {
            log.Failed.AddRange(diff.Refused.Select(r => $"{Name}: {r}"));
            log.Notes.Add($"{Name}: nothing was written. Only values can be changed in it: parameters, IPv4 addresses, PROFINET device names and I/O addresses.");
            return log;
        }
        if (diff.Changes.Count == 0)
        {
            log.Notes.Add($"{Name}: the project already has every value in the file.");
            if (!context.DryRun) context.Written.AddRange(items);
            return log;
        }

        var result = await context.Session.WriteHardwareAsync(diff.Changes, context.DryRun);
        if (!result.Success)
        {
            log.Failed.AddRange(result.Failed.Select(f => $"{Name}: {Regex.Replace(f, @"\s+", " ")}"));
            log.Notes.Add($"{Name}: none of its {diff.Changes.Count} changed value(s) {(context.DryRun ? "would be" : "was")} written, as they are written all or none.");
            return log;
        }
        log.Updated.AddRange(diff.Changes.Select(c => $"{Name}: {c.Describe()}{(context.DryRun ? " (dry run)" : "")}"));
        if (diff.Changes.Any(c => c.Kind is HardwareValueKind.InputAddress or HardwareValueKind.OutputAddress))
            log.Notes.Add("I/O addresses changed: PLC tags keep their address, so change those of the moved I/O too (PLC tags/*.csv).");
        if (!context.DryRun)
        {
            log.Notes.Add("Compile the hardware in TIA Portal to check it: TIA Portal takes some wrong values without an error, such as a PROFINET device number that is used twice, and the compile tool compiles software only.");
            context.Written.AddRange(items);
        }
        return log;
    }

    private static string Dir => SourceTree.DirName(DeviceName);
    private string MainPath => $"{Dir}/{FixedName}{SourceFormat.Extension(SourceFormat.Yml)}";
    private string LockPath => $"{Dir}/{FixedName}{HardwareYaml.LockSuffix}";
    private string SkippedPath => $"{Dir}/{FixedName}{HardwareYaml.SkippedSuffix}";
}
