using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TiaMcp.Openness;
using static TiaMcp.Mcp.SourceTree;

namespace TiaMcp.Mcp;

[McpServerToolType]
public sealed partial class TiaTools
{
    private readonly TiaSession _session;

    // Notes of the last ExportItems for the read result (e.g. graphic lists that are skipped).
    private readonly List<string> _exportNotes = new();

    public TiaTools(TiaSession session)
    {
        _session = session;
    }

    /// <summary>
    /// The MCP SDK's default unhandled-exception path collapses any thrown exception into
    /// a generic "An error occurred invoking 'X'." with no detail, which is useless for an
    /// AI (or a person) trying to diagnose what actually went wrong - e.g. an unknown/stale
    /// plcName, or two concurrent tool calls racing on the same underlying Openness session.
    /// Every tool method below is wrapped in this so the real exception message and type
    /// always come back in the tool result text instead of being swallowed.
    ///
    /// First the connection is restored when TIA Portal closed and reopened the project (a
    /// Multiuser check-in or refresh, another Openness client) or this server restarted since
    /// tia_connect; the result then says so.
    /// </summary>
    private async Task<string> Safe(Func<Task<string>> action)
    {
        string? note = null;
        try { note = await _session.RestoreAsync(); }
        catch (Exception ex) { note = $"The connection to TIA Portal could not be checked: {ex.Message}"; }
        var result = await Guarded(action);
        return note == null ? result : $"{note}\n{result}";
    }

