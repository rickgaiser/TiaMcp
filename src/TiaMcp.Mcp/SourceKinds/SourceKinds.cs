using System.Text.RegularExpressions;

namespace TiaMcp.Mcp;

/// <summary>The registered kind handlers. Adding an object type means adding a handler here.</summary>
internal static class SourceKinds
{
    // Per family in write order - what an item references is written before it: tags can be
    // UDT-typed, and blocks reference both UDTs and tags (a block imported before what it
    // references fails to import); the PLC alarm text lists' messages belong to the alarms the
    // blocks define; watch tables refer to tags and blocks. An HMI's screens use its tags (a classic HMI's also its text lists, VB scripts, templates and
    // pop-ups; a Unified HMI's also its text lists), and Unified alarms their alarm classes.
    public static IReadOnlyList<ISourceKind> All { get; } = new ISourceKind[]
    {
        new UdtKind(),
        new PlcTagTableKind(),
        new BlockKind(),
        new PlcAlarmTextListKind(),
        WatchTableKind.Watch,
        WatchTableKind.Force,

        new HmiTagTableKind(),
        new HmiTextListKind(),
        new HmiScreenKind(),
        new HmiGlobalScriptKind(),
        HmiAlarmsKind.Classes,
        HmiAlarmsKind.Discrete,
        HmiAlarmsKind.Analog,

        HmiClassicKind.TextList,
        HmiClassicKind.TagTable,
        new HmiVbScriptKind(),
        HmiClassicKind.ScreenTemplate,
        HmiClassicKind.PopupScreen,
        HmiClassicKind.Screen,

        new HardwareKind(),
    };

    // The order of list_project and _export_summary.txt, which differs from the write order.
    private static readonly string[] ListOrder = { "block", "tag table", "udt", "alarm text list", "watch table", "force table", "HMI tag table", "HMI text list", "HMI screen template", "HMI pop-up screen", "HMI screen", "HMI VB script", "HMI global script module", "HMI DiscreteAlarms", "HMI AnalogAlarms", "HMI AlarmClasses", "hardware configuration" };

    public static IEnumerable<ISourceKind> Of(DeviceFamily family) => All.Where(k => k.Family == family);

    // By name only: the kinds that share a name (classic and Unified HMI tag tables) share their
    // section and files too.
    public static ISourceKind? Find(string name) => All.FirstOrDefault(k => k.Name == name);

    // For an item of a device: classic and Unified HMI screens and tag tables share their name, but
    // not their formats. Without a (known) family, the first kind of that name.
    public static ISourceKind? Find(string name, DeviceFamily? family) =>
        All.FirstOrDefault(k => k.Name == name && k.Family == family) ?? Find(name);

    public static bool IsFixed(string name) => Find(name)?.FixedName != null;

    public static int ListIndex(string name) => Array.IndexOf(ListOrder, name);

    // An item line as list_project and _export_summary.txt show it, with an optional status:
    // "OK     block 'Group/Name' [SCL]", "tag table 'Name'", "HMI DiscreteAlarms".
    public static Regex ListedItem { get; } = BuildListedItem();

    private static Regex BuildListedItem()
    {
        // Longest first, so "HMI screen template" isn't read as "HMI screen".
        string Alternatives(bool isFixed) => string.Join("|", All.Where(k => (k.FixedName != null) == isFixed)
            .Select(k => k.Name).Distinct().OrderByDescending(n => n.Length).Select(Regex.Escape));
        return new Regex($@"^(?:(?<status>OK|FAILED|STALE)\s+)?(?:(?<kind>{Alternatives(true)})\b|(?<kind>{Alternatives(false)}) '(?<label>[^']*)')", RegexOptions.Compiled);
    }
}
