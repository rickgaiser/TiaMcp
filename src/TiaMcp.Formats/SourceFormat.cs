namespace TiaMcp.Formats;

/// <summary>
/// The file formats an item can be read and written in, as list_project, the manifest and the
/// read calls name them. A kind's own format comes first; "xml" is the raw Openness export.
/// </summary>
public static class SourceFormat
{
    // TIA Portal's document format: '.s7dcl' plus '.s7res' (blocks, UDTs).
    public const string S7dcl = "s7dcl";

    // GRAPH blocks, converted from the raw XML (see GraphConverter).
    public const string GraphIL = "graph.il";

    // Whole-block STL, TIA Portal's 'Generate source' text.
    public const string Awl = "awl";

    // WinCC Unified global script modules, as exported by Openness.
    public const string Js = "js";

    // Classic WinCC VB scripts: the script's code, taken from (and written into) its raw XML
    // (see VbScriptXml).
    public const string Vbs = "vbs";

    // Tables, converted from the raw XML or the object model.
    public const string Csv = "csv";

    // WinCC Unified screens as TIA Portal V21.1 exports them: a '.screen.hmi.yml' with its text,
    // font and script files, in a folder per screen (see ScreenDocuments, and ScreenYaml for V21).
    public const string HmiYml = "hmi.yml";

    // The hardware configuration as TIA Portal V21.1 exports it: a '.yml' with its '.tia.lock.json'
    // (see HardwareYaml).
    public const string Yml = "yml";

    // WinCC Unified screens, raw: JSON built from the Openness object model (see ScreenJson).
    public const string Json = "json";

    // The raw SimaticML export, as Openness writes and imports it (without DocumentInfo).
    public const string Xml = "xml";

    public static readonly IReadOnlyList<string> All = new[] { S7dcl, GraphIL, Awl, Js, Vbs, Csv, HmiYml, Yml, Json, Xml };

    // The file extension of a format's main file.
    public static string Extension(string format) => format == HmiYml ? ScreenDocuments.MainSuffix : "." + format;

    // Whether an item in this format has a folder of its own, named after it, for its files.
    public static bool HasItemFolder(string format) => format == HmiYml;
}