    // As Safe, without restoring the connection first: for the tools that make or inspect it.
    private static async Task<string> Guarded(Func<Task<string>> action)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
        {
            // See ProgressLog: a call is only stopped before it changes the project or the tree.
            return "Cancelled - nothing was changed.";
        }
        catch (Exception ex)
        {
            return $"ERROR ({ex.GetType().Name}): {ex.Message}";
        }
    }

    [McpServerTool(Name = "tia_connect")]
    [Description("Attach to a running TIA Portal instance. With no arguments, attaches to the open project or Multiuser local session. With more than one TIA Portal instance running, it picks the instance by the project each one has open: the one that has projectPath open (else the one with no project, to open it in), or without projectPath the only one with a project open. When that isn't clear it lists the instances and their projects instead of attaching to any of them (attaching is what triggers Openness's 'allow connection' dialog) - call it again with processId. Pass projectPath to open a specific .apXX project or .alsXX local session, or to match it if already open. With no TIA Portal running, startPortal=true starts the TIA Portal GUI and opens projectPath in it. Call this again if a PLC/device was renamed in the GUI or a tool starts reporting an unknown plcName - the PLC name index is only built at connect time. Not needed when TIA Portal closed and reopened the project (a Multiuser check-in or refresh) or this server restarted: the next tool attaches to the same project again by itself, if it is still open.")]
    public Task<string> Connect(
        [Description("Optional full path to a .apXX project file or .alsXX Multiuser local session to open. Omit to use whatever project or local session is already open in TIA Portal.")] string? projectPath = null,
        [Description("Optional process id (PID) of the TIA Portal instance to attach to, from list_tia_instances. Only needed when tia_connect can't tell which instance is meant.")] int? processId = null,
        [Description("Start the TIA Portal GUI when none is running, and open projectPath in it (required then). It runs on its own: it stays open when this server stops. Takes a minute or two. Default false.")] bool startPortal = false,
        [Description("Lift the block on block writes left by a failed F-block import - only when the project was saved since (its orphaned cross-references then stay in the project for good). Default false.")] bool releaseFailedImportBlock = false) => Guarded(async () =>
    {
        var result = await _session.ConnectAsync(projectPath, processId, startPortal);
        if (!result.Success)
        {
            return $"Connect failed: {result.Error}" + (result.Error?.Contains(OpennessGroup) == true ? $"\n{OpennessGroupHint}" : "");
        }
        var text = (result.ProjectPath == null
            ? $"Connected to project '{result.ProjectName}'."
            : $"Connected to project '{result.ProjectName}' at {result.ProjectPath}.") +
            $"\n{OpennessAssemblyResolver.Selected.Describe()}";
        if (releaseFailedImportBlock)
        {
            var released = await _session.ReleaseFailedImportBlockAsync();
            return text + (released == null ? "\nNo failed-import block was set."
                : $"\nReleased the block left by the failed import of '{released}'. Its orphaned cross-references stay in the project.");
        }
        var blocked = await _session.FailedImportBlockAsync();
        return blocked == null ? text
            : text + $"\nBLOCKED: the F-block import of '{blocked}' failed in this project state - block writes are refused until the project was closed without saving and reopened. If it was saved since, releaseFailedImportBlock=true lifts the block (the orphans stay).";
    });

    [McpServerTool(Name = "list_tia_instances")]
    [Description("List running TIA Portal instances without attaching to any of them (no Openness 'allow connection' prompt): per process id the project or Multiuser local session it has open, whether it has a GUI, and how many Openness clients (other agent sessions, scripts, this server) are attached to it. Pass a process id to tia_connect's processId when tia_connect can't tell which instance is meant.")]
    public Task<string> ListInstances() => Guarded(async () =>
    {
        var instances = await _session.ListInstancesAsync();
        var otherVersion = TiaConnection.OtherVersionNote();
        var header = OpennessAssemblyResolver.Selected.Describe() + (otherVersion == null ? "" : $"\n{otherVersion}") + "\n";
        if (instances.Count == 0)
        {
            return header + (otherVersion == null ? "No running TIA Portal instance found. Open TIA Portal first, or call tia_connect with startPortal=true and projectPath." : "");
        }
        var warning = InOpennessGroup() == false ? $"WARNING: this user is not in the Windows group '{OpennessGroup}', so tia_connect will fail. {OpennessGroupHint}\n" : "";
        return warning + header + string.Join("\n", instances.Select(i =>
        {
            var clients = i.AttachedClients == 0 ? "no Openness clients"
                : $"{i.AttachedClients} Openness client{(i.AttachedClients == 1 ? "" : "s")}{(i.ThisServer ? ", this server included" : "")}";
            return $"- PID {i.ProcessId}: {i.ProjectPath ?? "no project open"} ({(i.WithUserInterface ? "GUI" : "no GUI")}, {clients})";
        }));
    });

    private const string OpennessGroup = "Siemens TIA Openness";
    private const string OpennessGroupHint = "An administrator has to add the user to that group; then log off and on again (a running logon doesn't pick up new groups), and restart TIA Portal and this MCP server.";

    // Whether this process's logon has the Openness group: false when it doesn't, null when that
    // can't be told (the group doesn't exist on this machine).
    private static bool? InOpennessGroup()
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(OpennessGroup).Translate(typeof(SecurityIdentifier));
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Groups?.Contains(sid) == true;
        }
        catch { return null; }
    }

    [McpServerTool(Name = "save_project_as")]
    [Description("Save the currently connected project to a new folder, like TIA Portal's own 'Save project as' - creates a copy at the target location and continues working on that copy. Use this before risky changes if you want an on-disk checkpoint distinct from the original project. Not supported for Multiuser local sessions.")]
    public Task<string> SaveProjectAs(
        [Description("Target directory for the new project copy. Must not already contain a project.")] string targetDirectory) => Safe(async () =>
    {
        var result = await _session.SaveProjectAsAsync(targetDirectory);
        if (!result.Success)
        {
            return $"Save As failed: {result.Error}";
        }
        return $"Saved project as '{result.ProjectName}' at {result.ProjectPath}.";
    });

    [McpServerTool(Name = "save_project")]
    [Description("Save the currently connected project in place (equivalent to Ctrl+S in the TIA Portal GUI). Block/tag/group writes made through this server remain in the open session until this is called - call it after a batch of changes you want persisted to disk. For a Multiuser local session, this saves locally only and does not commit changes to the project server. A project from an older TIA Portal version (e.g. a V21 project open in V21.1) is not saved unless saveAsNewVersion=true: saving converts it, and older TIA Portal versions can't open it after that - ask the user first.")]
    public Task<string> SaveProject(
        [Description("Convert the project to the running TIA Portal's version when saving needs that, overwriting it in place (TIA Portal V21.1 or later). The project file gets that version's extension (.ap21 becomes .ap21_1). Older TIA Portal versions can't open it after that; confirm with the user first. Default false: such a save is refused and nothing is saved.")] bool saveAsNewVersion = false) => Safe(async () =>
    {
        var oldPath = _session.ProjectPath;
        var result = await _session.SaveProjectAsync(saveAsNewVersion);
        if (!result.Success) return $"Save failed: {result.Error}";
        return string.Equals(oldPath, _session.ProjectPath, StringComparison.OrdinalIgnoreCase)
            ? "Saved."
            : $"Saved as a TIA Portal {OpennessAssemblyResolver.Selected.PortalVersion} project. The project file is now {_session.ProjectPath} (was {oldPath}).";
    });

    [McpServerTool(Name = "close_project")]
    [Description("Close the currently connected project (equivalent to closing it in the TIA Portal GUI). Save first to preserve unsaved edits; this does not save automatically. Use before tia_connect with a different projectPath if TIA refuses to open a second project. For a Multiuser local session, this closes the session without committing to the project server; it is not just an MCP disconnect.")]
    public Task<string> CloseProject() => Safe(async () =>
    {
        var result = await _session.CloseProjectAsync();
        if (result.Success) return "Closed.";
        return _session.IsConnected ? $"Close failed: {result.Error}" : result.Error!;
    });

    [McpServerTool(Name = "project_status")]
    [Description("Report the connected project's save state: whether it has unsaved changes, and who/when it was last saved. For a Multiuser local session, the path shown is the inner .amcXX project file, not the outer .alsXX session file; it also tells whether the server has changes the local session doesn't have yet, and which objects are marked. Openness can't refresh a local session: do that in the TIA Portal GUI, before read_source_tree.")]
    public Task<string> ProjectStatus() => Safe(async () =>
    {
        var s = await _session.GetProjectStatusAsync();
        return $"Project '{s.Name}' at {s.Path}\n" +
               $"Unsaved changes: {(s.IsModified ? "YES" : "no")}\n" +
               $"Author: {s.Author}\n" +
               $"Last modified: {s.LastModified:u} by {s.LastModifiedBy}\n" +
               $"Version: {s.Version}\n" +
               OpennessAssemblyResolver.Selected.Describe() +
               (s.Multiuser is not { } mu ? "" :
                   $"\nMultiuser server: {(mu.UpToDate switch { true => "local session is up to date", false => "the server has newer changes - refresh the local session in the TIA Portal GUI", _ => "unknown" })}" +
                   (mu.MarkedCount is not { } count || mu.Marked == null ? "" :
                       $"\nMarked objects: {(count == 0 ? "none" : $"{count}{(mu.Marked.Count == 0 ? "" : $", e.g. {string.Join(", ", mu.Marked.Take(20))}{(mu.Marked.Count > 20 ? ", ..." : "")}")}")}{(mu.Conflicted > 0 ? $", {mu.Conflicted} in conflict" : "")}") +
                   (mu.Error == null ? "" : $"\nCould not read: {mu.Error}")) +
               "\nSoftware (as the project tree names it):" +
               string.Concat((await _session.ListSoftwareAsync()).Select(l =>
                   $"\n  {l.Name}: {l.Kind switch { SoftwareKind.Plc => "PLC", SoftwareKind.HmiUnified => "WinCC Unified HMI", _ => "classic WinCC HMI" }}" +
                   $"{(string.Equals(l.Name, l.SoftwareName, StringComparison.OrdinalIgnoreCase) ? "" : $" '{l.SoftwareName}'")}, device '{l.Device}'{(l.Group == "" ? "" : $" in group '{l.Group}'")}"));
    });

    [McpServerTool(Name = "delete_plc_udt")]
    [Description("Delete a UDT (PLC data type) by name. Fails with TIA Portal's own error if the UDT is still used as a member type by another UDT or block interface. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteUdt(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("UDT name to delete, from list_project")] string typeName) => Safe(async () =>
    {
        var result = await _session.DeleteUdtAsync(plcName, typeName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_udt")]
    [Description("Rename an existing UDT (PLC data type) in place. Fails if a UDT with the new name already exists (names are unique per-PLC). Does not auto-compile - call compile afterward, since a UDT rename can affect every block that references it.")]
    public Task<string> RenameUdt(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("UDT name to rename, from list_project")] string typeName,
        [Description("New UDT name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameUdtAsync(plcName, typeName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_udt_group")]
    [Description("Create a new UDT (PLC data type) group (folder) under a given parent group path.")]
    public Task<string> CreateUdtGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Parent group path, e.g. 'Types'; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateTypeGroupAsync(plcName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_udt_group")]
    [Description("Delete a UDT (PLC data type) group (folder) and everything in it, including nested UDTs and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteUdtGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to delete, e.g. 'Types/Subgroup'")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteTypeGroupAsync(plcName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_udt_group")]
    [Description("Rename an existing UDT (PLC data type) group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenameUdtGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to rename, e.g. 'Types/Subgroup'")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameTypeGroupAsync(plcName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_instance_db")]
    [Description("Create an instance-DB bound to a specific FB type (e.g. instantiate a Typical FB from a library for one piece of equipment). Unlike adding its .s7dcl to the source tree, this needs no source text. Does not auto-compile - call compile afterward.")]
    public Task<string> CreateInstanceDb(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Group path to create the DB in, e.g. 'Instances'; empty string for the root")] string groupPath,
        [Description("New instance-DB name")] string dbName,
        [Description("Name of the FB type to instantiate (must already exist in this PLC, e.g. a library FB from list_project)")] string instanceOfFbName) => Safe(async () =>
    {
        var result = await _session.CreateInstanceDbAsync(plcName, groupPath, dbName, instanceOfFbName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_group")]
    [Description("Create a new block group (folder) under a given parent group path.")]
    public Task<string> CreateGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Parent group path, e.g. 'Group1'; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateBlockGroupAsync(plcName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_group")]
    [Description("Delete a block group (folder) and everything in it, including nested blocks and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to delete, e.g. 'Group1/Subgroup'")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteBlockGroupAsync(plcName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_group")]
    [Description("Rename an existing block group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenamePlcGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to rename, e.g. 'Group1/Subgroup'")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenamePlcGroupAsync(plcName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_block")]
    [Description("Delete a single block (any language, including a GRAPH block or an instance-DB) by name, without touching its containing group or sibling blocks. Use this to recover a block that write_source_tree can't write (e.g. a GRAPH block stuck INCONSISTENT) by deleting it and writing it again from the source tree. To rename a block instead, use rename_plc_block. An instance-DB still bound to an FB/FC must be deleted before the FB/FC itself - deleting the type block first fails with TIA's own error naming the dependency. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteBlock(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Block name to delete, from list_project")] string blockName) => Safe(async () =>
    {
        var result = await _session.DeleteBlockAsync(plcName, blockName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_block")]
    [Description("Rename an existing block (any language, including a GRAPH block or an instance-DB) in place. Fails if a block with the new name already exists (names are unique per-PLC). Safe even on a block with real dependents (callers, a bound instance-DB): TIA resolves block/DB references by internal object identity, not by name text, so callers automatically follow the rename. The block and its dependents go temporarily INCONSISTENT, same as any block edit - call compile afterward to resolve that.")]
    public Task<string> RenamePlcBlock(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Block name to rename, from list_project")] string blockName,
        [Description("New block name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenamePlcBlockAsync(plcName, blockName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "renumber_plc_blocks")]
    [Description(@"Give blocks a fixed number, or set them back to automatic numbering - any number of blocks in one call. list_project shows each block's number (""block 'Group/Name' [SCL] FB44""); OBs, FBs, FCs and DBs each have their own numbers (instance, global and array DBs share the DB numbers). Callers follow by themselves (TIA Portal refers to blocks by identity), so call compile afterward.

A number taken by a block that keeps it is refused for that block only; numbers swapped or shifted among the listed blocks are done in the right order. dryRun shows what would change. Each line of the result: 'Name: DB6 auto -> DB10 fixed' ('auto': numbered automatically). list_project filter=""auto"" lists the blocks still numbered automatically. Some blocks' numbering can't be changed (e.g. error OBs such as OB86, whose number comes with their type); a dry run reports those too.

Confirm with the user first: in the PLC a renumbered block is a different block. Downloading it starts a DB with its start values (actual values lost), and anything that addresses a block by number (SCADA/HMI absolute addresses such as DB6.DBX3.2, an online view) has to follow. The blocks' files in a source tree carry the number (S7_BlockNumber, XML <Number>): read them again before writing them.")]
    public Task<string> RenumberPlcBlocks(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("One block per line: 'Name = 44', 'Name = DB44' (the type is then checked) or 'Name = auto'. The name may be the list_project label 'Group/Name'.")] string numbers,
        [Description("Only show what would change. Default false.")] bool dryRun = false) => Safe(async () =>
    {
        var requests = new List<BlockNumberRequest>();
        var bad = new List<string>();
        foreach (var raw in numbers.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var request = ParseNumberLine(raw);
            if (request == null) bad.Add(raw); else requests.Add(request);
        }
        if (bad.Count > 0)
            return $"Not understood: {string.Join(" | ", bad.Select(b => $"'{b}'"))}. Expected one block per line: 'Name = 44', 'Name = DB44' or 'Name = auto'. Nothing was changed.";
        if (requests.Count == 0) return "No blocks given. Nothing was changed.";

        var changes = await _session.RenumberBlocksAsync(plcName, requests, dryRun);
        var done = changes.Where(c => c.Error == null && c.Note == null).ToList();
        var result = new StringBuilder();
        result.AppendLine($"{(dryRun ? "Dry run: would renumber" : "Renumbered")} {done.Count} of {changes.Count} block(s) in {plcName}" +
                          $"{(changes.Count(c => c.Note != null) is > 0 and var same ? $", {same} unchanged" : "")}{(changes.Count(c => c.Error != null) is > 0 and var failed ? $", {failed} failed" : "")}.");
        foreach (var c in changes)
        {
            if (c.Error != null) result.AppendLine($"  FAILED {c.Block}{(c.From == null ? "" : $" ({c.From})")}: {c.Error}");
            else if (c.Note != null) result.AppendLine($"  {c.Block}: {c.From} ({c.Note})");
            else result.AppendLine($"  {c.Block}: {c.From} -> {c.To}");
        }
        if (done.Count > 0 && !dryRun) result.AppendLine("Call compile. Read these blocks into the source tree again before writing them: their files carry the number.");
        return result.ToString().TrimEnd();
    });

    // 'Name = 44', 'Name = DB44', 'Name = auto'; the name may be quoted. Null when not understood.
    private static BlockNumberRequest? ParseNumberLine(string line)
    {
        var eq = line.LastIndexOf('=');
        if (eq <= 0) return null;
        var name = line.Substring(0, eq).Trim().Trim('"', '\'').Trim();
        var value = line.Substring(eq + 1).Trim();
        if (name.Length == 0) return null;
        if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)) return new BlockNumberRequest(name, null);
        var match = Regex.Match(value, @"^(?<space>OB|FB|FC|DB)?\s*(?<number>\d{1,6})$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return new BlockNumberRequest(name, int.Parse(match.Groups["number"].Value), match.Groups["space"].Success ? match.Groups["space"].Value.ToUpperInvariant() : null);
    }

    [McpServerTool(Name = "rename_plc_tag")]
    [Description("Rename a single PLC tag in place, in whichever tag table it lives. Unlike changing the name in a tag table CSV in the source tree (which makes a new tag), this keeps references to the tag in blocks intact; blocks show the new name only after compile. Fails if a tag with the new name already exists (names are unique per-PLC).")]
    public Task<string> RenameTag(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Current tag name")] string tagName,
        [Description("New tag name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameTagAsync(plcName, tagName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_tag_table")]
    [Description("Create a new, empty PLC tag table. Fails if a tag table with this name already exists anywhere in the PLC (names are unique per-PLC, not per-group). Add tags by writing its CSV through the source tree.")]
    public Task<string> CreateTagTable(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Group path to create the table under, e.g. 'IO/Group1'; empty string for the root")] string groupPath,
        [Description("Name of the new tag table")] string tableName) => Safe(async () =>
    {
        var result = await _session.CreateTagTableAsync(plcName, groupPath, tableName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_tag_table")]
    [Description("Delete a PLC tag table (and all its tags) by name. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteTagTable(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Tag table name to delete, from list_project")] string tableName) => Safe(async () =>
    {
        var result = await _session.DeleteTagTableAsync(plcName, tableName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_tag_table")]
    [Description("Rename an existing PLC tag table in place. Fails if a tag table with the new name already exists (names are unique per-PLC).")]
    public Task<string> RenameTagTable(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Tag table name to rename, from list_project")] string tableName,
        [Description("New tag table name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameTagTableAsync(plcName, tableName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_tag_table_group")]
    [Description("Create a new PLC tag table group (folder) under a given parent group path.")]
    public Task<string> CreateTagTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Parent group path, e.g. 'IO'; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateTagTableGroupAsync(plcName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_tag_table_group")]
    [Description("Delete a PLC tag table group (folder) and everything in it, including nested tag tables and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteTagTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to delete, e.g. 'IO/Group1'")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteTagTableGroupAsync(plcName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_tag_table_group")]
    [Description("Rename an existing PLC tag table group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenameTagTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to rename, e.g. 'IO/Group1'")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameTagTableGroupAsync(plcName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_watch_table")]
    [Description("Delete a PLC watch table by name. This is destructive - confirm with the user before calling. The force table can't be deleted.")]
    public Task<string> DeleteWatchTable(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Watch table name, from list_project")] string tableName) => Safe(async () =>
    {
        var result = await _session.DeleteWatchTableAsync(plcName, tableName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_watch_table")]
    [Description("Rename a PLC watch table in place. Fails if a watch table with the new name already exists (names are unique per PLC).")]
    public Task<string> RenameWatchTable(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Watch table name to rename, from list_project")] string tableName,
        [Description("New watch table name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameWatchTableAsync(plcName, tableName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_plc_watch_table_group")]
    [Description("Create a PLC watch table group (folder) under a given parent group path. A watch table written into a group that doesn't exist creates the group too.")]
    public Task<string> CreateWatchTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Parent group path, e.g. 'Sequences'; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateWatchTableGroupAsync(plcName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_plc_watch_table_group")]
    [Description("Delete a PLC watch table group (folder) and everything in it, including its watch tables and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteWatchTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to delete, e.g. 'Sequences/Conveyor'")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteWatchTableGroupAsync(plcName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_plc_watch_table_group")]
    [Description("Rename a PLC watch table group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenameWatchTableGroup(
        [Description("PLC software name, from list_project")] string plcName,
        [Description("Full group path to rename, e.g. 'Sequences/Conveyor'")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameWatchTableGroupAsync(plcName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_hmi_tag")]
    [Description("Rename a single WinCC Unified HMI tag in place, in whichever tag table it lives. Unlike changing the name in an HMI tag table CSV in the source tree (which makes a new tag), this renames the existing tag object. Fails if a tag with the new name already exists (names are unique per-HMI).")]
    public Task<string> RenameHmiTag(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Current tag name")] string tagName,
        [Description("New tag name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameHmiTagAsync(hmiName, tagName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_hmi_tag_table")]
    [Description("Create a new, empty WinCC Unified HMI tag table. Fails if a tag table with this name already exists anywhere in the HMI (names are unique per-HMI, not per-group). Add tags by writing its CSV through the source tree.")]
    public Task<string> CreateHmiTagTable(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Group path to create the table under; empty string for the root")] string groupPath,
        [Description("Name of the new HMI tag table")] string tableName) => Safe(async () =>
    {
        var result = await _session.CreateHmiTagTableAsync(hmiName, groupPath, tableName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_tag_table")]
    [Description("Delete a WinCC Unified HMI tag table (and all its tags) by name. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiTagTable(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("HMI tag table name to delete, from list_project")] string tableName) => Safe(async () =>
    {
        var result = await _session.DeleteHmiTagTableAsync(hmiName, tableName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_hmi_tag_table")]
    [Description("Rename an existing WinCC Unified HMI tag table in place. Fails if a tag table with the new name already exists (names are unique per-HMI).")]
    public Task<string> RenameHmiTagTable(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("HMI tag table name to rename, from list_project")] string tableName,
        [Description("New HMI tag table name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameHmiTagTableAsync(hmiName, tableName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_hmi_tag_table_group")]
    [Description("Create a new WinCC Unified HMI tag table group (folder) under a given parent group path.")]
    public Task<string> CreateHmiTagTableGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Parent group path; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateHmiTagTableGroupAsync(hmiName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_tag_table_group")]
    [Description("Delete a WinCC Unified HMI tag table group (folder) and everything in it, including nested tag tables and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiTagTableGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Full group path to delete")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteHmiTagTableGroupAsync(hmiName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_hmi_tag_table_group")]
    [Description("Rename an existing WinCC Unified HMI tag table group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenameHmiTagTableGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Full group path to rename")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameHmiTagTableGroupAsync(hmiName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_alarm_class")]
    [Description("Delete a WinCC Unified HMI alarm class by name. Fails with TIA Portal's own error if any alarm still references this class. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiAlarmClass(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Alarm class name to delete, from the source tree's AlarmClasses.csv")] string name) => Safe(async () =>
    {
        var result = await _session.DeleteHmiAlarmClassAsync(hmiName, name);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_alarm")]
    [Description("Delete a WinCC Unified HMI alarm (discrete or analog) by name. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiAlarm(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("'Discrete' or 'Analog'")] string type,
        [Description("Alarm name to delete, from the source tree's alarm CSVs")] string alarmName) => Safe(async () =>
    {
        var result = await _session.DeleteHmiAlarmAsync(hmiName, type, alarmName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_text_list")]
    [Description("Delete a WinCC Unified text list by name. Screens that show it keep the name in their ResourceList. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiTextList(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Text list name to delete, from list_project")] string listName) => Safe(async () =>
    {
        var result = await _session.DeleteHmiTextListAsync(hmiName, listName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_screen")]
    [Description("Delete a WinCC Unified screen by name. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiScreen(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Screen name to delete, from list_project")] string screenName) => Safe(async () =>
    {
        var result = await _session.DeleteHmiScreenAsync(hmiName, screenName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_hmi_screen")]
    [Description("Rename a WinCC Unified screen in place. Fails if a screen with the new name already exists (names are unique per HMI). Screen windows and scripts refer to screens by name and are not updated.")]
    public Task<string> RenameHmiScreen(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Screen name to rename, from list_project")] string screenName,
        [Description("New screen name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameHmiScreenAsync(hmiName, screenName, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "create_hmi_screen_group")]
    [Description("Create a new WinCC Unified screen group (folder) under a given parent group path.")]
    public Task<string> CreateHmiScreenGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Parent group path; empty string for the root")] string parentGroupPath,
        [Description("Name of the new group")] string groupName) => Safe(async () =>
    {
        var result = await _session.CreateHmiScreenGroupAsync(hmiName, parentGroupPath, groupName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "delete_hmi_screen_group")]
    [Description("Delete a WinCC Unified screen group (folder) and everything in it, including its screens and subgroups. This is destructive - confirm with the user before calling.")]
    public Task<string> DeleteHmiScreenGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Full group path to delete")] string groupPath) => Safe(async () =>
    {
        var result = await _session.DeleteHmiScreenGroupAsync(hmiName, groupPath);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "rename_hmi_screen_group")]
    [Description("Rename a WinCC Unified screen group (folder) in place, without moving it to a different parent.")]
    public Task<string> RenameHmiScreenGroup(
        [Description("HMI software name, from list_project")] string hmiName,
        [Description("Full group path to rename")] string groupPath,
        [Description("New group name")] string newName) => Safe(async () =>
    {
        var result = await _session.RenameHmiScreenGroupAsync(hmiName, groupPath, newName);
        return result.Success ? "Success" : $"FAILED: {result.Error}";
    });

    [McpServerTool(Name = "describe_hmi_item_type")]
    [Description("Describe a WinCC Unified screen item type for editing a screen's .screen.hmi.yml or .json: its settable properties (name, value type, enum members), nested parts, events and dynamization options. Call without a type to list all item types; pass 'Screen' for the screen's own properties. Needs no connection.")]
    public Task<string> DescribeHmiItemType(
        [Description("Item type, e.g. 'Button', 'IOField', 'FaceplateContainer'; omit to list all types")] string? type = null) =>
        Safe(() => Task.FromResult(TiaConnection.DescribeHmiItemType(type)));

    [McpServerTool(Name = "list_library_types")]
    [Description("List the types in the project library (folder path, name, kind, and per version: version number, default flag, state and the ContainedType string a FaceplateContainer in a screen's .json uses; a .screen.hmi.yml has 'V1.0.2\\Name' as Name_V_1_0_2). Faceplates must be in the project library to be placed on a screen; global libraries are not supported.")]
    public Task<string> ListLibraryTypes(
        [Description("Optional substring filter on the type name")] string? nameFilter = null) => Safe(async () =>
    {
        var types = await _session.ListProjectLibraryTypesAsync(nameFilter);
        return Csv.Format(
            new[] { "FolderPath", "Name", "Kind", "Version", "IsDefault", "State", "ContainedType" },
            types.SelectMany(t => t.Versions.Count == 0
                ? new[] { new[] { t.FolderPath, t.Name, t.Kind, "", "", "", "" } }
                : t.Versions.Select(v => new[] { t.FolderPath, t.Name, t.Kind, v.Version, v.IsDefault.ToString(), v.State, v.ContainedType })));
    });

    [McpServerTool(Name = "read_faceplate_type")]
    [Description("Show a faceplate type's interface (property names, value types, default values) and events, as needed for the \"Interface\" (in a .screen.hmi.yml: .CustomProperties) of a FaceplateContainer. Openness only exposes the interface on a placed instance, so this places one on a scratch screen inside a rolled-back transaction - the project is not changed.")]
    public Task<string> ReadFaceplateType(
        [Description("HMI software name, from list_project (the faceplate must be usable on this device)")] string hmiName,
        [Description("Faceplate type + version as list_library_types shows it in ContainedType, e.g. 'V1.0.0\\MyFaceplate'")] string containedType) => Safe(async () =>
    {
        var result = await _session.ReadFaceplateTypeAsync(hmiName, containedType);
        if (!result.Success) return $"FAILED: {result.Error}";
        var csv = Csv.Format(
            new[] { "PropertyName", "ValueType", "DefaultValue" },
            result.Interface.Select(p => new[] { p.PropertyName, p.ValueType ?? "", p.DefaultValue ?? "" }));
        return $"ContainedType: {result.ContainedType}\nEvents: {string.Join(", ", result.Events)}\nInterface:\n{csv}";
    });

    [McpServerTool(Name = "compile")]
    [Description("Compile a PLC's or an HMI's software (WinCC Unified or classic WinCC) and report errors/warnings with their path (block > network, or screen > item > property for an HMI: e.g. screen items or alarms bound to tags that don't exist). An HMI can take minutes. On a Multiuser local session this compiles locally, can mark the session modified, and does not commit results to the server.")]
    public Task<string> Compile([Description("PLC or HMI software name, from list_project")] string softwareName) => Safe(async () =>
    {
        var result = await _session.CompileAsync(softwareName);
        var messages = string.Join("\n", result.Messages);
        return $"State: {result.State}  Errors: {result.ErrorCount}  Warnings: {result.WarningCount}\n{messages}";
    });

    [McpServerTool(Name = "list_project")]
    [Description(@"List what the connected project has, per PLC and HMI software ('=== name ===' - the plcName/hmiName other tools take): blocks with their language, number and numbering mode (""block 'Group/Name' [SCL] FB44 auto"": 'auto' numbered automatically, 'fixed' a fixed number), INCONSISTENT: needs compile_plc, e.g. before a GRAPH or STL block can be read), UDTs, tag tables, empty tag table groups, alarm text lists, watch tables (with empty groups) and the force table; for WinCC Unified the HMI tag tables, text lists, screens, global script modules and alarm files, for classic WinCC the tag tables, text lists, VB scripts, screen templates, pop-up screens and screens; on TIA Portal V21.1 and later also the project's hardware configuration. Fast: names only, no source - read_source_tree reads the source. Each item line ends with the formats it can be read in, its own first, e.g. ""tag table 'Tags' [csv, xml]"" (""xml"" is the raw Openness export). Item lines are in _export_summary.txt's format and can be passed to read_source_tree's items as they are.

Without filter or deviceName, a project of more than 200 items only gets counts per software back; pass targetDirectory to write the full list to '<targetDirectory>/_project_list.txt'.")]
    public Task<string> ListProject(
        [Description("Optional: only items whose list line contains this text (case-insensitive): a name or group path, a language such as \"[SCL]\", a block number such as \"FB44\" or \"DB6\" (that block only, not FB440), \"auto\" or \"fixed\" for the blocks numbered that way, or \"INCONSISTENT\" for the blocks that need a compile")] string? filter = null,
        [Description("Optional: only this PLC or HMI software name")] string? deviceName = null,
        [Description("Optional: directory (e.g. the source tree root) to write the full list to as _project_list.txt")] string? targetDirectory = null) => Safe(async () =>
    {
        if (!_session.IsConnected) return "Not connected. Call tia_connect first.";

        // On the whole list line, so a filter can also pick a language ("[SCL]") or "INCONSISTENT". A
        // block number ("FB44") matches as a whole word, so it finds that one block.
        var numberFilter = filter != null && Regex.IsMatch(filter.Trim(), @"^(OB|FB|FC|DB)\s*\d+$", RegexOptions.IgnoreCase)
            ? new Regex($@"\b{Regex.Replace(filter.Trim(), @"\s+", "")}\b", RegexOptions.IgnoreCase)
            : null;
        // "auto"/"fixed": the numbering mode after a block number, not a name that holds the word.
        numberFilter ??= filter?.Trim().ToLowerInvariant() is "auto" or "fixed"
            ? new Regex($@"\b(OB|FB|FC|DB)\d+ {filter.Trim()}\b", RegexOptions.IgnoreCase)
            : null;
        bool Matches(ListedEntry e) => filter == null
            || (numberFilter != null ? numberFilter.IsMatch(e.Text) : e.Text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        var list = new StringBuilder();
        var counts = new StringBuilder();
        var total = 0;
        var devices = await Devices(deviceName);
        foreach (var (family, device) in devices)
        {
            var kinds = new List<(ISourceKind Kind, List<ListedEntry> Entries)>();
            foreach (var kind in SourceKinds.Of(family).OrderBy(k => SourceKinds.ListIndex(k.Name)))
                kinds.Add((kind, (await kind.List(_session, device)).Where(Matches).ToList()));

            var found = kinds.Sum(k => k.Entries.Count);
            total += found;
            if (family == DeviceFamily.Project && found > 0) counts.AppendLine($"{device}: {string.Join(", ", kinds.Select(k => k.Kind.Name))}");
            else if (family != DeviceFamily.Project) counts.AppendLine($"{device}{(family == DeviceFamily.Plc ? "" : family == DeviceFamily.HmiClassic ? " (HMI, classic WinCC)" : " (HMI)")}: " +
                              string.Join(", ", kinds.Where(k => k.Kind.FixedName == null).Select(k => CountLine(k.Kind, k.Entries))));
            if (found == 0 && filter != null) continue;

            list.AppendLine(Header(family, device));
            foreach (var entry in kinds.SelectMany(k => k.Entries)) list.AppendLine($"  {entry.Text}{FormatList(entry.Formats)}");
            list.AppendLine();
        }

        if (devices.Count == 0) return NoDevices(deviceName);

        string? listPath = null;
        if (!string.IsNullOrEmpty(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
            listPath = Path.Combine(targetDirectory, "_project_list.txt");
            File.WriteAllText(listPath, list.ToString());
        }

        if (filter != null || deviceName != null || total <= 200) return total == 0 ? "No matching items." : list.ToString();
        return counts + (listPath != null
            ? $"Full list: {listPath}"
            : "Pass filter or deviceName to list items, or targetDirectory to write the full list to a file.");
    });

    private static string NoDevices(string? deviceName) =>
        deviceName == null ? "No PLC or HMI software found."
        : string.Equals(deviceName, HardwareKind.DeviceName, StringComparison.OrdinalIgnoreCase) ? $"'{deviceName}' can't be read: {HardwareKind.NeedsV21_1}."
        : $"No PLC or HMI software named '{deviceName}'.";

    private static string CountLine(ISourceKind kind, List<ListedEntry> entries)
    {
        var inconsistent = entries.Count(e => e.Inconsistent);
        return $"{entries.Count(e => e.IsItem)} {kind.Name}(s){(inconsistent > 0 ? $" ({inconsistent} inconsistent)" : "")}";
    }

    private static string Header(DeviceFamily family, string device) =>
        family is DeviceFamily.Plc or DeviceFamily.Project ? $"=== {device} ===" : $"=== {device} (HMI) ===";

    // Every PLC and HMI software of the project, or only deviceName's (by either of its names), with
    // its family - named as TIA Portal's project tree shows it (see ProjectSoftware). Last the
    // project's own "device", when TIA Portal can export the hardware configuration.
    private async Task<List<(DeviceFamily Family, string Name)>> Devices(string? deviceName)
    {
        bool IsSelected(ProjectSoftware s) => deviceName == null
            || string.Equals(s.Name, deviceName, StringComparison.OrdinalIgnoreCase) || string.Equals(s.SoftwareName, deviceName, StringComparison.OrdinalIgnoreCase);
        var devices = (await _session.ListSoftwareAsync()).Where(IsSelected)
            .OrderBy(s => s.Kind)
            .Select(s => (s.Kind switch { SoftwareKind.Plc => DeviceFamily.Plc, SoftwareKind.HmiUnified => DeviceFamily.HmiUnified, _ => DeviceFamily.HmiClassic }, s.Name))
            .ToList();
        if ((deviceName == null || string.Equals(deviceName, HardwareKind.DeviceName, StringComparison.OrdinalIgnoreCase)) && await _session.HasHardwareExportAsync())
            devices.Add((DeviceFamily.Project, HardwareKind.DeviceName));
        return devices;
    }

    // Multiuser: the mark state of the given items, as TIA Portal has it now - an Openness call per
    // object they are made of (~35 ms; a tag table costs one per tag). Items of a kind without a mark
    // state, or not in the project, are left out. Empty outside a Multiuser local session.
    private async Task<Dictionary<(string Device, string Kind, string Name), SourceTreeMarks>> MarkStates(IReadOnlyCollection<(string Device, string Kind, string Name)> items, ProgressLog? progress = null)
    {
        var result = new Dictionary<(string, string, string), SourceTreeMarks>();
        if (!_session.IsMultiuser || items.Count == 0) return result;
        foreach (var group in items.GroupBy(i => (i.Device, i.Kind)))
        {
            var family = (await Devices(group.Key.Device)).Select(d => (DeviceFamily?)d.Family).FirstOrDefault();
            var target = family == null ? null : SourceKinds.All.FirstOrDefault(k => k.Name == group.Key.Kind && k.Family == family)?.MarkTarget;
            if (target == null) continue;
            progress?.Item($"{group.Key.Device}: {(SourceKinds.All.Any(k => k.Name == group.Key.Kind && k.FixedName != null) ? group.Key.Kind : $"{group.Count()} {group.Key.Kind}(s)")}");
            var states = await _session.GetMarkStatesAsync(group.Key.Device, target.Value, group.Select(i => i.Name).ToList());
            if (states == null) continue;
            foreach (var item in group)
            {
                if (!states.TryGetValue(item.Name, out var s)) continue;
                result[item] = new SourceTreeMarks
                {
                    Objects = s.Objects, ByMe = s.ByMe, ByOthers = s.ByOthers, NotUpToDate = s.NotUpToDate,
                    ByOthersNames = s.ByOthersNames.Count == 0 ? null : s.ByOthersNames.ToList(),
                    NotUpToDateNames = s.NotUpToDateNames.Count == 0 ? null : s.NotUpToDateNames.ToList(),
                };
            }
        }
        return result;
    }

    // Records the items' mark state in the manifest (see MarkStates).
    private async Task RecordMarks(SourceTreeManifest manifest, IReadOnlyCollection<(string Device, string Kind, string Name)> items, ProgressLog? progress = null)
    {
        if (!_session.IsMultiuser) return;
        progress?.Phase("Multiuser marks");
        var marks = await MarkStates(items, progress);
        foreach (var item in items)
        {
            var entry = manifest.Find(item.Device, item.Kind, item.Name);
            if (entry != null) entry.Multiuser = marks.TryGetValue(item, out var m) ? m : null;
        }
    }

    [McpServerTool(Name = "read_source_tree")]
    [Description(@"Export project source to disk, into folders that mirror the TIA Portal project tree: <targetDirectory>/<PLC>/Program blocks/<group path>/..., .../PLC tags/..., .../PLC data types/..., .../PLC alarm text lists/<list>.csv and .../Watch and force tables/<group path>/<table>.csv; <targetDirectory>/<HMI>/HMI tags/..., .../Text lists/<list>.csv (WinCC Unified), .../Screens/<group path>/<screen>/<screen>.screen.hmi.yml with its text, font and script files (WinCC Unified; raw on request: .../Screens/<group path>/<screen>.json), .../Scripts/<module>.js (global modules; read-only) and .../HMI alarms/ (DiscreteAlarms.csv, AnalogAlarms.csv, AlarmClasses.csv - fixed files, alarms have no groups in Openness); for a classic WinCC HMI .../Screens/, Screen templates/, Pop-up screens/ (each with their folders; a folder per screen with the same kind of .screen.hmi.yml files, .xml on request), HMI tags/ and Text lists/ as native Openness XML, and .../VB scripts/<folder path>/<script>.vbs (the code; .xml on request). Classic graphic lists are skipped (exporting one crashes TIA Portal V21). On TIA Portal V21.1 and later, 'Devices & networks/Hardware.yml' is the project's hardware configuration (devices, modules, IP and I/O addresses, parameters, subnets, IO systems; pass 'hardware configuration' as item to read only that), without the devices TIA Portal's export doesn't support, which Hardware.skipped.txt lists. <PLC> and <HMI> are the names TIA Portal's project tree shows (an HMI on a PC station by the station's name; project_status lists them), as in the '=== name ===' headers; tools also take the software's own name. Read the files with your file tools; edit them and call write_source_tree to write the changes back.

Pass items to read only part of the project (much faster than a full read): e.g. one block to look at or refresh, a group, or a section such as 'Screens' or 'HMI tags'. A read overwrites the selected items' files, including unsaved edits to them. An item that no longer exists in the project (deleted or renamed in TIA Portal) has its files deleted.

Files per item: blocks and UDTs keep TIA Portal's own document format (.s7dcl, plus .s7res holding the comment/title texts its S7_MLC attributes refer to); a GRAPH block is '<name>.graph.il', a whole-block-STL block '<name>.awl' (TIA Portal's own 'Generate source' text). Unified global script modules are exported as 'Scripts/<module>.js' and are read-only. Read-only companions, never written back: '<name>.interface.txt' (an instance DB's resolved interface) and '<name>.stl-networks.awl'/'.xml' (the STL networks inside an otherwise FBD/LAD/SCL block; the .s7dcl keeps an empty placeholder NETWORK with S7_Language := ""STL"" at each one's position). Tag tables, alarms, PLC alarm text lists, watch tables and WinCC Unified text lists (From, To, one Text [language] column per project language) are Excel-compatible CSV with a UTF-8 BOM.
Formats: blocks, UDTs and PLC tag tables can also be read as their raw Openness XML ('<name>.xml', SimaticML): complete where a converted format leaves something out, and writable too. An item is read in the formats it already has in the tree, else its own format; pass its list line with formats (""tag table 'Tags' [csv, xml]"", ""block 'Main' [xml]"") to choose. The XML costs no extra export where the own format is made from it (tag tables, GRAPH and code blocks); for data blocks, UDTs and whole-STL blocks it does. _manifest.json records each item's formats and each file's format.

An item that fails to export (e.g. an inconsistent block - GRAPH blocks must be compiled first) is reported, and files from an earlier read of it are renamed with a '.stale' suffix rather than left looking current. '_export_summary.txt' lists every item in the tree, with the formats it has there (list_project shows the formats it can be read in); '_manifest.json' and the '.base' folder are write_source_tree's bookkeeping - don't edit them. '_progress.log' shows what the read is doing while it runs (also sent as MCP progress notifications); a cancel during the export leaves the tree unchanged. Returns counts, failures, the items that read back different from the last read into this tree (changed in TIA Portal, or rendered differently by a newer TiaMcp), the time per phase, and for a partial read each item's files.

In a Multiuser local session the read also checks each item's mark state (about 35 ms per block, UDT or screen, and per tag or alarm of a table - roughly a minute for a medium-sized project): items marked by another user or not up to date with the server are listed in the result, and every marked item in _export_summary.txt, e.g. ""(marked by another user: 2 of 240 (Tag_A, Tag_B))"". write_source_tree refuses to write those.")]
    public Task<string> ReadSourceTree(
        [Description("Root directory of the source tree. Created if it doesn't exist; keep using the same one for the project.")] string targetDirectory,
        [Description("Optional: read only these items - 'Name', 'group/path/Name', 'group/path/' for everything below a group, a section of the tree such as 'Screens' or 'HMI tags', or item lines as list_project shows them, optionally ending with the formats to read, e.g. \"tag table 'Tags' [csv, xml]\" (case-insensitive; for HMI alarms 'DiscreteAlarms', 'AnalogAlarms' or 'AlarmClasses'). An entry that matches nothing is reported. Omit to read everything.")] string[]? items = null,
        [Description("Optional: read only this PLC or HMI software name, or 'Devices & networks' for the hardware configuration")] string? deviceName = null,
        [Description("Read into a tree that has an _export_summary.txt but no _manifest.json (read by an older version, or generated), making it a working copy of the connected project. Default false.")] bool adoptExisting = false,
        [Description("Give WinCC Unified HMI tag table CSVs a Length column (the maximum length of String/WString tags). SLOW: an extra Openness call per tag. Remembered for the tree; omit to keep the tree's setting (off for a new tree).")] bool? hmiTagLength = null,
        [Description("Open the selected PLC watch tables that TIA Portal reports inconsistent in its editor, then read them: TIA Portal can refuse to export a valid table until it has been opened. The editor tabs stay open and the project may show unsaved changes. Default false.")] bool openWatchTables = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) => Safe(async () =>
    {
        if (!_session.IsConnected) return "Not connected. Call tia_connect first.";

        var selection = items is { Length: > 0 } ? items : null;
        var partial = selection != null || deviceName != null;
        Directory.CreateDirectory(targetDirectory);
        var previous = SourceTreeManifest.Load(targetDirectory);
        // A tree without a manifest is written as-is by write_source_tree (e.g. one a generator
        // script writes). A manifest would turn it into a working copy, whose written items are read
        // back into it - replacing generated files with TIA Portal's rendering of them.
        if (previous == null && !adoptExisting && File.Exists(Path.Combine(targetDirectory, "_export_summary.txt")))
        {
            return $"'{targetDirectory}' holds a source tree without {SourceTreeManifest.FileName} - a generated tree, or one read by an older version. " +
                   "Reading into it would make it a working copy of the project, and write_source_tree would then read written items back into it, replacing its files with TIA Portal's rendering. " +
                   "Read into another directory - or, for a tree read by an older version, pass adoptExisting=true.";
        }
        if (partial && previous?.Project != null && previous.Project != _session.ProjectName)
        {
            return $"'{targetDirectory}' holds the source tree of project '{previous.Project}', not of the connected project '{_session.ProjectName}'. " +
                   "Read the whole project (no items/deviceName) to replace it, or use another directory.";
        }

        var manifest = previous ?? new SourceTreeManifest();
        var renamed = previous == null || previous.Project == _session.ProjectName
            ? MoveToProjectTreeNames(targetDirectory, manifest, await _session.ListSoftwareAsync())
            : new List<string>();
        var lengthChanged = hmiTagLength != null && hmiTagLength != (manifest.HmiTagLength == true);
        if (hmiTagLength != null) manifest.HmiTagLength = hmiTagLength.Value ? true : null;

        var startedAt = DateTime.Now;
        using var progressLog = new ProgressLog(targetDirectory, $"read_source_tree {(partial ? "(partial) " : "")}- project {_session.ProjectName}", progress, cancellationToken);
        progressLog.Phase("export", cancellable: true);
        var (exported, devices) = await ExportItems(selection == null ? null : (_, kind, groupPath, name) => RequestedFormats(selection, kind, groupPath, name), deviceName, manifest, progressLog, openWatchTables, upgrade: true);
        if (devices.Count == 0) return NoDevices(deviceName);

        // From here on the tree changes: a cancel no longer stops the read halfway.
        progressLog.Phase("write files");

        // What reads back different from the last read: changed in TIA Portal (by anyone), or
        // rendered differently by a newer TiaMcp. Only formats both reads have are compared.
        var changed = exported.Where(e => e.Ok && manifest.Find(e.Device, e.Kind, e.Name) is { Ok: true } before && Differs(before, e)).ToList();
        renamed.AddRange(WriteExport(targetDirectory, manifest, exported));

        // Items in the part that was read which the project doesn't have (any more).
        var gone = manifest.Items
            .Where(i => (deviceName == null || string.Equals(i.Device, deviceName, StringComparison.OrdinalIgnoreCase))
                        && (selection == null || RequestedFormats(selection, i.Kind, i.GroupPath, i.Name) != null)
                        && !exported.Any(e => i.Is(e.Device, e.Kind, e.Name)))
            .ToList();
        foreach (var item in gone) RemoveFromTree(targetDirectory, manifest, item);
        var unmatched = (selection ?? Array.Empty<string>()).Where(s => !exported.Select(e => (e.Kind, e.GroupPath, e.Name)).Concat(gone.Select(i => (i.Kind, i.GroupPath, i.Name)))
            .Any(e => RequestedFormats(new[] { s }, e.Kind, e.GroupPath, e.Name) != null)).ToList();

        // Multiuser: what this user can edit without conflicts, known before editing.
        var read = exported.Where(e => e.Ok).Select(e => (e.Device, e.Kind, e.Name)).ToList();
        await RecordMarks(manifest, read, progressLog);

        manifest.Project = _session.ProjectName;
        manifest.LastRead = startedAt;
        manifest.Save(targetDirectory);
        var summaryPath = Path.Combine(targetDirectory, "_export_summary.txt");
        File.WriteAllText(summaryPath, FormatSummary(targetDirectory, manifest));

        var result = new StringBuilder();
        result.AppendLine($"Read {exported.Count} item(s) into {targetDirectory} in {(DateTime.Now - startedAt).TotalSeconds:0} s: " +
                          $"{exported.Count(e => e.Ok)} ok, {exported.Count(e => !e.Ok)} failed, {gone.Count} removed.");
        if (changed.Count > 0)
        {
            result.AppendLine($"  {changed.Count} item(s) read back different from the last read (changed in TIA Portal, or rendered differently by a newer TiaMcp):");
            foreach (var item in changed.Take(MaxFailedLines)) result.AppendLine($"    CHANGED {Describe(item.Kind, item.GroupPath, item.Name)}");
            if (changed.Count > MaxFailedLines) result.AppendLine($"    ... and {changed.Count - MaxFailedLines} more");
        }
        foreach (var item in exported)
        {
            if (!item.Ok) result.AppendLine($"  FAILED  {Describe(item.Kind, item.GroupPath, item.Name)}: {item.Error}");
            else if (partial) result.AppendLine($"  OK      {Describe(item.Kind, item.GroupPath, item.Name)}: {string.Join(", ", item.Files.Select(f => f.Path))}");
        }
        foreach (var item in gone) result.AppendLine($"  REMOVED {Describe(item.Kind, item.GroupPath, item.Name)} - no longer in the project, its files were deleted");
        foreach (var entry in unmatched) result.AppendLine($"  NOT FOUND '{entry}': no item matches it (expected 'Name', 'group/path/Name', 'group/path/' or a section such as 'Screens')");
        // The same warning for many blocks (a library pattern) is explained once, its blocks below it.
        var warnings = exported.SelectMany(e => e.Warnings.Select(w => (Describe(e.Kind, e.GroupPath, e.Name), w)));
        foreach (var (text, names) in GroupSimilar(warnings))
        {
            if (names.Count == 1) { result.AppendLine($"  WARNING {names[0]}: write_source_tree refuses to write its .s7dcl as it is - {text}"); continue; }
            result.AppendLine($"  WARNING {names.Count} items: write_source_tree refuses to write their .s7dcl as it is - {text}");
            foreach (var name in names) result.AppendLine($"    {name}");
        }
        foreach (var item in exported.Where(e => e.Notes.Count > 0))
            result.AppendLine($"  NOTE    {Describe(item.Kind, item.GroupPath, item.Name)}, not in its files: {string.Join(" | ", item.Notes.Take(5))}{(item.Notes.Count > 5 ? $" | and {item.Notes.Count - 5} more" : "")}");
        foreach (var note in _exportNotes) result.AppendLine($"  {note}");
        foreach (var note in renamed) result.AppendLine($"  {note}");
        if (_session.IsMultiuser)
        {
            var marked = read.Select(r => manifest.Find(r.Device, r.Kind, r.Name)).Where(e => e?.Multiuser != null).Select(e => e!).ToList();
            var blocked = marked.Where(e => e.Multiuser!.ByOthers > 0 || e.Multiuser.NotUpToDate > 0).ToList();
            result.AppendLine($"  Multiuser: {marked.Count(e => e.Multiuser!.ByOthers > 0)} item(s) marked by another user, " +
                              $"{marked.Count(e => e.Multiuser!.NotUpToDate > 0)} not up to date with the server, {marked.Count(e => e.Multiuser!.ByMe > 0)} marked by me" +
                              (blocked.Count == 0 ? "." : " - write_source_tree refuses the first two unless force=true:"));
            foreach (var e in blocked.Take(MaxFailedLines)) result.AppendLine($"    {Describe(e.Kind, e.GroupPath, e.Name)}: {e.Multiuser!.Describe()}");
            if (blocked.Count > MaxFailedLines) result.AppendLine($"    ... and {blocked.Count - MaxFailedLines} more, see _export_summary.txt");
        }
        // The conflict check compares a fresh export with the read; a Unified table (csv) of the
        // tree that this read left in the old shape would look changed in TIA Portal.
        if (lengthChanged && manifest.Items.Any(i => i.Kind == "HMI tag table" && i.Formats.Contains(SourceFormat.Csv) && !exported.Any(e => i.Is(e.Device, e.Kind, e.Name))))
            result.AppendLine("  NOTE hmiTagLength changed, but not every HMI tag table in the tree was read: read the other HMI tag tables again before writing them.");
        result.AppendLine($"Time: {progressLog.Timings}.");
        result.AppendLine($"Full item list: {summaryPath}");
        return result.ToString();
    });

    [McpServerTool(Name = "write_source_tree")]
    [Description(@"Write a source tree from read_source_tree back into the connected project: every item whose files were edited since the last read, and every new file - a new block, UDT, tag table or WinCC Unified screen is created by adding its file in the right folder (the folder gives the group, the file name the item's name; for a new block or UDT start from an existing file of the same kind). Written items are read back into the tree afterward, so their files show what TIA Portal made of them. Not compiled - call compile afterward, and after an FB interface change read the instance DBs again - except that a PLC whose written items have an .xml in the tree is compiled before they are read back (an XML export needs a consistent object). Deleting a file does not delete the item in the project (use the delete_* tools).

Refuses (FAILED, nothing written for that item) to overwrite an item that was changed in TIA Portal since it was read, or that exists in the project but was never read into the tree; force=true overwrites anyway. A tree read from another project (e.g. to restore it into an emptied copy) is written in full, without these checks. So is a tree without _manifest.json, such as one a generator script writes: everything its _export_summary.txt (or itemList) lists is written, and nothing is read back into it.

An item in more than one format is written from the one format whose files were edited; an item edited in two formats is refused (FAILED) - only one can be written. All formats are read back afterward.

Writing rules per file type:
- SCL block: the '{ S7_EditorMode := ""SCL"" }' attribute block before FUNCTION/FUNCTION_BLOCK/DATA_BLOCK is required. FBD/LAD: never hand-write NETWORK/RUNG notation from scratch - copy a similar existing block's .s7dcl/.s7res and adapt it.
- A block with a textual interface (S7_EditorMode := ""[SCL,TextualInterface]""): TIA Portal V21 terminates when it overwrites one that was read more than once since the project was opened or the block was last written, so such a write is refused then - every read, change check and read-back counts. After save_project, close_project and tia_connect with projectPath, one write with the change check goes through (don't read the block again first); after that, the next one needs force=true or another reopen.
- What TIA Portal's .s7dcl import gets wrong is refused, with a workaround: an array access inside an index in a LAD/FBD network, and a project FB or UDT named like a system type (TON, TOF, TP, TONR, CTU, CTD, CTUD, R_TRIG, F_TRIG), and an AT overlay (.s7dcl has no AT: the read marks the overlay's declaration with a '// TiaMcp: AT' comment; the import would make it an independent variable). read_source_tree warns about them.
- Comments and titles: an { S7_MLC := ""MLC_x"" } attribute (S7_NetworkTitle/S7_NetworkComment for networks) referring to an entry in the .s7res; '//' comments in the source are dropped by TIA Portal. Keep text ids unique within a .s7res.
- GRAPH ('.graph.il'): step/transition attributes, actions and conditions are writable, steps/transitions can be added or removed, and BRANCHES/CONNECTIONS of a SEQUENCE are rewritten when present; INTERFACE and PREOPERATIONS are read-only. A condition still containing a construct shown as generic 'PartName(args)' is refused. A new GRAPH block is made by cloning an existing GRAPH block of the PLC (picked automatically) and reshaping it. The write recompiles the block and reports errors.
- Whole-block STL ('.awl'): AWL text as TIA Portal's 'Generate source' produces it, block name in the header unchanged. A block with embedded STL networks is only written through its raw XML.
- Instance DB: its .s7dcl ('DATA_BLOCK ""x"" ... : FB_y'); the FB must exist or be in the same write. A write doesn't make the instance DB of a new FB by itself, but notes a called block that isn't there.
- Raw XML ('<name>.xml' of a block, UDT or PLC tag table): SimaticML as read; replaces the whole object (a table's removed tags go too), or creates it - also GRAPH blocks and blocks with embedded STL networks. Its <Name> must match the file name.
- PLC tag table CSV: Name, DataType, LogicalAddress, Comment, ExternalAccessible, ExternalVisible, ExternalWritable (True/False). Rows update or add tags; an empty cell leaves that value unchanged (but clears the Comment in a tree read from this project); removing a row deletes that tag (not when writing a tree read from another project). Renaming a tag in the CSV deletes it and makes a new one, breaking references - use rename_plc_tag.
- HMI tag table CSV: Name, DataType, Address, Connection, PlcName, PlcTag, Comment, AcquisitionCycle, Length. Bind to a PLC tag with Connection + PlcTag (dot-qualified for a DB member); DataType then follows from the PLC tag. PlcName is ignored on write. AcquisitionCycle (e.g. T1s) only on PLC-bound tags. Length (only in a tree read with hmiTagLength=true; without the column lengths stay unchanged) is the maximum length of a String/WString tag, empty for other types; only writable on internal tags (a PLC-bound tag has its PLC tag's length). Rows and removed rows as for PLC tag tables; rename with rename_hmi_tag.
- Watch table CSV ('Watch and force tables/<group path>/<table>.csv'): Name (symbol or address as typed in TIA Portal, e.g. ""Motor_DB"".Status.Running or %M10.0), DisplayFormat (Bool, DEC_signed, DEC_unsigned, Hex, Bin, Float, ...; empty: TIA Portal picks one by data type), ModifyValue, MonitorTrigger and ModifyTrigger (empty: Permanent), and one 'Comment [culture]' column per language. A comment row has // as Name and its text in the Comment columns ('// text' in Name also works for the first language); a blank row is all empty. Rows keep their order. The modify checkbox isn't exported and Openness can't set it: after a write, which replaces the whole table, every box is unticked and the user ticks it in TIA Portal. A write replaces the whole table (or creates it): TIA Portal must first resolve every row - otherwise nothing is written and the rows it can't resolve are listed (a symbol that doesn't exist yet, or a block member of a block not yet compiled: compile and write again); a dry run skips that check. The force table ('Force table.csv', same columns with ForceValue, no ModifyTrigger) is read-only.
- PLC alarm text list CSV ('PLC alarm text lists/<list>.csv'): From, To, Text [language]... Only existing user lists (create a new list in TIA Portal). The write patches a fresh export of all lists and imports it, so other lists are untouched; a removed row deletes that entry (not when writing a tree read from another project); a language column left out stays unchanged. Every list's language must be a project language.
- WinCC Unified text list CSV ('Text lists/<list>.csv'): the same columns as a PLC alarm text list; To = From for a single value. The default entry (the text for any value no other row has) is the row From = Default, To empty - not 0,0, which is the value 0. A new file creates the list (the HMI needs at least one list already, made in TIA Portal). The write patches a fresh export of all lists of the HMI, imports it and checks the result, so other lists are untouched; a removed row deletes that entry (not when writing a tree read from another project); a language column left out stays unchanged. Show a list on a screen with a SymbolicIOField's ""ResourceList"": ""<list>"". Delete a list with delete_hmi_text_list.
- Classic WinCC VB script .vbs: the code only; it is patched into a fresh export of the script, name/type/parameters stay. A new script needs its .xml.
- Classic WinCC screen, screen template or pop-up screen ('Screens/<group path>/<screen>/<screen>.screen.hmi.yml' with .screen.TextLibrary.hmi.yml and .screen.FontLibrary.hmi.yml): the same layout as a Unified screen, but with classic's own names (ObjectType: Hmi.Screen.Button, ScreenItems, Events/Press/EventHandler/FunctionListEntries). 'X AS Link' refers to another object by name (a tag, screen, ...), X AS Ref: '@Screen' to the screen itself, 'X AS Double'/'AS Int32'/'AS String' gives the type of a function parameter. Values at their default are left out; what you leave out is gone or back at its default. Colors are names or 0xFFRRGGBB. A write replaces the whole screen, so a screen with objects Openness doesn't export (a trend or alarm view, ...; the read notes it) is refused. Move a line, polyline or polygon by its Points. Copy a screen by copying its folder and giving the folder, every file and the name below 'Screens:' the new name, and the screen a Number not used by another screen (left out, it is 1).
- Classic WinCC XML (screens, templates, pop-ups, tag tables, VB scripts, text lists): native Openness XML as read; <Name> must match the file name. A new screen needs a <Number> not used by another screen - checked before the import (a duplicate number makes TIA Portal V21 terminate itself).
- WinCC Unified global script modules ('Scripts/<module>.js', TIA Portal's own export): read-only. write_source_tree refuses an edited or new module; create, change or delete it in TIA Portal, then read it again.
- WinCC Unified screen ('Screens/<group path>/<screen>/', the files of TIA Portal V21.1's own export): <screen>.screen.hmi.yml (the screen), .screen.TextLibrary.hmi.yml and .screen.FontLibrary.hmi.yml (texts per language and fonts, referred to as TextLibrary.Text_1), .screen.VirtualEventModule.hmi.js and .screen.VirtualTriggerModule.hmi.js (the scripts of events and of script dynamizations); a file is absent when it would be empty. An import replaces the whole screen with what the files hold, or refuses them and changes nothing: what you leave out is gone or back at its default. A new item needs only its ObjectType, position and what differs from the default; the order of Items is the z-order. A text must be a reference: add it to the TextLibrary file. Removing an item that had a ValueConverter means removing that entry below ValueConverters too. TIA Portal renumbers texts, converters and entries, so read the file again before the next edit (the write refreshes it). Copy a screen by copying its folder and giving the folder, every file, the name below 'Screens:' and the ScriptFile entries the new name. A screen name can't contain a '.'. An existing screen stays in its group. HMI tags and property names that don't exist are imported without an error by TIA Portal; write_source_tree warns about them. Property names are the Openness names (describe_hmi_item_type).
  On TIA Portal V21, which has no such export, TiaMcp makes these files from the Openness object model and writes only what differs from the screen in the project; groups, layers, fonts Openness has no name for, formulas and the axis of a trend are not in the files and stay as they are. It can't change the order or layer of items or put new items in a group (a warning says so). A new screen takes about 0.2 s per item; failures are reported per property and the rest still applies.
- WinCC Unified screen in its raw format ('.json', the Openness object model; pass the item as ""HMI screen 'Main' [json]"" to read_source_tree; a .json left by an older TiaMcp can be written as it is, and is read back as the files above): the screen's properties plus ""items"", one object per screen item with ""name"", ""type"" (see describe_hmi_item_type) and its properties under their Openness names; parts are nested objects, part lists arrays. Colors '#AARRGGBB', enums by member name, texts plain text in the editing language. Reserved keys: ""dynamizations"" ({""<Property>"": ""<HMI tag>""} or {""type"": ""Script"", ...}), ""events"" ({""<EventType>"": ""<JS code>""}), ""propertyEvents"" ({""<Property>:Change"": ...}). A FaceplateContainer has ""ContainedType"" (see list_library_types) and ""Interface"" (see read_faceplate_type): a plain value is static - a UDT-typed property takes the HMI tag name - and a binding is an object, {""type"": ""Tag"", ""Tag"": ""<HMI tag>""} or a script. Only values that differ from a new item are shown; leaving a property, dynamization or event out of the file doesn't reset it - set the default value, or null to remove a dynamization/script. Items are matched by name: a new name creates the item (appended - Openness has no z-order control), a changed type recreates it, a removed item is deleted (not when writing a tree read from another project). A new screen is created from a new file. Each property is set on its own; failures are reported per property and the rest still applies. SLOW: a screen is written item by item through Openness - a new screen (also a copy of an existing one: Openness can't copy Unified screens) or a forced write takes about 0.2 s per item, close to a minute for a screen of a few hundred items. An edit to a screen read into this tree writes only the changed properties and is fast. The read before and after each write adds a few seconds per screen.
- Hardware configuration ('Devices & networks/Hardware.yml', TIA Portal V21.1 and later): only values can be changed - parameters, an interface's IPv4 Address ('192.168.0.1/24'), its ProfinetDeviceName (add or remove the '- Type: ''Profinet''' entry to set the name or have TIA Portal generate it), InputAddress and OutputAddress. All changed values are written, or none when one is refused. Adding, removing or renaming a device or module, its type or slot, and network connections are refused: that is done in TIA Portal. A removed line doesn't reset a value. PLC tags don't move along with an I/O address. TIA Portal takes some wrong values without an error (a PROFINET device number used twice): have the user compile the hardware in TIA Portal. The .tia.lock.json and .skipped.txt are read-only.
- HMI alarms CSV: rows update or add alarms by name; in a tree read from this project a removed row deletes the alarm (a dry run names them). RaisedStateTag binds the trigger (a tag or member path whose base HMI tag exists); TriggerAddress is computed and read-only. EventText/InfoText are plain text in the editing language (formatted text stays a <body> fragment). AlarmClasses.csv: Name, Priority, Log; system classes accept no Priority change.

Writes in dependency order: UDTs, then tag tables, then blocks, with UDTs and blocks each split into layers by what their source references (nested UDTs first; global DBs and called FBs before their callers and instance DBs), compiling the PLC between UDT layers - imports can fail, or a UDT can silently lose nested start values, when what they reference isn't there yet.
Then the PLC alarm text lists, then the watch tables. An HMI is written tag tables and text lists before screens (a classic one text lists first, then tag tables, VB scripts, templates and pop-ups, then screens).

itemList limits what is considered, as lines from list_project or _export_summary.txt (a file path, or the lines inline; the OK status column is optional; the software header can be left out when only one software has items of that kind); all=true writes those items even if unchanged. Set dryRun to preview what would be created/updated/skipped/refused, including per existing tag table the new tags and the tags its CSV would delete.

In a Multiuser local session, an item another user has marked, or that the server has newer changes of, is refused (FAILED) - checked again right before writing; force=true writes it anyway. Refresh the local session in the TIA Portal GUI and read the item again first.

An item whose write FAILED but changed the project anyway (some tag rows or screen items written) keeps its edited file, and can be written again after fixing the cause without force=true.

Writes '<sourceDirectory>/_import_report.txt' with one CREATED/UPDATED/SKIPPED/FAILED line per item (per row for alarms). Returns that report for a small write; for a larger one, the counts per software plus every SKIPPED line and the first FAILED lines. Tag rows that fail the same way are reported as one line. Both end with the time per phase. '_progress.log' shows what the write is doing while it runs (also sent as MCP progress notifications). A cancel before the first item is written changes nothing; after that, the items not written yet are SKIPPED and what was written is read back.")]
    public Task<string> WriteSourceTree(
        [Description("Root directory of the source tree, as passed to read_source_tree. A folder no read went into (e.g. a few files copied out of a read tree, laid out the same way) is written as a whole, without change checks.")] string sourceDirectory,
        [Description("Optional: consider only these items - lines from list_project or _export_summary.txt, as a file path or inline. Omit to consider the whole tree, including new files.")] string? itemList = null,
        [Description("Write every item considered, not only those changed or added since read_source_tree. Default false.")] bool all = false,
        [Description("Create items that don't yet exist in the connected project. Default true.")] bool createMissing = true,
        [Description("Overwrite items that already exist in the connected project. Default true.")] bool overwriteExisting = true,
        [Description("Also overwrite items that were changed in TIA Portal since read_source_tree, discarding those changes. Default false.")] bool force = false,
        [Description("Preview only - report what would happen without writing any changes.")] bool dryRun = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) => Safe(async () =>
    {
        if (!_session.IsConnected) return "Not connected. Call tia_connect first.";

        using var progressLog = new ProgressLog(Directory.Exists(sourceDirectory) ? sourceDirectory : null, $"write_source_tree{(dryRun ? " (dry run)" : "")} - project {_session.ProjectName}", progress, cancellationToken);
        progressLog.Phase("check files", cancellable: true);

        var manifest = SourceTreeManifest.Load(sourceDirectory);
        // A tree read from another project (e.g. restoring into an emptied copy) isn't a working
        // copy of this one: all of it is written, and nothing is compared with or refreshed from it.
        var workingCopy = manifest != null && manifest.Project == _session.ProjectName;
        var software = await _session.ListSoftwareAsync();
        var notes = workingCopy ? MoveToProjectTreeNames(sourceDirectory, manifest!, software) : new List<string>();
        var projectDevices = await Devices(null);
        // By either name: a tree without a manifest (generated, or from another project) keeps the
        // folder names it was made with.
        DeviceFamily? FamilyOf(string device) =>
            string.Equals(device, HardwareKind.DeviceName, StringComparison.OrdinalIgnoreCase) && projectDevices.Any(d => d.Family == DeviceFamily.Project) ? DeviceFamily.Project :
            software.Where(s => string.Equals(s.Name, device, StringComparison.OrdinalIgnoreCase) || string.Equals(s.SoftwareName, device, StringComparison.OrdinalIgnoreCase))
                .Select(s => (DeviceFamily?)projectDevices.First(d => d.Name == s.Name).Family).FirstOrDefault();

        List<ImportListItem> items;
        var invalidCount = 0;
        if (!string.IsNullOrEmpty(itemList) || manifest == null)
        {
            var listPath = string.IsNullOrEmpty(itemList) ? Path.Combine(sourceDirectory, "_export_summary.txt") : itemList!;
            List<ImportListItem> allItems;
            if (string.IsNullOrEmpty(itemList) && !File.Exists(listPath))
            {
                // No read here (e.g. a few files copied out of a read tree): the files laid out as
                // a read lays them out, in a folder named after one of the project's PLCs or HMIs.
                allItems = Directory.Exists(sourceDirectory)
                    ? NewItemsInTree(sourceDirectory, new SourceTreeManifest(), FamilyOf).Where(i => FamilyOf(i.DeviceName) != null).ToList()
                    : new List<ImportListItem>();
                if (allItems.Count == 0)
                    return $"No itemList given, and '{sourceDirectory}' holds no source tree: no _export_summary.txt, and no source files in a folder named after a PLC or HMI of this project (<PLC or HMI>/<section>/..., as read_source_tree lays them out). " +
                           "Run read_source_tree first, or pass itemList - which also writes just some items of a read tree.";
            }
            else
            {
                var unknownLines = new List<string>();
                var listFile = File.Exists(listPath);
                allItems = ParseSourceTreeList(listFile ? File.ReadAllText(listPath) : itemList!, unknownLines);
                if (allItems.Count == 0) return $"No items recognized in the given list. {ItemListExample}";
                // TiaMcp's own lists hold other lines too.
                if (unknownLines.Count > 0 && !(listFile && Path.GetFileName(listPath).ToLowerInvariant() is ("_export_summary.txt" or "_project_list.txt")))
                    notes.Add($"{unknownLines.Count} line(s) of the list name no item and were left out: {string.Join(", ", unknownLines.Take(5).Select(l => $"'{l}'"))}{(unknownLines.Count > 5 ? ", ..." : "")}. {ItemListExample}");
            }
            // Lines above any software header: the software that alone has items of that kind.
            for (var i = 0; i < allItems.Count; i++)
            {
                var item = allItems[i];
                if (item.DeviceName != "") continue;
                var candidates = projectDevices.Where(d => SourceKinds.All.Any(k => k.Name == item.Kind && k.Family == d.Family)).Select(d => d.Name).ToList();
                if (candidates.Count != 1)
                    return $"{Describe(item.Kind, item.GroupPath, item.ItemName)} has no software header above it, and the project has {(candidates.Count == 0 ? "no software" : $"more than one software ({string.Join(", ", candidates)})")} it can belong to. {ItemListExample}";
                allItems[i] = new ImportListItem(candidates[0], item.Kind, item.GroupPath, item.ItemName, item.Ok);
            }
            // A working copy's folders are under the project-tree name; a line may still use the
            // software name (an itemList from before the move).
            if (workingCopy)
                allItems = allItems.Select(i => software.FirstOrDefault(s => string.Equals(s.SoftwareName, i.DeviceName, StringComparison.OrdinalIgnoreCase)) is { } s && s.Name != i.DeviceName
                    ? new ImportListItem(s.Name, i.Kind, i.GroupPath, i.ItemName, i.Ok)
                    : i).ToList();
            // A label is split at its last '/', but an item name can hold a '/' itself
            // ("Group/Pump 1/2"): the manifest knows where the group path ends.
            if (manifest != null)
                allItems = allItems.Select(i => manifest.Items.FirstOrDefault(m => m.Device == i.DeviceName && m.Kind == i.Kind
                        && string.Equals(Label(m.GroupPath, m.Name), Label(i.GroupPath, i.ItemName), StringComparison.OrdinalIgnoreCase)) is { } m
                    ? new ImportListItem(i.DeviceName, i.Kind, m.GroupPath, m.Name, i.Ok)
                    : i).ToList();
            invalidCount = allItems.Count(i => !i.Ok);
            items = allItems.Where(i => i.Ok).ToList();
        }
        else
        {
            items = manifest.Items.Where(i => i.Ok)
                .Select(i => new ImportListItem(i.Device, i.Kind, i.GroupPath, i.Name, true))
                .Concat(NewItemsInTree(sourceDirectory, manifest, FamilyOf))
                .ToList();
        }

        if (manifest == null)
            notes.Add("No _manifest.json in the tree (generated, or read by an older version): every listed item is written, without change or conflict checks, and nothing is read back into the tree.");
        else if (!workingCopy)
            notes.Add($"The tree was read from project '{manifest.Project}', not the connected '{_session.ProjectName}': every listed item is written, and nothing is compared with or refreshed from this project.");
        // Not moved (see MoveToProjectTreeNames), but worth knowing: a read names these folders differently.
        if (!workingCopy)
            foreach (var s in software.Where(s => !string.Equals(DirName(s.SoftwareName), DirName(s.Name), StringComparison.OrdinalIgnoreCase)
                    && items.Any(i => string.Equals(i.DeviceName, s.SoftwareName, StringComparison.OrdinalIgnoreCase))))
                notes.Add($"'{DirName(s.SoftwareName)}/' is named after the software; read_source_tree names it '{DirName(s.Name)}/', as TIA Portal's project tree shows it. Both work here; rename the folder (and a generator's output path) to match a read tree.");

        // The format each item is written from; unchanged items are left out unless all is set.
        var toWrite = new List<ImportListItem>();
        var refused = new List<(ImportListItem Item, string Reason)>();
        var unchanged = 0;
        foreach (var item in items)
        {
            // A working copy is checked against the project under the project-tree names; files
            // left in a folder of the software name (one that couldn't be moved) would skip that check.
            if (workingCopy && software.FirstOrDefault(s => string.Equals(s.SoftwareName, item.DeviceName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(s.Name, item.DeviceName, StringComparison.OrdinalIgnoreCase)) is { } renamed)
            {
                refused.Add((item, $"is in '{DirName(item.DeviceName)}/', but this tree has '{renamed.SoftwareName}' under the name TIA Portal's project tree shows, '{DirName(renamed.Name)}/'. Move its files there (or remove them), and write again."));
                continue;
            }
            var entry = workingCopy ? manifest!.Find(item.DeviceName, item.Kind, item.ItemName) : null;
            var (format, state, error) = WriteFormat(sourceDirectory, item, SourceKinds.Find(item.Kind, FamilyOf(item.DeviceName))!, entry, workingCopy);
            if (error != null) { refused.Add((item, error)); continue; }
            if (state == DiskState.Deleted)
            {
                notes.Add($"{Describe(item.Kind, item.GroupPath, item.ItemName)}: its files were deleted from the tree. That doesn't delete it in the project - use the delete_* tool for that.");
                continue;
            }
            if (state == DiskState.Unchanged && !all) { unchanged++; continue; }
            item.Format = format;
            toWrite.Add(item);
        }
        if (unchanged > 0) notes.Add($"{unchanged} item(s) unchanged since read_source_tree were not written (all=true writes them anyway).");
        items = toWrite;

        await _session.ClearHmiClassicScreenNumbersAsync();

        // Checked before the change check, which exports the block once more.
        var checkChanges = workingCopy && !force;
        refused.AddRange(await ExportedTooOften(sourceDirectory, items, checkChanges, FamilyOf));
        items = items.Where(i => !refused.Any(r => r.Item == i)).ToList();

        var conflicts = new List<(ImportListItem Item, string Reason)>();
        if (checkChanges && items.Count > 0)
        {
            conflicts = await FindConflicts(manifest!, items, progressLog);
            items = items.Where(i => !conflicts.Any(c => c.Item == i)).ToList();
        }
        conflicts.AddRange(refused);

        // Multiuser: an item another user has marked, or that the server has newer changes of,
        // would conflict on commit - checked again now, the read's mark state may be old.
        if (_session.IsMultiuser && !force && items.Count > 0)
        {
            progressLog.Phase("Multiuser marks", cancellable: true);
            var marks = await MarkStates(items.Select(i => (i.DeviceName, i.Kind, i.ItemName)).ToList(), progressLog);
            foreach (var item in items)
            {
                if (!marks.TryGetValue((item.DeviceName, item.Kind, item.ItemName), out var m)) continue;
                if (m.ByOthers > 0)
                    conflicts.Add((item, $"{m.Describe()}. Another user is working on it; writing it here would conflict when either of you commits. Coordinate with them - or pass force=true."));
                else if (m.NotUpToDate > 0)
                    conflicts.Add((item, $"{m.Describe()}. The server has newer changes of it: refresh the local session in the TIA Portal GUI, read the item again (keep a copy of your edit), merge and write again - or pass force=true."));
            }
            items = items.Where(i => !conflicts.Any(c => c.Item == i)).ToList();
        }

        var startedAt = DateTime.Now;
        var summary = new StringBuilder();
        summary.AppendLine($"Source tree write - {startedAt:yyyy-MM-dd HH:mm:ss}{(dryRun ? " (dry run)" : "")}");
        summary.AppendLine($"Project: {_session.ProjectName}");
        summary.AppendLine($"Source: {sourceDirectory}");
        summary.AppendLine();

        // The tool result: per software its counts plus every line that isn't a success. The full
        // report, one line per item (per alarm row), goes to _import_report.txt only - it can be
        // longer than a tool result may be.
        var compact = new StringBuilder();
        var written = new List<ImportListItem>();
        var touched = new List<ImportListItem>();
        int totalCreated = 0, totalUpdated = 0, totalSkipped = 0, totalFailed = 0;
        foreach (var deviceGroup in items.Concat(conflicts.Select(c => c.Item)).GroupBy(i => i.DeviceName, StringComparer.OrdinalIgnoreCase))
        {
            var deviceName = deviceGroup.Key;
            var deviceDir = Path.Combine(sourceDirectory, DirName(deviceName));
            var deviceItems = deviceGroup.Where(items.Contains).ToList();
            var family = FamilyOf(deviceName);
            var isHmi = family is DeviceFamily.HmiUnified or DeviceFamily.HmiClassic || (family == null && deviceGroup.All(i => i.Kind.StartsWith("HMI")));
            summary.AppendLine(isHmi ? $"=== {deviceName} (HMI) ===" : $"=== {deviceName} ===");

            var logs = new List<WriteLog>();
            var conflictLog = new WriteLog();
            conflictLog.Failed.AddRange(conflicts.Where(c => deviceGroup.Contains(c.Item)).Select(c => $"{Describe(c.Item.Kind, c.Item.GroupPath, c.Item.ItemName)}: {c.Reason}"));
            logs.Add(conflictLog);

            // Each kind in the registry's write order, which puts what an item references first.
            var kinds = family == null ? new List<ISourceKind>() : SourceKinds.Of(family.Value).ToList();
            var context = new WriteContext(_session, deviceName, sourceDirectory, deviceDir, createMissing, overwriteExisting, dryRun, workingCopy,
                workingCopy ? manifest : null, workingCopy && !force ? manifest : null, written, progressLog);
            // From here on the project changes: a cancel stops starting new writes, and what was
            // written is still read back.
            progressLog.Phase("write");
            foreach (var kind in kinds)
            {
                var kindItems = deviceItems.Where(i => i.Kind == kind.Name).ToList();
                if (kindItems.Count == 0) continue;
                if (progressLog.Cancelled)
                {
                    var cancelled = new WriteLog();
                    cancelled.Skipped.AddRange(kindItems.Select(i => $"{Describe(i.Kind, i.GroupPath, i.ItemName)} - not written, the call was cancelled"));
                    logs.Add(cancelled);
                    continue;
                }
                progressLog.Note($"{deviceName}: {(kind.FixedName != null ? kind.Name : $"{kindItems.Count} {kind.Name}(s)")}");
                logs.Add(await kind.Write(context, kindItems));
            }
            touched.AddRange(context.Touched);
            notes.AddRange(logs.SelectMany(l => l.Notes));

            var unknown = new WriteLog();
            unknown.Failed.AddRange(deviceItems.Where(i => !kinds.Any(k => k.Name == i.Kind)).Select(i => family == null && i.Kind == HardwareKind.KindName
                ? $"{i.Kind}: {HardwareKind.NeedsV21_1}"
                : family == null
                ? $"{Describe(i.Kind, i.GroupPath, i.ItemName)}: the project has no PLC or HMI software named '{deviceName}'"
                : $"{Describe(i.Kind, i.GroupPath, i.ItemName)}: a {i.Kind} can't be written to {(family == DeviceFamily.Project ? $"'{deviceName}'" : family == DeviceFamily.Plc ? "a PLC" : family == DeviceFamily.HmiClassic ? "a classic WinCC HMI" : "a WinCC Unified HMI")}"));
            logs.Add(unknown);

            // See ISourceKind.XmlNeedsCompile.
            if (workingCopy && written.Any(w => string.Equals(w.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)
                    && kinds.Any(k => k.Name == w.Kind && k.XmlNeedsCompile)
                    && (w.Format == SourceFormat.Xml || manifest!.Find(w.DeviceName, w.Kind, w.ItemName)?.WritableFiles.Any(f => f.Value.Format == SourceFormat.Xml) == true)))
            {
                progressLog.Phase("compile");
                progressLog.Item(deviceName);
                var compile = await _session.CompileAsync(deviceName);
                notes.Add($"Compiled '{deviceName}' so the written items can be read back as XML: {compile.State}, {compile.ErrorCount} error(s), {compile.WarningCount} warning(s).");
            }

            foreach (var log in logs)
            {
                foreach (var line in log.Created) summary.AppendLine($"  CREATED  {line}");
                foreach (var line in log.Updated) summary.AppendLine($"  UPDATED  {line}");
                foreach (var line in log.Skipped) summary.AppendLine($"  SKIPPED  {line}");
                foreach (var line in log.Failed) summary.AppendLine($"  FAILED   {line}");
                totalCreated += log.Created.Count;
                totalUpdated += log.Updated.Count;
                totalSkipped += log.Skipped.Count;
                totalFailed += log.Failed.Count;
            }
            summary.AppendLine();

            compact.AppendLine($"{(isHmi ? $"=== {deviceName} (HMI) ===" : $"=== {deviceName} ===")} {logs.Sum(l => l.Created.Count)} created, " +
                               $"{logs.Sum(l => l.Updated.Count)} updated, {logs.Sum(l => l.Skipped.Count)} skipped, {logs.Sum(l => l.Failed.Count)} failed");
            foreach (var line in logs.SelectMany(l => l.Skipped)) compact.AppendLine($"  SKIPPED  {line}");
            var failed = logs.SelectMany(l => l.Failed).ToList();
            foreach (var line in failed.Take(MaxFailedLines)) compact.AppendLine($"  FAILED   {line}");
            if (failed.Count > MaxFailedLines) compact.AppendLine($"  ... and {failed.Count - MaxFailedLines} more FAILED, see the full report");
        }

        if (invalidCount > 0)
        {
            notes.Add($"{invalidCount} line(s) in the list were FAILED/STALE in the source export and were not written.");
            totalSkipped += invalidCount;
        }

        // What TIA Portal made of the written items (it normalizes e.g. quoting) becomes the tree's
        // new baseline, so the next write sees them as unchanged.
        if (workingCopy && written.Count + touched.Count > 0) progressLog.Phase("read back", total: written.Count + touched.Count);
        if (workingCopy && written.Count > 0)
        {
            var (exported, _) = await ExportItems((device, kind, _, name) => ReadBackFormats(written, manifest, device, kind, name), null, manifest, progressLog, upgrade: true);
            notes.AddRange(WriteExport(sourceDirectory, manifest!, exported, written: true));
            notes.Add($"Refreshed the {exported.Count(e => e.Ok)} written item(s) in the tree from the project.");
        }
        // A partly failed write changed the project, not the tree: what was written would look
        // like a change made in TIA Portal and make the next write of these items refuse.
        if (workingCopy && touched.Count > 0)
        {
            var (exported, _) = await ExportItems((device, kind, _, name) => touched.Any(t => t.Is(device, kind, name)) ? Array.Empty<string>() : null, null, manifest, progressLog);
            RecordProjectState(sourceDirectory, manifest!, exported);
            notes.Add($"{exported.Count(e => e.Ok)} FAILED item(s) were partly written to the project. Their files still hold your edit; fix the cause and write them again (no force=true needed).");
        }
        if (workingCopy && written.Count + touched.Count > 0)
        {
            await RecordMarks(manifest!, written.Concat(touched).Select(i => (i.DeviceName, i.Kind, i.ItemName)).ToList(), progressLog);
            manifest!.Save(sourceDirectory);
            File.WriteAllText(Path.Combine(sourceDirectory, "_export_summary.txt"), FormatSummary(sourceDirectory, manifest));
        }

        var footer = new StringBuilder();
        if (progressLog.Cancelled) notes.Add("Cancelled: the items not written yet are SKIPPED; what was written was read back into the tree.");
        foreach (var note in notes) footer.AppendLine(note);
        if (totalCreated + totalUpdated + totalFailed + totalSkipped == 0 && !dryRun) footer.AppendLine("Nothing to write.");
        footer.AppendLine($"Done: {totalCreated} created, {totalUpdated} updated, {totalSkipped} skipped, {totalFailed} failed. Finished {DateTime.Now:yyyy-MM-dd HH:mm:ss} (started {startedAt:HH:mm:ss}).");
        footer.AppendLine($"Time: {progressLog.Timings}.");

        var summaryText = summary.Append(footer).ToString();
        var reportPath = Path.Combine(sourceDirectory, "_import_report.txt");
        File.WriteAllText(reportPath, summaryText);
        if (totalCreated + totalUpdated + totalSkipped + totalFailed <= 30) return summaryText;
        return compact.Append(footer).AppendLine($"Full report, one line per item: {reportPath}").ToString();
    });

    private enum DiskState { Unchanged, Changed, Deleted }

    // The format an item is written from, and whether it was edited since the last read. For an
    // item of the working copy that the last read wrote (entry): the one format whose files were
    // edited - an edit in two formats is refused, only one can be written - or, unedited, the first
    // format it has in the tree. For anything else (a new file, a tree from another project or
    // without manifest): the first format of the kind whose file is there - so its own format
    // before the raw XML - except that a new item of the working copy in two formats is refused.
    private static (string? Format, DiskState State, string? Error) WriteFormat(string root, ImportListItem item, ISourceKind kind, SourceTreeItem? entry, bool workingCopy)
    {
        var dir = ItemDir(item.DeviceName, item.Kind, item.GroupPath);
        var stem = ItemStem(item.Kind, item.ItemName);
        var present = kind.Formats.Where(f => File.Exists(Path.Combine(root, MainFile(dir, stem, f)))).ToList();
        if (entry == null)
        {
            if (workingCopy && present.Count > 1)
                return (null, DiskState.Changed, $"is new in the tree in more than one format ({string.Join(", ", present)}). Keep the file of one format only, and write again.");
            return (present.FirstOrDefault(), DiskState.Changed, null);
        }

        var edited = EditedFormats(root, entry, kind, dir, stem);
        if (edited.Count > 1)
            return (null, DiskState.Changed, $"was edited in more than one format ({string.Join(", ", edited)}), and only one can be written. Undo the edit in all but one of them, or read the item again to bring them in line.");
        if (edited.Count == 1) return (edited[0], DiskState.Changed, null);
        if (present.Count == 0 && entry.WritableFiles.Any()) return (null, DiskState.Deleted, null);
        return (present.FirstOrDefault(), DiskState.Unchanged, null);
    }

    // The formats of an item whose files on disk differ from what read_source_tree last wrote: a
    // changed or deleted file of a format that still has files, or a file the read didn't produce
    // (e.g. a .s7res added next to a .s7dcl, or an .xml next to a .csv). A format whose files were
    // all deleted is not an edit.
    private static List<string> EditedFormats(string root, SourceTreeItem entry, ISourceKind kind, string dir, string stem)
    {
        var edited = new List<string>();
        foreach (var format in entry.WritableFiles.GroupBy(f => f.Value.Format))
        {
            var present = format.Where(f => File.Exists(Path.Combine(root, f.Key))).ToList();
            if (present.Count == 0) continue;
            if (present.Count < format.Count() || present.Any(f => SourceTreeManifest.Hash(File.ReadAllText(Path.Combine(root, f.Key))) != f.Value.Hash))
                edited.Add(format.Key);
        }

        foreach (var format in kind.Formats.Where(f => !edited.Contains(f)))
        {
            var files = new List<string> { MainFile(dir, stem, format) };
            if (format == SourceFormat.S7dcl) files.Add($"{dir}/{Sanitize(stem)}.s7res");
            if (format == SourceFormat.HmiYml) files.AddRange(ScreenFiles(root, dir, stem));
            if (files.Any(path => File.Exists(Path.Combine(root, path)) && !entry.Files.Keys.Contains(path, StringComparer.OrdinalIgnoreCase)))
                edited.Add(format);
        }
        return edited;
    }

    // Source files in the tree that no read put there: new items to create. Kind and group path
    // follow from the folder (see ItemDir), the name from the file name.
    private static List<ImportListItem> NewItemsInTree(string root, SourceTreeManifest manifest, Func<string, DeviceFamily?> familyOf)
    {
        // A file a read put there belongs to its item even when the file name doesn't give the
        // item name back ('/' in a block name, replaced characters).
        var readFiles = new HashSet<string>(manifest.Items.SelectMany(i => i.Files.Keys), StringComparer.OrdinalIgnoreCase);
        var found = new List<ImportListItem>();
        foreach (var deviceDir in Directory.GetDirectories(root).Where(d => Path.GetFileName(d) != BaseDirName))
        {
            var dirName = Path.GetFileName(deviceDir);
            var device = manifest.Items.Select(i => i.Device).FirstOrDefault(d => DirName(d) == dirName) ?? dirName;

            // The group each folder holds per the last read: a folder doesn't always give the group
            // path back ('/' in a group name, trailing spaces and dots, replaced characters).
            var groupOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in manifest.Items.Where(i => i.Device == device && !string.IsNullOrEmpty(i.GroupPath)))
                groupOf[ItemDir(item.Device, item.Kind, item.GroupPath)] = item.GroupPath;

            // Two kinds can share a section (classic and Unified HMI screens and tag tables; watch
            // and force tables): a file is new for the first kind of the device's family it fits
            // (any family for a device the project doesn't have), not for the ones after it.
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var family = familyOf(device);
            foreach (var kind in SourceKinds.All.Where(k => family == null || k.Family == family))
            {
                var sectionDir = Path.Combine(deviceDir, kind.Section);
                if (!Directory.Exists(sectionDir)) continue;
                foreach (var file in Directory.GetFiles(sectionDir, "*", SearchOption.AllDirectories))
                {
                    var fileName = Path.GetFileName(file);
                    var ext = kind.Formats.Select(SourceFormat.Extension).FirstOrDefault(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));
                    if (ext == null || SourceTreeManifest.IsReadOnlyCompanion(fileName) || claimed.Contains(file)) continue;
                    if (readFiles.Contains(file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, '/').Replace(Path.DirectorySeparatorChar, '/'))) continue;

                    var stem = fileName.Substring(0, fileName.Length - ext.Length);
                    var relDir = Path.GetDirectoryName(file)!.Substring(sectionDir.Length).Trim(Path.DirectorySeparatorChar).Replace(Path.DirectorySeparatorChar, '/');
                    // A format with a folder per item: the group is the folder above that. A file
                    // outside such a folder is found too, so the write says where it belongs.
                    if (SourceFormat.HasItemFolder(SourceTreeManifest.FormatOf(fileName)) && string.Equals(relDir.Split('/').Last(), DirName(stem), StringComparison.OrdinalIgnoreCase))
                        relDir = relDir.Substring(0, Math.Max(0, relDir.LastIndexOf('/')));
                    if (kind.FixedName != null && (relDir != "" || !string.Equals(stem, kind.FixedName, StringComparison.OrdinalIgnoreCase))) continue;

                    var name = kind.FixedName == null ? stem : "";
                    claimed.Add(file);
                    if (manifest.Find(device, kind.Name, name) == null && !found.Any(i => i.Is(device, kind.Name, name)))
                        found.Add(new ImportListItem(device, kind.Name, groupOf.TryGetValue(ItemDir(device, kind.Name, relDir), out var groupPath) ? groupPath : relDir, name, true));
                }
            }
        }
        return found;
    }

    // Items to write that were changed in TIA Portal since read_source_tree - their export now
    // differs from what the manifest recorded - or that are new in the tree but already exist in
    // the project. Writing them would discard what was done in TIA Portal.
    private async Task<List<(ImportListItem Item, string Reason)>> FindConflicts(SourceTreeManifest manifest, List<ImportListItem> items, ProgressLog progress)
    {
        progress.Phase("change check", cancellable: true, total: items.Count);
        var (current, _) = await ExportItems((device, kind, _, name) => items.Any(i => i.Is(device, kind, name)) ? Array.Empty<string>() : null, null, manifest, progress);
        var conflicts = new List<(ImportListItem, string)>();
        // A block that can't be exported (inconsistent) may be written to repair it. A watch table
        // also fails while it is valid but not opened, so it could hide changes made in TIA Portal.
        foreach (var failed in current.Where(e => !e.Ok && e.Kind == WatchTableKind.Watch.Name))
            conflicts.Add((items.First(i => i.Is(failed.Device, failed.Kind, failed.Name)),
                $"can't be checked for changes in TIA Portal: {failed.Error} Keep a copy of your edit before reading it again - or pass force=true to overwrite the project's version."));
        foreach (var exported in current.Where(e => e.Ok))
        {
            var item = items.First(i => i.Is(exported.Device, exported.Kind, exported.Name));
            var entry = manifest.Find(exported.Device, exported.Kind, exported.Name);
            if (entry == null)
            {
                conflicts.Add((item, "already exists in the project, but was never read into this tree. Read it (read_source_tree with items; this overwrites the file, so keep a copy), merge, and write again - or pass force=true to overwrite the project's version."));
                continue;
            }

            var now = exported.Files.Where(f => !SourceTreeManifest.IsReadOnlyCompanion(f.Path))
                .ToDictionary(f => f.Path, f => SourceTreeManifest.Hash(f.Content), StringComparer.OrdinalIgnoreCase);
            var then = entry.WritableFiles.ToList();
            if (now.Count != then.Count || then.Any(f => !now.TryGetValue(f.Key, out var hash) || hash != f.Value.Hash))
                conflicts.Add((item, "changed in TIA Portal since read_source_tree. Read it again (read_source_tree with items; this overwrites the file, so keep a copy of your edit), merge, and write again - or pass force=true to overwrite the project's version."));
        }
        return conflicts;
    }

    // Existing blocks with a textual interface that TIA Portal V21 would terminate on overwriting:
    // exported more than once since the project was opened or the block last written, counting
    // the change check's export (see TiaConnection.ExportsSinceImport). Created blocks are fine.
    private async Task<List<(ImportListItem Item, string Reason)>> ExportedTooOften(string root, List<ImportListItem> items, bool changeCheck, Func<string, DeviceFamily?> familyOf)
    {
        var refused = new List<(ImportListItem, string)>();
        var existing = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(i => i.Kind == "block" && familyOf(i.DeviceName) == DeviceFamily.Plc && HasTextualInterface(root, i)))
        {
            if (!existing.TryGetValue(item.DeviceName, out var names))
                existing[item.DeviceName] = names = (await _session.ListBlocksAsync(item.DeviceName)).Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(item.ItemName)) continue;

            var exports = await _session.ExportsSinceImportAsync(item.DeviceName, item.ItemName);
            if (exports != null && exports + (changeCheck ? 1 : 0) <= 1) continue;
            var why = exports == null
                ? "this server attached to a project that was already open, so it can't tell how often the block was exported since"
                : $"this server exported it {exports} time(s) since{(changeCheck ? ", and the change check would export it once more" : "")}";
            var orForce = exports == 1 && changeCheck
                ? "; or, if the block wasn't changed in TIA Portal since it was read, write it with force=true (no change check)"
                : "";
            refused.Add((item, $"refused: it has a textual interface, and TIA Portal V21 terminates when it overwrites such a block that was exported (read) more than once since the project was opened or the block was last written - {why}. " +
                               $"Save the project (save_project), close it (close_project), open it again (tia_connect with projectPath) and write right away{orForce}."));
        }
        return refused;
    }

    // The block's .s7dcl in the tree declares a textual interface (S7_EditorMode := "[SCL,TextualInterface]").
    private static bool HasTextualInterface(string root, ImportListItem item)
    {
        var path = Path.Combine(root, ItemDir(item.DeviceName, item.Kind, item.GroupPath), Sanitize(item.ItemName) + SourceFormat.Extension(SourceFormat.S7dcl));
        return File.Exists(path) && File.ReadAllText(path).IndexOf("TextualInterface", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // Parses an item list - _export_summary.txt or list_project output, or a trimmed copy/excerpt of
    // either - into importable items; see write_source_tree. The status column is optional (a line
    // without one counts as OK). Unrecognized lines (headers, blank lines, the trailing 'Done: ...'
    // line, empty groups) are silently skipped, so callers don't need to strip them out first.
    // unknownLines gets the lines that are no header or item.
    private static List<ImportListItem> ParseSourceTreeList(string text, List<string> unknownLines)
    {
        var items = new List<ImportListItem>();
        string? currentDevice = null;

        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;

            var headerMatch = Regex.Match(trimmed, @"^===\s*(.+?)\s*===$");
            if (headerMatch.Success)
            {
                var name = headerMatch.Groups[1].Value;
                currentDevice = name.EndsWith(" (HMI)") ? name[..^" (HMI)".Length] : name;
                continue;
            }

            // A fixed-file kind by its file name, as read_source_tree's items take it.
            if (SourceKinds.All.FirstOrDefault(k => string.Equals(k.FixedName, trimmed, StringComparison.OrdinalIgnoreCase)) is { } fixedKind)
            {
                items.Add(new ImportListItem(currentDevice ?? "", fixedKind.Name, "", "", true));
                continue;
            }

            var itemMatch = SourceKinds.ListedItem.Match(trimmed);
            if (!itemMatch.Success) { unknownLines.Add(trimmed); continue; }

            var ok = itemMatch.Groups["status"].Value is "" or "OK";
            var label = itemMatch.Groups["label"].Value;
            var slash = label.LastIndexOf('/');
            var groupPath = slash >= 0 ? label[..slash] : "";
            var itemName = slash >= 0 ? label[(slash + 1)..] : label;

            // "": no header above it yet - write_source_tree picks the software by the kind.
            items.Add(new ImportListItem(currentDevice ?? "", itemMatch.Groups["kind"].Value, groupPath, itemName, ok));
        }

        return items;
    }

    private const string ItemListExample =
        "Expected lines as list_project or _export_summary.txt show them, under their software's header (it can be left out when only one software has items of that kind), e.g.:\n" +
        "=== PLC_1 ===\n  block 'Group/Main'\n  OK     udt 'Types/UDT_Motor'\n=== HMI_1 (HMI) ===\n  HMI tag table 'Tags'\n  HMI DiscreteAlarms";

    // The formats a written item is read back in: those it has in the tree (empty: see ExportItems).
    // A new item has none there yet, so it is read in its own format and the one it was written
    // from - otherwise a new item written from its .xml would leave that .xml untracked, and the
    // next write would take it for an edit.
    private static IReadOnlyCollection<string>? ReadBackFormats(List<ImportListItem> written, SourceTreeManifest? manifest, string device, string kind, string name)
    {
        var item = written.FirstOrDefault(w => w.Is(device, kind, name));
        if (item == null) return null;
        if (item.Format == null || manifest?.Find(device, kind, name) != null) return Array.Empty<string>();
        var own = SourceKinds.Find(kind)?.Formats.FirstOrDefault();
        return new[] { own, item.Format }.Where(f => f != null).Select(f => f!).Distinct().ToList();
    }

    // Exports every item include (device, kind, group path, name) selects - all of them when it's
    // null - from every PLC and HMI, or only deviceName's. Also returns the devices it went
    // through, so a caller can tell which manifest items it would have seen if they still existed.
    // formats (device, kind, group path, name) returns null to skip an item, or the formats to
    // read it in; an empty list (and no formats function) means the formats the tree already has
    // it in (manifest), else its own format. Formats a kind doesn't have are left out.
    // progress gets each item right before its export, counted per kind.
    // upgrade: read what the tree only has in an old format (IsOldScreenFormat) in its own format; not
    // for a comparison with the tree.
    private async Task<(List<ExportedItem> Items, List<string> Devices)> ExportItems(Func<string, string, string, string, IReadOnlyCollection<string>?>? formats, string? deviceName, SourceTreeManifest? manifest, ProgressLog? progress = null, bool openWatchTables = false, bool upgrade = false)
    {
        var options = ExportOptions.Of(manifest, openWatchTables);
        var items = new List<ExportedItem>();
        var devices = await Devices(deviceName);
        _exportNotes.Clear();
        foreach (var (family, device) in devices)
        {
            foreach (var kind in SourceKinds.Of(family))
            {
                IReadOnlyCollection<string>? Formats(string groupPath, string name)
                {
                    var requested = formats == null ? Array.Empty<string>() : formats(device, kind.Name, groupPath, name);
                    if (requested == null) return null;
                    if (requested.Count == 0 && !(upgrade && manifest?.Find(device, kind.Name, name)?.IsOldScreenFormat == true))
                        requested = manifest?.Find(device, kind.Name, name)?.WritableFiles.Select(f => f.Value.Format).Distinct().ToList() ?? new List<string>();
                    return requested.Where(kind.Formats.Contains).ToList();
                }
                await kind.Export(_session, device, Formats, options, items, progress == null ? null
                    : (index, count, groupPath, name) => progress.Item($"{device}: {kind.Name}", index, count, name == "" ? kind.Name : Label(groupPath, name)));
            }

            if (family == DeviceFamily.HmiClassic && formats == null)
            {
                var graphicLists = await _session.CountHmiClassicGraphicListsAsync(device);
                if (graphicLists > 0)
                    _exportNotes.Add($"SKIPPED {graphicLists} graphic list(s) of '{device}' - exporting a classic graphic list crashes TIA Portal V21 (InvalidCastException in UpdateOpenLinks)");
            }
        }

        return (items, devices.Select(d => d.Name).ToList());
    }

    // A tree read before software was named as TIA Portal's project tree shows it has its folders
    // under the software name ('HMI_RT_1' instead of its PC station 'PC_1'): those folders (and
    // their .base copies) and the manifest's entries move to the new name. A folder whose new name
    // is taken already is left where it is, with a note.
    private static List<string> MoveToProjectTreeNames(string root, SourceTreeManifest manifest, IReadOnlyList<ProjectSoftware> software)
    {
        var notes = new List<string>();
        foreach (var s in software)
        {
            var (from, to) = (DirName(s.SoftwareName), DirName(s.Name));
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) continue;
            var dirs = new[] { root, Path.Combine(root, BaseDirName) }.Select(d => (From: Path.Combine(d, from), To: Path.Combine(d, to))).Where(d => Directory.Exists(d.From)).ToList();
            var entries = manifest.Items.Where(i => string.Equals(i.Device, s.SoftwareName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (dirs.Count == 0 && entries.Count == 0) continue;
            if (dirs.Any(d => Directory.Exists(d.To)) || manifest.Items.Any(i => string.Equals(i.Device, s.Name, StringComparison.OrdinalIgnoreCase)))
            {
                notes.Add($"NOTE '{from}/' holds '{s.SoftwareName}', which TIA Portal's project tree names '{s.Name}' - but '{to}/' exists too, so it was left as it is. Merge or remove one of them.");
                continue;
            }
            foreach (var d in dirs) Directory.Move(d.From, d.To);
            foreach (var entry in entries)
            {
                entry.Device = s.Name;
                entry.Files = entry.Files.ToDictionary(f => f.Key.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase) ? to + f.Key.Substring(from.Length) : f.Key, f => f.Value);
            }
            notes.Add($"Moved '{from}/' to '{to}/': software '{s.SoftwareName}' is now named as TIA Portal's project tree shows it.");
        }
        // Saved right away: the folders have moved, whatever happens next.
        if (notes.Count > 0 && manifest.Project != null)
        {
            manifest.Save(root);
            File.WriteAllText(Path.Combine(root, "_export_summary.txt"), FormatSummary(root, manifest));
        }
        return notes;
    }

    // Whether an export differs from the item as the manifest recorded it, in the formats both have.
    private static bool Differs(SourceTreeItem before, ExportedItem now)
    {
        var formats = before.Files.Values.Select(f => f.Format).Intersect(now.Files.Select(f => SourceTreeManifest.FormatOf(f.Path))).ToHashSet();
        var then = before.Files.Where(f => formats.Contains(f.Value.Format)).ToDictionary(f => f.Key, f => f.Value.Hash, StringComparer.OrdinalIgnoreCase);
        var after = now.Files.Where(f => formats.Contains(SourceTreeManifest.FormatOf(f.Path))).ToDictionary(f => f.Path, f => SourceTreeManifest.Hash(f.Content), StringComparer.OrdinalIgnoreCase);
        return then.Count != after.Count || then.Any(f => !after.TryGetValue(f.Key, out var hash) || hash != f.Value);
    }

    // FAILED lines per software in write_source_tree's tool result; the full report has them all.
    private const int MaxFailedLines = 40;

    // Records items as the project has them now in the manifest (and the base copies the screen
    // diff works from), but leaves their files alone: they hold edits not yet in the project.
    private static void RecordProjectState(string root, SourceTreeManifest manifest, IEnumerable<ExportedItem> items)
    {
        foreach (var item in items.Where(i => i.Ok))
        {
            var entry = new SourceTreeItem { Device = item.Device, Kind = item.Kind, GroupPath = item.GroupPath, Name = item.Name, Formats = item.Formats.ToList(), Number = item.Number };
            foreach (var file in item.Files)
            {
                entry.Files[file.Path] = new SourceTreeFile { Hash = SourceTreeManifest.Hash(file.Content), Format = SourceTreeManifest.FormatOf(file.Path) };
                if (KeepsBase(file.Path)) WriteBase(root, file.Path, file.Content);
            }
            if (manifest.Find(item.Device, item.Kind, item.Name) is { IsOldScreenFormat: true } old) entry.Formats = old.Formats;
            manifest.Set(entry);
        }
    }

    // Writes exported items to disk and records them in the manifest. A failed item keeps no file
    // that looks current: what an earlier read left is renamed '.stale' (see MarkStale).
    // written: the items were just written to the project, so an edit in their files isn't lost.
    // Returns what to tell about files that moved to another format.
    private static List<string> WriteExport(string root, SourceTreeManifest manifest, IEnumerable<ExportedItem> items, bool written = false)
    {
        var upgraded = new List<string>();
        var kept = new List<string>();
        foreach (var item in items)
        {
            var dir = Path.Combine(root, ItemDir(item.Device, item.Kind, item.GroupPath));
            var stem = ItemStem(item.Kind, item.Name);
            var previous = manifest.Find(item.Device, item.Kind, item.Name);
            var entry = new SourceTreeItem { Device = item.Device, Kind = item.Kind, GroupPath = item.GroupPath, Name = item.Name, Formats = item.Formats.ToList(), Number = item.Number };
            if (!item.Ok)
            {
                entry.Ok = false;
                entry.Error = item.Error;
                entry.Formats = previous?.Formats ?? new List<string>();
                entry.Stale = MarkStale(dir, stem);
                manifest.Set(entry);
                continue;
            }

            // Files of an earlier read this one no longer produces - e.g. a .s7res whose last
            // comment was removed, or everything at the old place of an item moved to another group.
            if (previous != null)
            {
                if (previous.IsOldScreenFormat && item.Files.Any(f => SourceTreeManifest.FormatOf(f.Path) == SourceFormat.HmiYml))
                {
                    var raw = previous.WritableFiles.First().Value.Format;
                    upgraded.Add($"{Describe(item.Kind, item.GroupPath, item.Name)} [{raw}]");
                    if (!written) kept.AddRange(previous.Files.Where(f => KeepEdit(root, f.Key, f.Value.Hash)).Select(f => f.Key + EditedSuffix));
                }
                foreach (var old in previous.Files.Keys.Where(k => !item.Files.Any(f => string.Equals(f.Path, k, StringComparison.OrdinalIgnoreCase))))
                {
                    DeleteTreeFile(root, old);
                }
            }

            Directory.CreateDirectory(dir);
            ClearStale(dir, stem);
            foreach (var file in item.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, file.Path))!);
                File.WriteAllText(Path.Combine(root, file.Path), file.Content, new UTF8Encoding(file.Bom));
                entry.Files[file.Path] = new SourceTreeFile { Hash = SourceTreeManifest.Hash(file.Content), Format = SourceTreeManifest.FormatOf(file.Path) };
                if (KeepsBase(file.Path)) WriteBase(root, file.Path, file.Content);
            }
            manifest.Set(entry);
        }

        var notes = new List<string>();
        if (upgraded.Count > 0)
            notes.Add($"{upgraded.Count} screen(s) that this tree had as .json or .xml, from an older TiaMcp, are now {ScreenDocuments.MainSuffix} files in a folder per screen; the old file was removed. For the raw format, read e.g. \"{upgraded[0]}\".");
        if (kept.Count > 0)
            notes.Add($"WARNING {kept.Count} of them had edits that were not in the project. Those are kept in {string.Join(", ", kept.Take(5))}{(kept.Count > 5 ? ", ..." : "")}: make them again in the new files.");
        return notes;
    }

    private const string EditedSuffix = ".edited";

    // Renames a file that differs from what was last read; false when it doesn't, or is gone.
    private static bool KeepEdit(string root, string path, string hash)
    {
        var file = Path.Combine(root, path);
        if (!File.Exists(file) || SourceTreeManifest.Hash(File.ReadAllText(file)) == hash) return false;
        File.Delete(file + EditedSuffix);
        File.Move(file, file + EditedSuffix);
        return true;
    }

    // An item a read didn't find in the project any more (deleted or renamed in TIA Portal):
    // its files go too, or write_source_tree would later create it again as a new item.
    private static void RemoveFromTree(string root, SourceTreeManifest manifest, SourceTreeItem item)
    {
        foreach (var file in item.Files.Keys)
        {
            DeleteTreeFile(root, file);
        }
        manifest.Items.Remove(item);
    }

    // A file of the tree with its base copy, and the item's own folder once that is empty.
    private static void DeleteTreeFile(string root, string path)
    {
        DeleteFile(Path.Combine(root, path));
        DeleteFile(BasePath(root, path));
        if (!SourceFormat.HasItemFolder(SourceTreeManifest.FormatOf(path))) return;
        try { Directory.Delete(Path.GetDirectoryName(Path.Combine(root, path))!); } catch { /* not empty, or already gone */ }
    }

    private static void DeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort - a leftover file is reported by the next write_source_tree */ }
    }

    // _export_summary.txt: every item in the tree, so it stays the full list for write_source_tree
    // after a read of only part of the project.
    private static string FormatSummary(string root, SourceTreeManifest manifest)
    {
        var summary = new StringBuilder();
        summary.AppendLine($"Source tree - last read {manifest.LastRead:yyyy-MM-dd HH:mm:ss}");
        summary.AppendLine($"Project: {manifest.Project}");
        summary.AppendLine($"Target: {root}");
        summary.AppendLine();

        foreach (var device in manifest.Items.GroupBy(i => i.Device, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            summary.AppendLine(device.All(i => i.Kind.StartsWith("HMI")) ? $"=== {device.Key} (HMI) ===" : $"=== {device.Key} ===");
            foreach (var item in device.OrderBy(i => SourceKinds.ListIndex(i.Kind)).ThenBy(i => Label(i.GroupPath, i.Name), StringComparer.OrdinalIgnoreCase))
            {
                var marks = item.Multiuser?.Describe() is { Length: > 0 } m ? $" ({m})" : "";
                var number = item.Number == null ? "" : " " + item.Number;
                if (item.Ok) { summary.AppendLine($"  OK     {Describe(item.Kind, item.GroupPath, item.Name)}{number}{FormatList(item.Files.Values.Select(f => f.Format).Distinct().ToList())}{marks}"); continue; }
                summary.AppendLine($"  FAILED {Describe(item.Kind, item.GroupPath, item.Name)}{number}: {item.Error}");
                if (item.Stale) summary.AppendLine($"  STALE  {Describe(item.Kind, item.GroupPath, item.Name)} - previous export left on disk with a '.stale' suffix, does not reflect current state");
            }
            summary.AppendLine();
        }

        summary.AppendLine($"Done: {manifest.Items.Count(i => i.Ok)} exported, {manifest.Items.Count(i => !i.Ok)} failed, {manifest.Items.Count(i => i.Stale)} marked stale.");
        return summary.ToString();
    }

    // read_source_tree's items: 'Name', 'group/path/Name', 'group/path/' for everything below a
    // group, or a section of the tree ('Screens', 'HMI tags/'), which can also start a path
    // ('Screens/group/'); case-insensitive. A fixed-file kind (the HMI alarm files) is selected by
    // its file name ('DiscreteAlarms') or its section ('HMI alarms'). A line as list_project or
    // _export_summary.txt shows an item ("block 'group/Name' [SCL] [s7dcl, xml]", "OK     udt
    // 'Name'", "HMI DiscreteAlarms") selects that item, in the formats at its end if any. Returns
    // null when the item isn't selected, else the requested formats - empty for the default.
    private static IReadOnlyCollection<string>? RequestedFormats(IReadOnlyList<string> selection, string kind, string groupPath, string name)
    {
        foreach (var raw in selection)
        {
            var line = SourceKinds.ListedItem.Match(raw.Trim());
            if (line.Success && line.Groups["kind"].Value == kind
                && (SourceKinds.IsFixed(kind) || string.Equals(line.Groups["label"].Value, Label(groupPath, name), StringComparison.OrdinalIgnoreCase)))
                return FormatsInLine(raw);
        }

        // A kind without a section is selected by its folder, the device's.
        var section = SectionOf(kind) is { Length: > 0 } s ? s : HardwareKind.DeviceName;
        if (SourceKinds.IsFixed(kind)) (groupPath, name) = (section, ItemStem(kind, name));
        var label = Label(groupPath, name);
        bool Selects(string path, string item)
        {
            if (!path.EndsWith("/")) return string.Equals(path, item, StringComparison.OrdinalIgnoreCase);
            var group = path.TrimEnd('/');
            return string.Equals(groupPath, group, StringComparison.OrdinalIgnoreCase) || groupPath.StartsWith(group + "/", StringComparison.OrdinalIgnoreCase);
        }
        foreach (var raw in selection)
        {
            var entry = raw.Trim().Replace('\\', '/');
            if (SourceKinds.ListedItem.IsMatch(entry)) continue;
            if (string.Equals(entry.TrimEnd('/'), section, StringComparison.OrdinalIgnoreCase)) return Array.Empty<string>();
            if (Selects(entry, entry.Contains("/") ? label : name)) return Array.Empty<string>();
            if (entry.StartsWith(section + "/", StringComparison.OrdinalIgnoreCase) && Selects(entry.Substring(section.Length + 1), label)) return Array.Empty<string>();
        }
        return null;
    }

    // The formats of an item line: its last bracket that holds only format names, e.g. the
    // '[csv, xml]' in "tag table 'Tags' [csv, xml]" - not the '[SCL]' of a block.
    private static IReadOnlyCollection<string> FormatsInLine(string line)
    {
        foreach (Match bracket in Regex.Matches(line, @"\[([^\]]*)\]").Cast<Match>().Reverse())
        {
            var names = bracket.Groups[1].Value.Split(',').Select(f => f.Trim().ToLowerInvariant()).ToList();
            if (names.All(SourceFormat.All.Contains)) return names;
        }
        return Array.Empty<string>();
    }

    // ' [csv, xml]' after an item line, or nothing for a line without formats.
    private static string FormatList(IReadOnlyCollection<string> formats) =>
        formats.Count == 0 ? "" : $" [{string.Join(", ", formats)}]";

    // Renames leftover files from a previous successful export of this item to "<name>.stale" so
    // a failed re-export (e.g. the block went inconsistent) can't leave a same-named file on disk
    // that looks current but isn't - read_source_tree itself never deletes on failure, so without this
    // an old export is otherwise indistinguishable from a fresh one. Returns true if anything was
    // marked.
    private static bool MarkStale(string dir, string itemName)
    {
        var marked = false;
        foreach (var file in ItemFiles(dir, itemName, ""))
        {
            if (file.EndsWith(".stale", StringComparison.OrdinalIgnoreCase)) continue;
            var staleName = file + ".stale";
            if (File.Exists(staleName)) File.Delete(staleName);
            File.Move(file, staleName);
            marked = true;
        }
        return marked;
    }

    // Undoes MarkStale once this item exports successfully again - called right before writing
    // the fresh files.
    private static void ClearStale(string dir, string itemName)
    {
        foreach (var file in ItemFiles(dir, itemName, ".stale"))
            File.Delete(file);
    }

    // The files of an item in its folder dir, and in a folder of its own there (which can also be
    // a group's folder: only the item's own kind of files there).
    private static List<string> ItemFiles(string dir, string itemName, string suffix)
    {
        var files = new List<string>();
        if (Directory.Exists(dir)) files.AddRange(Directory.GetFiles(dir, Sanitize(itemName) + ".*" + suffix));
        var own = Path.Combine(dir, DirName(itemName));
        if (Directory.Exists(own))
            files.AddRange(Directory.GetFiles(own, "*" + suffix).Where(f => Path.GetFileName(f) is var n && ScreenDocuments.BelongsTo(n.Substring(0, n.Length - suffix.Length), Sanitize(itemName))));
        return files;
    }

}
