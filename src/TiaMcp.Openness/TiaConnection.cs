using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.Library.MasterCopies;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.Blocks.Interface;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;
using Siemens.Engineering.Hmi;
using Siemens.Engineering.HmiUnified;
using Siemens.Engineering.HmiUnified.HmiTags;
using Siemens.Engineering.HmiUnified.HmiAlarm;
using Siemens.Engineering.HmiUnified.HmiAlarm.HmiAlarmCommon;
using Siemens.Engineering.Multiuser;

namespace TiaMcp.Openness;

/// <summary>
/// Wraps a single attached TIA Portal session. All methods here must be called on the
/// dedicated STA thread (see <see cref="StaDispatcher"/>) - this class does not manage
/// threading itself.
/// </summary>
public sealed partial class TiaConnection : IDisposable
{
    private TiaPortal? _tiaPortal;
    private ProjectBase? _project;
    private LocalSession? _localSession;
    private readonly Dictionary<string, PlcSoftware> _softwareByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HmiSoftware> _hmiSoftwareByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ProjectSoftware> _software = new();
    // The device item holding each Unified HMI's software: where compile looks for a compiler.
    private readonly Dictionary<string, DeviceItem> _hmiDeviceItemByName = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConnected => _project != null;

    // Lists running TIA Portal processes WITHOUT calling TiaPortalProcess.Attach() on any of them -
    // Attach() is what triggers Openness's interactive "allow external connection" dialog in the
    // TIA Portal GUI. TiaPortalProcess tells the open project, the mode and the attached clients
    // without attaching.
    public IReadOnlyList<TiaInstanceInfo> ListRunningInstances()
    {
        int? ownId = null;
        try { ownId = _tiaPortal?.GetCurrentProcess().Id; }
        catch { /* the attached instance is gone */ }

        var result = new List<TiaInstanceInfo>();
        foreach (var proc in TiaPortal.GetProcesses())
        {
            int clients;
            try { clients = proc.AttachedSessions.Count; }
            catch { clients = 0; }
            bool withUserInterface;
            try { withUserInterface = proc.Mode == TiaPortalMode.WithUserInterface; }
            catch { withUserInterface = true; }
            result.Add(new TiaInstanceInfo(proc.Id, OpenProjectPath(proc), withUserInterface, clients, proc.Id == ownId));
        }
        return result;
    }

    // Running TIA Portal processes of another version than this server's Openness API: it can't
    // see them (TiaPortal.GetProcesses lists its own version only). Null when there are none.
    public static string? OtherVersionNote()
    {
        var others = OpennessAssemblyResolver.OtherVersionProcesses();
        if (others.Count == 0) return null;
        var selected = OpennessAssemblyResolver.Selected.PortalVersion;
        var list = string.Join(", ", others.Select(o => $"PID {o.ProcessId} ({(o.PortalVersion == null ? "another version" : $"TIA Portal {o.PortalVersion}")})"));
        return $"This server uses TIA Portal {selected} and can't see TIA Portal instances of another version: {list}. " +
               $"To use one of those, set the environment variable {OpennessAssemblyResolver.VersionVariable} to its version (e.g. \"21\" or \"21.1\") in this MCP server's configuration and restart the server; " +
               $"without it, the server picks the version of the running TIA Portal when it starts.";
    }

    // The project or Multiuser local session (.alsXX) a TIA Portal process has open, as the
    // process reports it - also a project the GUI has open that Openness can't get at.
    private static string? OpenProjectPath(TiaPortalProcess proc)
    {
        try
        {
            var path = proc.ProjectPath;
            return path == null ? null : GetLocalSessionPath(path) ?? path.FullName;
        }
        catch
        {
            return null;
        }
    }

    public ConnectResult Connect(string? projectPath = null, int? processId = null, bool startPortal = false)
    {
        var processes = TiaPortal.GetProcesses().ToList();
        if (processes.Count == 0)
        {
            if (!startPortal)
                return new ConnectResult(false, null, null, OtherVersionNote() is { } otherVersion
                    ? $"{otherVersion} Or call tia_connect with startPortal=true and projectPath to start TIA Portal {OpennessAssemblyResolver.Selected.PortalVersion}."
                    : "No running TIA Portal instance found. Open TIA Portal first, or call tia_connect with startPortal=true and projectPath to start one.");
            if (string.IsNullOrWhiteSpace(projectPath))
                return new ConnectResult(false, null, null, "startPortal needs projectPath: the project to open in the TIA Portal it starts.");
            return StartPortal(projectPath!);
        }

        if (processId.HasValue)
        {
            return ConnectToSpecificProcess(processes, processId.Value, projectPath);
        }

        // Attaching to every instance to find the right one would pop Openness's "allow
        // connection" dialog on each of them; the open project each process reports (no attach
        // needed) picks it when that is unambiguous, otherwise the caller picks a processId.
        var chosen = PickProcess(processes, projectPath);
        if (chosen == null)
        {
            var list = string.Join("\n", processes.Select(p => $"- PID {p.Id}: {OpenProjectPath(p) ?? "no project open"}"));
            return new ConnectResult(false, null, null,
                $"{processes.Count} TIA Portal instances are running and it is not clear which one to use:\n{list}\nCall tia_connect again with processId set to the one you want.");
        }
        return ConnectToSpecificProcess(processes, chosen.Id, projectPath);
    }

    // The one instance that has projectPath open, else the one with no project open (to open it
    // in); without projectPath the one instance that has a project open. Null when not unambiguous.
    private static TiaPortalProcess? PickProcess(List<TiaPortalProcess> processes, string? projectPath)
    {
        if (processes.Count == 1) return processes[0];
        var open = processes.ToDictionary(p => p.Id, OpenProjectPath);
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            var withProject = processes.Where(p => open[p.Id] != null).ToList();
            return withProject.Count == 1 ? withProject[0] : null;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(projectPath); }
        catch { return null; }
        var withIt = processes.Where(p => string.Equals(open[p.Id], fullPath, StringComparison.OrdinalIgnoreCase)).ToList();
        if (withIt.Count == 1) return withIt[0];
        if (withIt.Count > 1) return null;
        var empty = processes.Where(p => open[p.Id] == null).ToList();
        return empty.Count == 1 ? empty[0] : null;
    }

    // Starts the TIA Portal GUI as a process of its own - not through new TiaPortal(), whose
    // instance belongs to this server and would close, unsaved work and all, when the server
    // stops - then attaches to it once it accepts that and opens projectPath.
    private ConnectResult StartPortal(string projectPath)
    {
        if (!File.Exists(projectPath))
            return new ConnectResult(false, null, null, $"Project file not found: {projectPath}");
        var exe = Path.Combine(PortalInstallPath(), "Bin", "Siemens.Automation.Portal.exe");
        if (!File.Exists(exe))
            return new ConnectResult(false, null, null, $"TIA Portal not found at {exe}. Start TIA Portal yourself, then call tia_connect.");

        using var started = System.Diagnostics.Process.Start(exe);
        var deadline = DateTime.UtcNow.AddMinutes(5);
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            System.Threading.Thread.Sleep(2000);
            if (started.HasExited)
                return new ConnectResult(false, null, null, $"TIA Portal (process {started.Id}) exited right after starting, with exit code {started.ExitCode}.");
            var proc = TiaPortal.GetProcesses().FirstOrDefault(p => p.Id == started.Id);
            if (proc == null) continue;
            TiaPortal portal;
            try
            {
                portal = proc.Attach();
            }
            catch (Exception ex)
            {
                // Still starting up.
                lastError = ex;
                continue;
            }
            return ConnectAttached(portal, proc, projectPath);
        }
        return new ConnectResult(false, null, null,
            $"Started TIA Portal (process {started.Id}), but could not attach to it within 5 minutes{(lastError == null ? "" : $": {lastError.Message}")}. Call tia_connect again once it is up.");
    }

    // The install folder of the TIA Portal whose Openness API this server uses.
    private static string PortalInstallPath() => OpennessAssemblyResolver.Selected.InstallDir;

    // Attaches to exactly one, caller-chosen running instance - the only Attach() call this makes,
    // so this is also the only path that can ever pop the Openness "allow connection" dialog, and
    // only for the instance actually wanted.
    private ConnectResult ConnectToSpecificProcess(List<TiaPortalProcess> processes, int processId, string? projectPath)
    {
        var proc = processes.FirstOrDefault(p => p.Id == processId);
        if (proc == null)
        {
            var available = string.Join(", ", processes.Select(p => p.Id));
            return new ConnectResult(false, null, null, $"No running TIA Portal instance with process id {processId}. Currently running: {available}. Call list_tia_instances to see them.");
        }

        TiaPortal portal;
        try
        {
            portal = proc.Attach();
        }
        catch (Exception ex)
        {
            return new ConnectResult(false, null, null, $"Could not attach to TIA Portal process {processId}: {ex.Message}");
        }
        return ConnectAttached(portal, proc, projectPath);
    }

    private ConnectResult ConnectAttached(TiaPortal portal, TiaPortalProcess proc, string? projectPath)
    {
        var processId = proc.Id;
        ProjectBase? existing;
        LocalSession? existingSession = null;
        try
        {
            var openProjects = portal.Projects;
            existing = openProjects.Count == 0 ? null : openProjects[0];
            if (existing == null)
            {
                var openSessionCount = 0;
                LocalSessionComposition? openSessions = null;
                try
                {
                    openSessions = portal.LocalSessions;
                    openSessionCount = openSessions.Count;
                }
                catch
                {
                    // A TIA install may not expose Multiuser sessions; preserve the plain-project path.
                }
                if (openSessionCount > 1)
                {
                    portal.Dispose();
                    return new ConnectResult(false, null, null,
                        $"TIA Portal process {processId} has {openSessionCount} Multiuser local sessions open; refusing to guess which one to use.");
                }
                if (openSessionCount == 1)
                {
                    existingSession = openSessions![0];
                    existing = existingSession.Project;
                }
            }
        }
        catch (Exception ex)
        {
            portal.Dispose();
            return new ConnectResult(false, null, null,
                $"Attached to TIA Portal process {processId}, but could not inspect its open projects: {ex.GetType().Name}: {ex.Message}");
        }

        // The process reports a project, but Openness gets none: opening it any other way fails
        // with an opaque "Another project is already open".
        var hiddenProject = existing == null ? OpenProjectPath(proc) : null;
        if (hiddenProject != null)
        {
            portal.Dispose();
            return new ConnectResult(false, null, null,
                $"TIA Portal process {processId} has '{hiddenProject}' open, but TIA Portal doesn't give it to Openness. It may still be opening or waiting on a dialog, be missing support packages (e.g. GSD files), or be protected by user management. " +
                "Close the project in TIA Portal and call tia_connect with projectPath: TIA Portal then reports why it can't be opened.");
        }

        if (string.IsNullOrWhiteSpace(projectPath))
        {
            if (existing == null)
            {
                portal.Dispose();
                return new ConnectResult(false, null, null, $"Attached to TIA Portal process {processId}, but no project is open in it. Pass projectPath to open one by path.");
            }
            return FinalizeConnect(portal, existing, existingSession);
        }

        var fileInfo = new FileInfo(projectPath);
        if (!fileInfo.Exists)
        {
            portal.Dispose();
            return new ConnectResult(false, null, null, $"Project file not found: {projectPath}");
        }

        var isLocalSessionFile = Regex.IsMatch(fileInfo.Extension, @"^\.als\d+(_\d+)?$", RegexOptions.IgnoreCase);
        var sameOpenProject = existing?.Path != null &&
            string.Equals(existing.Path.FullName, fileInfo.FullName, StringComparison.OrdinalIgnoreCase);
        var sameOpenLocalSession = existingSession != null &&
            isLocalSessionFile &&
            IsSameLocalSessionPath(existingSession, fileInfo);
        if (sameOpenProject)
        {
            return FinalizeConnect(portal, existing!, existingSession);
        }
        if (sameOpenLocalSession)
        {
            return FinalizeConnect(portal, existing!, existingSession, fileInfo.FullName);
        }

        if (existing != null)
        {
            // Made first: disposing the portal disposes existing too.
            var error = $"TIA Portal process {processId} already has a different project open: '{existing.Name}' ({existing.Path?.FullName ?? "unsaved"}). Close it first (tia_connect with processId={processId}, then close_project) or pick a different processId.";
            portal.Dispose();
            return new ConnectResult(false, null, null, error);
        }

        try
        {
            if (isLocalSessionFile)
            {
                var session = portal.LocalSessions.Open(fileInfo);
                return FinalizeConnect(portal, session.Project, session, fileInfo.FullName, openedHere: true);
            }

            var opened = portal.Projects.Open(fileInfo);
            return FinalizeConnect(portal, opened, openedHere: true);
        }
        catch (Exception ex)
        {
            portal.Dispose();
            return new ConnectResult(false, null, null, $"Failed to open project at '{projectPath}': {ex.Message}{MissingGsdHint(fileInfo, ex.Message)}");
        }
    }

    // TIA Portal names the missing GSD files when it can't open a project; a project usually
    // carries its own copies in AdditionalFiles\GSD. Openness can't install them.
    private static string MissingGsdHint(FileInfo project, string error)
    {
        if (error.IndexOf("support packages are missing", StringComparison.OrdinalIgnoreCase) < 0) return "";
        var gsdDir = Path.Combine(project.DirectoryName ?? "", "AdditionalFiles", "GSD");
        var present = Directory.Exists(gsdDir)
            ? Directory.GetFiles(gsdDir).Select(Path.GetFileName).Where(f => error.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList()
            : new List<string>();
        var install = "Install them in TIA Portal (Options > Manage general station description files (GSD)) - with no other TIA Portal instance running - and call tia_connect again.";
        return present.Count == 0
            ? $"\n{install}"
            : $"\nThe project has {(present.Count == 1 ? "this one" : $"{present.Count} of them")} in {gsdDir}: {string.Join(", ", present)}. {install}";
    }

    private static string? GetLocalSessionPath(FileInfo? projectPath)
    {
        // <session>\\<session>.alsXX; Project.Path is <session>\\LS\\<project>.amcXX.
        var sessionDirectory = projectPath?.Directory?.Parent;
        if (projectPath == null || sessionDirectory == null ||
            !Regex.IsMatch(projectPath.Extension, @"^\.amc\d+(_\d+)?$", RegexOptions.IgnoreCase))
        {
            return null;
        }

        var sessionPath = Path.Combine(sessionDirectory.FullName,
            sessionDirectory.Name + ".als" + projectPath.Extension.Substring(4));
        return File.Exists(sessionPath) ? sessionPath : null;
    }

    private static bool IsSameLocalSessionPath(LocalSession session, FileInfo sessionFile)
    {
        return string.Equals(GetLocalSessionPath(session.Project.Path), sessionFile.FullName, StringComparison.OrdinalIgnoreCase);
    }

    // openedHere: this server opened the project, rather than attaching to one already open.
    // Whether the attached project still answers: TIA Portal disposes it, and every object in it,
    // when it closes the project - also to reopen it, as a Multiuser check-in or refresh does.
    public bool ProjectAlive()
    {
        if (_project == null) return false;
        try
        {
            _ = _project.Name;
            foreach (var plc in _softwareByName.Values.Take(1)) _ = plc.Name;
            foreach (var hmi in _hmiSoftwareByName.Values.Take(1)) _ = hmi.Name;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Attaches again to the project or local session at projectPath after its handle died (see
    // ProjectAlive): in processId when that still has it open, else in the one instance that has.
    // Never opens it: a project the user closed stays closed. wait: how long TIA Portal may take
    // to reopen it, as long as processId runs.
    public ConnectResult Reconnect(int? processId, string projectPath, TimeSpan wait = default)
    {
        var deadline = DateTime.UtcNow + wait;
        var processes = TiaPortal.GetProcesses().ToList();
        var withIt = processes.Where(p => SamePath(OpenProjectPath(p), projectPath)).ToList();
        while (withIt.Count == 0 && processes.Any(p => p.Id == processId) && DateTime.UtcNow < deadline)
        {
            System.Threading.Thread.Sleep(2000);
            processes = TiaPortal.GetProcesses().ToList();
            withIt = processes.Where(p => SamePath(OpenProjectPath(p), projectPath)).ToList();
        }
        var proc = withIt.FirstOrDefault(p => p.Id == processId) ?? (withIt.Count == 1 ? withIt[0] : null);
        if (proc == null)
            return new ConnectResult(false, null, null, withIt.Count > 0
                ? $"{withIt.Count} TIA Portal instances have '{projectPath}' open."
                : processId != null && processes.All(p => p.Id != processId)
                    ? $"TIA Portal (process {processId}) stopped. Its crash report is under {DiagnosticsFolder}."
                    : $"no running TIA Portal has '{projectPath}' open.");

        var old = _tiaPortal;
        _tiaPortal = null;
        _project = null;
        _localSession = null;
        try { old?.Dispose(); } catch { /* already gone */ }
        return ConnectToSpecificProcess(processes, proc.Id, projectPath);
    }

    private static bool SamePath(string? a, string b)
    {
        if (a == null) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    // The TIA Portal process this server is attached to, if it still answers.
    public int? ProcessId
    {
        get
        {
            try { return _tiaPortal?.GetCurrentProcess().Id; }
            catch { return null; }
        }
    }

    private ConnectResult FinalizeConnect(TiaPortal portal, ProjectBase project, LocalSession? localSession = null, string? localSessionPath = null, bool openedHere = false)
    {
        _tiaPortal = portal;
        _project = project;
        _localSession = localSession;
        _openedHere = openedHere;
        _exportsSinceImport.Clear();
        _softwareByName.Clear();
        _hmiSoftwareByName.Clear();
        _hmiDeviceItemByName.Clear();
        _hmiTargetByName.Clear();
        _software.Clear();
        _screenDefaults.Clear();
        _screenYamlDefaults.Clear();
        IndexSoftware("", project.Devices, project.DeviceGroups);
        LoadFailsafeImportFlag();

        var projectPath = localSession == null
            ? project.Path?.FullName
            : localSessionPath ?? GetLocalSessionPath(project.Path);
        return new ConnectResult(true, project.Name, projectPath, null);
    }

    public ConnectResult SaveProjectAs(string targetDirectory)
    {
        EnsureConnected();
        if (_localSession != null)
        {
            return new ConnectResult(false, null, null, "Save As is not supported for a Multiuser local session.");
        }
        if (!(_project is Project project))
        {
            return new ConnectResult(false, null, null, "Save As is not supported for this project type.");
        }
        try
        {
            project.SaveAs(new DirectoryInfo(targetDirectory));
            return new ConnectResult(true, _project.Name, _project.Path?.FullName, null);
        }
        catch (Exception ex)
        {
            return new ConnectResult(false, null, null, ex.Message);
        }
    }

    // The connected project as it is now: saving it as a new version renames the project file
    // (.ap21 to .ap21_1). Not for a Multiuser local session, whose path is the .alsXX.
    public ConnectResult CurrentProject()
    {
        EnsureConnected();
        return new ConnectResult(true, _project!.Name, _project.Path?.FullName, null);
    }

    // saveAsNewVersion: convert the project to the running TIA Portal's version if saving needs
    // that (V21.1+). Without it such a save is refused, and the message says so.
    public SimpleResult SaveProject(bool saveAsNewVersion = false)
    {
        EnsureConnected();
        var portal = OpennessAssemblyResolver.Selected.PortalVersion;
        try
        {
            if (_localSession != null)
            {
                _localSession.Save();
            }
            else if (_project is Project project)
            {
                if (!saveAsNewVersion) project.Save();
                else if (OpennessFeatures.CanSaveAsNewVersion) OpennessFeatures.SaveAsNewVersion(project);
                else return new SimpleResult(false, $"saveAsNewVersion needs TIA Portal V21.1 or later; this server uses TIA Portal {portal}. Nothing was saved.");
            }
            else
            {
                return new SimpleResult(false, "Save is not supported for this project type.");
            }
            return new SimpleResult(true, null);
        }
        catch (Exception ex) when (OpennessFeatures.IsProjectVersionException(ex))
        {
            var how = _localSession != null
                ? "Openness can't do that for a Multiuser local session: save it once in the TIA Portal GUI."
                : "Call save_project with saveAsNewVersion=true to convert and overwrite it, or save_project_as to save a converted copy elsewhere and keep the original.";
            return new SimpleResult(false,
                $"Nothing was saved: the project is from an older TIA Portal version, and saving it converts it to TIA Portal {portal} - older TIA Portal versions can't open it after that. {how} ({ex.Message})");
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult CloseProject()
    {
        EnsureConnected();
        try
        {
            if (_localSession != null) _localSession.Close();
            else if (_project is Project project) project.Close();
            else return new SimpleResult(false, "Close is not supported for this project type.");
            var portal = _tiaPortal;
            _tiaPortal = null;
            _project = null;
            _localSession = null;
            _softwareByName.Clear();
            _hmiSoftwareByName.Clear();
            _hmiDeviceItemByName.Clear();
            _hmiTargetByName.Clear();
            try
            {
                portal?.Dispose();
            }
            catch (Exception ex)
            {
                return new SimpleResult(false, $"Project closed, but disposing the TIA Portal attachment failed: {ex.Message}");
            }
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public ProjectStatus GetProjectStatus()
    {
        EnsureConnected();
        return new ProjectStatus(
            _project!.Name,
            _project.Path?.FullName,
            _project.IsModified,
            _project.Author,
            _project.LastModified,
            _project.LastModifiedBy,
            _project.Version,
            _localSession == null ? null : GetMultiuserStatus(_localSession));
    }

    // Every PLC and HMI software, in device groups too, under its software name and under the name
    // TIA Portal's project tree shows for it (see ProjectTreeName) - every tool takes either.
    private void IndexSoftware(string rootGroup, DeviceComposition rootDevices, DeviceUserGroupComposition rootGroups)
    {
        var all = new List<(string Group, Device Device, DeviceItem Item, object Software, string SoftwareName, SoftwareKind Kind, int OnDevice)>();
        void Walk(string group, DeviceComposition devices, DeviceUserGroupComposition groups)
        {
            foreach (Device device in devices)
            {
                var found = new List<(DeviceItem, object)>();
                FindSoftware(device.DeviceItems, found);
                foreach (var (item, software) in found)
                {
                    var (softwareName, kind) = software switch
                    {
                        PlcSoftware plc => (plc.Name, SoftwareKind.Plc),
                        HmiSoftware hmi => (hmi.Name, SoftwareKind.HmiUnified),
                        HmiTarget target => (target.Name, SoftwareKind.HmiClassic),
                        _ => throw new InvalidOperationException(),
                    };
                    all.Add((group, device, item, software, softwareName, kind, found.Count));
                }
            }
            foreach (DeviceUserGroup g in groups)
                Walk(group == "" ? g.Name : $"{group}/{g.Name}", g.Devices, g.Groups);
        }
        Walk(rootGroup, rootDevices, rootGroups);

        // A project-tree name that is another software's name, or already taken, keeps the software name.
        var taken = new HashSet<string>(all.Select(s => s.SoftwareName), StringComparer.OrdinalIgnoreCase);
        foreach (var s in all)
        {
            var name = ProjectTreeName(s.Device, s.Item, s.SoftwareName, s.OnDevice);
            if (!string.Equals(name, s.SoftwareName, StringComparison.OrdinalIgnoreCase) && !taken.Add(name)) name = s.SoftwareName;
            foreach (var key in new[] { s.SoftwareName, name }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                switch (s.Software)
                {
                    case PlcSoftware plc: _softwareByName[key] = plc; break;
                    case HmiSoftware hmi: _hmiSoftwareByName[key] = hmi; _hmiDeviceItemByName[key] = s.Item; break;
                    case HmiTarget target: _hmiTargetByName[key] = target; break;
                }
            }
            _software.Add(new ProjectSoftware(name, s.SoftwareName, s.Kind, s.Device.Name, s.Group));
        }
    }

    private static void FindSoftware(DeviceItemComposition items, List<(DeviceItem, object)> found)
    {
        foreach (DeviceItem item in items)
        {
            var software = item.GetService<SoftwareContainer>()?.Software;
            if (software is PlcSoftware or HmiSoftware or HmiTarget) found.Add((item, software));
            FindSoftware(item.DeviceItems, found);
        }
    }

    // The name TIA Portal's project tree shows for a software: an S7 station (TypeIdentifier
    // "System:Device.S71500" etc.) isn't shown, its CPU is; a PC station or panel is shown by its own
    // name. A device holding more than one software (an HMI and a software PLC) keeps the software
    // names, so they stay apart.
    private static string ProjectTreeName(Device device, DeviceItem item, string softwareName, int softwareOnDevice)
    {
        string type;
        try { type = device.GetAttribute("TypeIdentifier") as string ?? ""; }
        catch { type = ""; }
        if (type.StartsWith("System:Device.", StringComparison.OrdinalIgnoreCase)) return item.Name;
        return softwareOnDevice == 1 ? device.Name : softwareName;
    }

    // Every PLC and HMI software of the project, by the name its project tree shows.
    public IReadOnlyList<ProjectSoftware> ListSoftware()
    {
        EnsureConnected();
        return _software.ToList();
    }

    public IReadOnlyList<BlockSummary> ListBlocks(string plcName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var result = new List<BlockSummary>();
        WalkBlocks(plcName, software.BlockGroup.Blocks, software.BlockGroup.Groups, "", result);
        return result;
    }

    // objects, when given, receives each listed block's object at the same index as its summary.
    private void WalkBlocks(string plcName, PlcBlockComposition blocks, PlcBlockUserGroupComposition groups, string groupPath, List<BlockSummary> result, List<PlcBlock>? objects = null)
    {
        foreach (PlcBlock block in blocks)
        {
            if (block.ProgrammingLanguage == ProgrammingLanguage.Undef) continue;
            var (number, auto) = BlockNumbers.Of(block);
            result.Add(new BlockSummary(plcName, groupPath, block.Name, block.ProgrammingLanguage.ToString(), block.IsConsistent, number, auto));
            objects?.Add(block);
        }

        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            WalkBlocks(plcName, group.Blocks, group.Groups, childPath, result, objects);
        }
    }

    // Bulk ListBlocks + ReadBlock for read_source_tree. Reads each block through the object the
    // walk already found: looking every block up by name again re-walks the tree from the top,
    // which made a full export quadratic in the block count (~0.3 s per lookup at ~500 blocks).
    // A block that throws is reported as a failed result instead of aborting the whole export.
    // formats (group path, name) selects which blocks are read and in which SourceFormats: null
    // skips the block, an empty list reads its own format; the walk itself is cheap. Without it
    // every block is read in its own format.
    public IReadOnlyList<(BlockSummary Block, ExportResult Result)> ReadAllBlocks(string plcName, Func<string, string, IReadOnlyCollection<string>?>? formats = null, ExportingItem? exporting = null)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var summaries = new List<BlockSummary>();
        var objects = new List<PlcBlock>();
        WalkBlocks(plcName, software.BlockGroup.Blocks, software.BlockGroup.Groups, "", summaries, objects);
        return Selected(summaries, objects, formats, s => (s.GroupPath, s.Name), exporting)
            .Select(x => (x.Summary, ReadSafely(() => ReadBlock(software, x.Object, x.Formats)))).ToList();
    }

    // The objects formats selects, all of them first; then, lazily, each one after telling
    // exporting it is next - so the caller's read of it follows right away.
    private static IEnumerable<(TSummary Summary, TObject Object, IReadOnlyCollection<string> Formats)> Selected<TSummary, TObject>(
        List<TSummary> summaries, List<TObject> objects, Func<string, string, IReadOnlyCollection<string>?>? formats, Func<TSummary, (string GroupPath, string Name)> key,
        ExportingItem? exporting)
    {
        var selected = summaries.Select((s, i) => (Summary: s, Object: objects[i], Formats: formats == null ? Array.Empty<string>() : formats(key(s).GroupPath, key(s).Name)))
            .Where(x => x.Formats != null)
            .ToList();
        for (var i = 0; i < selected.Count; i++)
        {
            var (groupPath, name) = key(selected[i].Summary);
            exporting?.Invoke(i + 1, selected.Count, groupPath, name);
            yield return (selected[i].Summary, selected[i].Object, selected[i].Formats!);
        }
    }

    // Reads an object in the requested formats - its own format (any format but "xml", or an empty
    // list) and/or the raw XML - with one Openness XML export at most: readOwn gets a capture that
    // keeps the XML when its own path exports it anyway (a GRAPH block, a tag table, the title
    // cross-check), and only otherwise is the XML exported separately.
    private static ExportResult ReadInFormats(string name, IReadOnlyCollection<string> formats, Func<RawXmlCapture?, ExportResult> readOwn, Action<FileInfo> exportXml)
    {
        var xmlName = name + SourceFormat.Extension(SourceFormat.Xml);
        if (formats.Count > 0 && formats.All(f => f == SourceFormat.Xml))
            return new ExportResult(true, new[] { new BlockDocument(xmlName, ExportXml(exportXml)) }, null);

        var capture = formats.Contains(SourceFormat.Xml) ? new RawXmlCapture() : null;
        var result = readOwn(capture);
        if (capture == null || !result.Success) return result;
        var xml = capture.Xml ?? ExportXml(exportXml);
        return result with { Documents = result.Documents.Append(new BlockDocument(xmlName, xml)).ToList() };
    }

    // The XML of an Openness Export() as text, without DocumentInfo (export time, installed
    // products), so an unchanged object always gives the same text.
    private static string ExportXml(Action<FileInfo> export)
    {
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export-xml", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var file = new FileInfo(Path.Combine(outDir.FullName, "export.xml"));
            try { export(file); }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"XML export failed - an inconsistent block or UDT can't be exported as XML, call compile first: {ex.Message}", ex);
            }
            return NormalizedXml(file);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    private static string NormalizedXml(FileInfo file)
    {
        var doc = XDocument.Load(file.FullName);
        doc.Root?.Element("DocumentInfo")?.Remove();
        return doc.ToString();
    }

    // Keeps the raw XML a read path exports for its own use - see ReadInFormats.
    private sealed class RawXmlCapture
    {
        public string? Xml { get; private set; }
        public void Take(FileInfo file) => Xml = NormalizedXml(file);
    }

    private static ExportResult ReadSafely(Func<ExportResult> read)
    {
        ExportResult result;
        try { result = read(); }
        catch (Exception ex) { result = new ExportResult(false, Array.Empty<BlockDocument>(), ex.Message); }
        // Not this item's failure: thrown, so the caller attaches again and repeats the read.
        if (!result.Success && result.Error?.Contains(DisposedMessage) == true) throw new InvalidOperationException(result.Error);
        return result;
    }

    private const string DisposedMessage = "Access to a disposed object";

    // Whether a call failed because TIA Portal closed the project under it (see ProjectAlive).
    public static bool IsLostProject(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e.GetType().Name == "EngineeringObjectDisposedException" || e.Message.Contains(DisposedMessage)) return true;
        return false;
    }

    public IReadOnlyList<TypeSummary> ListPlcTypes(string plcName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var result = new List<TypeSummary>();
        WalkTypes(plcName, software.TypeGroup.Types, software.TypeGroup.Groups, "", result);
        return result;
    }

    // objects, when given, receives each listed type's object at the same index as its summary.
    private void WalkTypes(string plcName, PlcTypeComposition types, PlcTypeUserGroupComposition groups, string groupPath, List<TypeSummary> result, List<PlcType>? objects = null)
    {
        foreach (var type in types)
        {
            result.Add(new TypeSummary(plcName, groupPath, type.Name));
            objects?.Add(type);
        }

        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            WalkTypes(plcName, group.Types, group.Groups, childPath, result, objects);
        }
    }

    private ExportResult ReadBlock(PlcSoftware software, PlcBlock block, IReadOnlyCollection<string> formats)
    {
        CountExport(software.Name, block.Name);
        // The own-format read of a code block exports the XML anyway (see PatchMissingNetworkTitles):
        // keep it to mark the AT overlays the .s7dcl can't show.
        RawXmlCapture? seen = null;
        var result = ReadInFormats(block.Name, formats, capture => ReadBlockOwnFormat(software, block, seen = capture ?? new RawXmlCapture()), f => block.Export(f, ExportOptions.WithDefaults));
        if (!result.Success || seen?.Xml is not { } xml) return result;
        var overlays = S7dclSource.AtOverlays(xml);
        return overlays.Count == 0 ? result : result with
        {
            Documents = result.Documents.Select(d => d.FileName.EndsWith(".s7dcl", StringComparison.OrdinalIgnoreCase)
                ? new BlockDocument(d.FileName, S7dclSource.WithAtMarkers(d.Content, overlays)) : d).ToList(),
        };
    }

    // TIA Portal V21 terminates (DeclInstanceProvider.RemoveAndRelease) when it overwrites a block
    // with a textual interface that was exported more than once since the project was opened or
    // the block was last imported - waiting or a compile doesn't help, reopening the project does.
    // So this counts the reads of each block ("plc/block"); write_source_tree checks the count.
    private readonly Dictionary<string, int> _exportsSinceImport = new(StringComparer.OrdinalIgnoreCase);

    // This server opened the project: a block without a count wasn't exported since.
    private bool _openedHere;

    // How often this server read the block since the project was opened or the block last
    // imported; null when it can't tell (it attached to a project that was already open, and
    // hasn't imported the block since).
    public int? ExportsSinceImport(string plcName, string blockName) =>
        _exportsSinceImport.TryGetValue(ExportKey(plcName, blockName), out var count) ? count : _openedHere ? 0 : null;

    private void CountExport(string plcName, string blockName)
    {
        if (ExportsSinceImport(plcName, blockName) is { } count) _exportsSinceImport[ExportKey(plcName, blockName)] = count + 1;
    }

    private ImportResult Imported(string plcName, string blockName, ImportResult result)
    {
        if (result.Success) _exportsSinceImport[ExportKey(plcName, blockName)] = 0;
        return result;
    }

    // By the software's own name: a PLC can be passed by either of its names (see IndexSoftware).
    private string ExportKey(string plcName, string blockName) =>
        $"{(_softwareByName.TryGetValue(plcName, out var plc) ? plc.Name : plcName)}/{blockName}";

    // A block's own format: GRAPH is converted from the XML ('.graph.il'), whole-block STL is
    // 'Generate source' text ('.awl'), the rest TIA Portal's document format ('.s7dcl').
    private ExportResult ReadBlockOwnFormat(PlcSoftware software, PlcBlock block, RawXmlCapture? capture)
    {
        if (block.ProgrammingLanguage == ProgrammingLanguage.GRAPH)
        {
            return ReadGraphBlock(block, capture);
        }

        if (block.ProgrammingLanguage == ProgrammingLanguage.STL)
        {
            return ReadPureStlBlock(software, block);
        }

        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            DocumentExportResult? result = null;
            string? exportError = null;
            try
            {
                result = block.ExportAsDocuments(outDir, FileStem(block.Name));
                if (result.State == DocumentResultState.Failure)
                {
                    exportError = string.Join("; ", result.Messages.Select(m => m.Message));
                    result = null;
                }
            }
            catch (Exception ex)
            {
                exportError = ex.Message;
            }

            // A block whose primary language is FBD/LAD/SCL but that contains one or more
            // embedded STL networks fails the whole-block ExportAsDocuments call with this exact
            // signature - not a corner case, 26 real blocks in one real project hit this. Fall
            // back to the relay technique: strip the STL network(s), export the rest through
            // this same, already-working route via a disposable temp block, and render the STL
            // network(s) separately (see ReadMixedStlBlock's doc comment for the full mechanism).
            if (exportError != null && exportError.Contains("cannot be exported to or imported from SIMATIC SD"))
            {
                return ReadMixedStlBlock(software, block, capture);
            }

            var docs = result?.ExportedDocuments
                .Select(f => new BlockDocument(f.Name, File.ReadAllText(f.FullName)))
                .ToList() ?? new List<BlockDocument>();

            // ExportAsDocuments (the plain .s7dcl/.s7res route, no STL involved here) can itself
            // silently drop a network's S7_NetworkTitle/S7_NetworkComment even on a direct,
            // non-relayed export: one real FB lost every one of its 13 network titles, another
            // lost about half of its 24 and additionally emitted the SAME multilingual-text id
            // for two different networks' titles (both bugs verified by comparing
            // ExportAsDocuments's own .s7dcl/.s7res against a raw XML Export() of the same block,
            // which does carry every title/comment correctly). This isn't specific to the
            // STL-relay path - reuse the same
            // ExtractCompileUnitTexts/RebuildDclWithNetworkTitles patching that path already does
            // for its surviving networks, best-effort, so a plain successful read doesn't quietly
            // ship with titles/comments the GUI shows but the export lost.
            // Data blocks have no networks, so there are no titles to patch - skipping saves an
            // XML export per DB.
            if (block is not DataBlock)
            {
                try { PatchMissingNetworkTitles(block, docs, capture); } catch { /* best effort - leave docs as ExportAsDocuments produced them */ }
            }

            // Checked before adding the interface below: an instance DB with only its
            // interface (e.g. of a know-how-protected FB) has no source to write back.
            if (docs.Count == 0)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), exportError ?? "Export produced no documents.");
            }

            // Instance-DBs only export a bare linkage line (the interface lives on the FB
            // type, which the SIMATIC-SD export route can fail to reach entirely - e.g. if
            // the FB contains an STL network). Read the resolved interface off the instance
            // instead - not tied to that export route at all, so it works even when the FB
            // export itself is broken.
            if (block is InstanceDB idb)
            {
                docs.Add(new BlockDocument($"{block.Name}.interface.txt", FormatInstanceInterface(idb)));
            }

            return new ExportResult(true, docs, null);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // Cross-checks a plain, already-successful ExportAsDocuments read against a raw XML Export()
    // of the same block, and patches any network title/comment the former dropped - see the call
    // site's comment for why this is needed even outside the STL-relay path. Mutates docs in
    // place; throws on any unexpected shape so the caller's best-effort catch leaves docs as they
    // were (a failed patch attempt must never be worse than no patch attempt).
    private static void PatchMissingNetworkTitles(PlcBlock block, List<BlockDocument> docs, RawXmlCapture? capture)
    {
        var dclIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7dcl", StringComparison.OrdinalIgnoreCase));
        if (dclIndex < 0) return;

        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "titlecheck", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var xmlFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(block.Name) + ".xml"));
            block.Export(xmlFile, ExportOptions.WithDefaults);
            capture?.Take(xmlFile);
            var xdoc = XDocument.Load(xmlFile.FullName);
            var compileUnits = xdoc.Descendants("SW.Blocks.CompileUnit").ToList();
            if (compileUnits.Count == 0) return;

            var allNetworkInfos = compileUnits
                .Select((cu, i) => new StlNetworkInfo(i, false, ExtractCompileUnitTexts(cu, "Title"), ExtractCompileUnitTexts(cu, "Comment")))
                .ToList();
            if (allNetworkInfos.All(n => n.Title.Count == 0 && n.Comment.Count == 0)) return;

            var resIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7res", StringComparison.OrdinalIgnoreCase));
            var res = resIndex >= 0 ? docs[resIndex].Content : null;

            // ExportAsDocuments can also give two networks' titles/comments the same text id (see
            // ResourceFileGuard), which makes the block refuse to import. The XML has each network's
            // own text, so treat those references as missing: the rebuild below re-adds them from
            // the XML under unique ids, after which the duplicated entries can go.
            var duplicateIds = new HashSet<string>(res == null ? Array.Empty<string>() : ResourceFileGuard.FindDuplicateIds(res));
            var (newDcl, newRes) = RebuildDclWithNetworkTitles(docs[dclIndex].Content, res, allNetworkInfos, duplicateIds);
            foreach (var id in duplicateIds.Where(id => !newDcl.Contains($"\"{id}\"")))
                newRes = Regex.Replace(newRes, $@"(?m)^[ \t]*-[ \t]*id:[ \t]*{Regex.Escape(id)}[ \t]*\r?\n(?:(?![ \t]*-[ \t]*id:).*(?:\r?\n|$))*", "");

            docs[dclIndex] = docs[dclIndex] with { Content = newDcl };
            if (resIndex >= 0) docs[resIndex] = docs[resIndex] with { Content = newRes };
            else docs.Add(new BlockDocument($"{block.Name}.s7res", newRes));
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // GRAPH (S7-GRAPH/SFC) blocks can never be read via ExportAsDocuments (the .s7dcl/.s7res
    // route every other language uses) - TIA Portal fails that call with a misleading
    // "know-how-protected" error regardless of actual protection state; the real cause is that
    // route simply doesn't support GRAPH's language. The only working mechanism is this
    // different Siemens API - PlcBlock.Export(FileInfo, ExportOptions) producing a single XML
    // document - which additionally requires the block to be consistent (compiled) first.
    private ExportResult ReadGraphBlock(PlcBlock block, RawXmlCapture? capture)
    {
        if (!block.IsConsistent)
        {
            return new ExportResult(false, Array.Empty<BlockDocument>(),
                $"Block '{block.Name}' is a GRAPH block and is not consistent. GRAPH export requires a consistent/compiled block - call compile first, then read it again.");
        }

        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var outFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(block.Name) + ".xml"));
            try
            {
                block.Export(outFile, ExportOptions.WithDefaults);
            }
            catch (Exception ex)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), $"GRAPH export failed: {ex.Message}");
            }

            string xml;
            try
            {
                xml = File.ReadAllText(outFile.FullName);
                capture?.Take(outFile);
            }
            catch (Exception ex)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), $"Could not read exported GRAPH XML: {ex.Message}");
            }

            string il;
            try
            {
                il = GraphConverter.XmlToIL(xml);
            }
            catch (Exception ex)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(),
                    $"GRAPH XML export succeeded but conversion to the readable intermediate language failed: {ex.GetType().Name}: {ex.Message}");
            }

            var doc = new BlockDocument($"{block.Name}.graph.il", il);
            return new ExportResult(true, new[] { doc }, null);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // A block whose declared language is STL (the whole block, not just one embedded network)
    // fails ExportAsDocuments identically to a mixed block. Rather than the raw single-XML
    // Export() route (which hands back TIA's internal block-XML schema - complete and lossless,
    // but not actual STL/AWL text), this uses PlcSoftware.ExternalSourceGroup.GenerateSource -
    // the Openness equivalent of the GUI's "Generate source" command - which writes TIA's own
    // real AWL mnemonic text straight to disk: genuine "FUNCTION ... NETWORK ... NOP 0; CLR; ...
    // END_FUNCTION" text, not XML. No fallback to the XML route - if GenerateSource fails, that's
    // surfaced directly rather than silently degrading to a different, less readable format.
    private ExportResult ReadPureStlBlock(PlcSoftware software, PlcBlock block)
    {
        if (!block.IsConsistent)
        {
            return new ExportResult(false, Array.Empty<BlockDocument>(),
                $"Block '{block.Name}' is not consistent. Reading an STL block requires a consistent/compiled block - call compile first, then read it again.");
        }

        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export-stl", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var outFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(block.Name) + ".awl"));
            try
            {
                software.ExternalSourceGroup.GenerateSource(new IGenerateSource[] { block }, outFile);
            }
            catch (Exception ex)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), $"STL source generation failed: {ex.Message}");
            }

            var doc = new BlockDocument($"{block.Name}.awl", File.ReadAllText(outFile.FullName));
            return new ExportResult(true, new[] { doc }, null);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // A block whose primary language is FBD/LAD/SCL but contains one or more embedded STL
    // networks can't be read via ExportAsDocuments at all - not because of anything about the
    // FBD/LAD/SCL content, but because TIA's SIMATIC-SD converter refuses the whole block if ANY
    // network inside is STL. There is no per-network export API (no CompileUnit/Network object
    // exists anywhere in the Openness object model), so the only way to get the well-understood,
    // already-working .s7dcl rendering for the non-STL networks is this relay: strip the STL
    // CompileUnit(s) out of the XML export, import the result as a disposable temp block in a
    // disposable scratch group (now valid - no STL left), run the EXISTING ExportAsDocuments path
    // against that temp block, then append the STL network(s) back as their own raw, complete XML
    // (filtered from the same original export - a lossless subset, not a translated rendering).
    // The temp group (and the block inside it) is deleted immediately after, leaving zero trace
    // in the project. No compile is needed anywhere in this path.
    private ExportResult ReadMixedStlBlock(PlcSoftware software, PlcBlock block, RawXmlCapture? capture)
    {
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export-stl-relay", Guid.NewGuid().ToString("N")));
        outDir.Create();
        PlcBlockUserGroup? relayGroup = null;
        try
        {
            var xmlFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(block.Name) + ".xml"));
            try
            {
                block.Export(xmlFile, ExportOptions.WithDefaults);
            }
            catch (Exception ex)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), !block.IsConsistent
                    ? $"Block '{block.Name}' is not consistent - compile the PLC (compile), then read it again."
                    : $"Could not export the block via the XML route to relay around its embedded STL network(s): {ex.Message}");
            }
            capture?.Take(xmlFile);

            var xdoc = XDocument.Load(xmlFile.FullName);
            var compileUnits = xdoc.Descendants("SW.Blocks.CompileUnit").ToList();
            var isStlFlags = compileUnits
                .Select(cu => (string?)cu.Element("AttributeList")?.Element("ProgrammingLanguage") == "STL")
                .ToList();
            var stlUnits = compileUnits.Where((_, i) => isStlFlags[i]).ToList();

            if (stlUnits.Count == 0)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(),
                    "Export failed with the STL-network signature, but no STL network was found in the XML export - this block may need to be read manually in the TIA Portal GUI.");
            }

            // Capture every network's title/comment - the only part of an STL network that
            // .s7dcl/.s7res CAN represent - and its position among ALL networks (STL and non-STL) in
            // original document order, before the STL CompileUnits are stripped below. This is
            // captured for non-STL networks too, not just STL ones: the relay reimport (importing
            // the XML with only the STL units removed, then ExportAsDocuments-ing
            // that as a temp block) does NOT reliably carry a surviving network's own
            // S7_NetworkTitle/S7_NetworkComment pragma into the relayed .s7dcl the way a direct,
            // non-relayed export of the same network would - so those need patching back in from this
            // same original export too. RebuildDclWithNetworkTitles uses this to splice a placeholder
            // network back in for each STL network (at the exact slot the real network occupies, so
            // "Network N" numbering/order matches the TIA Portal GUI - the STL network's actual logic
            // still only lives in '<name>.stl-networks.xml', see that method's doc comment for why the
            // logic itself can't follow) and to patch the title/comment pragma back onto each
            // surviving network's own relayed text where the relay dropped it.
            var allNetworkInfos = new List<StlNetworkInfo>();
            for (int i = 0; i < compileUnits.Count; i++)
            {
                allNetworkInfos.Add(new StlNetworkInfo(
                    i,
                    isStlFlags[i],
                    ExtractCompileUnitTexts(compileUnits[i], "Title"),
                    ExtractCompileUnitTexts(compileUnits[i], "Comment")));
            }

            // Snapshot the STL network(s) as raw, complete XML before stripping them out below -
            // a full clone of the export with every non-STL CompileUnit removed, so the STL
            // networks keep their real surrounding structure/attributes rather than being
            // reduced to a lossy text rendering.
            var stlXml = new XDocument(xdoc);
            foreach (var unit in stlXml.Descendants("SW.Blocks.CompileUnit").ToList())
            {
                var isStl = (string?)unit.Element("AttributeList")?.Element("ProgrammingLanguage") == "STL";
                if (!isStl) unit.Remove();
            }

            foreach (var unit in stlUnits)
            {
                unit.Remove();
            }

            var relayId = Guid.NewGuid().ToString("N").Substring(0, 8);
            var tempName = "TiaMcpReadRelay_" + relayId;

            var nameEl = xdoc.Descendants("Name").FirstOrDefault();
            if (nameEl != null) nameEl.Value = tempName;
            var autoNumEl = xdoc.Descendants("AutoNumber").FirstOrDefault();
            if (autoNumEl != null) autoNumEl.Value = "true";

            var strippedFile = new FileInfo(Path.Combine(outDir.FullName, tempName + ".xml"));
            xdoc.Save(strippedFile.FullName);

            relayGroup = software.BlockGroup.Groups.Create("TiaMcpReadRelay_" + relayId);
            relayGroup.Blocks.Import(strippedFile, ImportOptions.Override);

            var tempBlock = relayGroup.Blocks.OfType<PlcBlock>().FirstOrDefault(b => b.Name == tempName);
            if (tempBlock == null)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), "Relay import succeeded but the temporary block could not be found afterward.");
            }

            var relayExportDir = new DirectoryInfo(Path.Combine(outDir.FullName, "relay-export"));
            relayExportDir.Create();
            var relayResult = tempBlock.ExportAsDocuments(relayExportDir, tempBlock.Name);
            if (relayResult.State == DocumentResultState.Failure)
            {
                var msg = string.Join("; ", relayResult.Messages.Select(m => m.Message));
                return new ExportResult(false, Array.Empty<BlockDocument>(), $"Relay export (after removing the STL network(s)) failed unexpectedly: {msg}");
            }

            var docs = relayResult.ExportedDocuments
                .Select(f => new BlockDocument(
                    f.Name.Replace(tempName, block.Name),
                    File.ReadAllText(f.FullName).Replace(tempName, block.Name)))
                .ToList();

            // Patching titles/comments back in (below) is a best-effort improvement on top of an
            // already-successful relay read, not something that should be able to fail the whole
            // read - if the .s7dcl has some shape this text-splicing doesn't handle, fall back to the
            // plain relayed .s7dcl/.s7res (every network's title/comment then stays available only in
            // '<name>.stl-networks.xml', same as before this patching existed) rather than losing the
            // read entirely.
            try
            {
                var dclIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7dcl", StringComparison.OrdinalIgnoreCase));
                if (dclIndex >= 0)
                {
                    var resIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7res", StringComparison.OrdinalIgnoreCase));
                    var (newDcl, newRes) = RebuildDclWithNetworkTitles(
                        docs[dclIndex].Content,
                        resIndex >= 0 ? docs[resIndex].Content : null,
                        allNetworkInfos);

                    docs[dclIndex] = docs[dclIndex] with { Content = newDcl };
                    if (resIndex >= 0) docs[resIndex] = docs[resIndex] with { Content = newRes };
                    else docs.Add(new BlockDocument($"{block.Name}.s7res", newRes));
                }
            }
            catch { /* best effort - leave the plain relayed .s7dcl/.s7res as they were */ }

            // The relay block is a fresh import on every read, so TIA Portal gives its texts new ids
            // each time; renumber them so an unchanged block reads back identically (otherwise
            // write_source_tree sees it as changed in TIA Portal since the read).
            {
                var dclIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7dcl", StringComparison.OrdinalIgnoreCase));
                if (dclIndex >= 0)
                {
                    var resIndex = docs.FindIndex(d => d.FileName.EndsWith(".s7res", StringComparison.OrdinalIgnoreCase));
                    var (dcl, res) = MlcIds.Renumber(docs[dclIndex].Content, resIndex >= 0 ? docs[resIndex].Content : null);
                    // The relay block is numbered automatically, so TIA Portal left S7_BlockNumber
                    // out - and writing the .s7dcl back would then renumber the block.
                    if (!block.AutoNumber) dcl = S7dclSource.WithBlockNumber(dcl, block.Number);
                    docs[dclIndex] = docs[dclIndex] with { Content = dcl };
                    if (resIndex >= 0) docs[resIndex] = docs[resIndex] with { Content = res! };
                }
            }

            // Each network's title/comment now also lives in .s7dcl/.s7res (above, best effort) so it
            // reads consistently across the whole block; only the STL instructions themselves - which
            // .s7dcl has no notation for - live in the sidecar below, as either real AWL text (tried
            // first) or, failing that, raw XML (see TryGenerateStlNetworksAwl's doc comment for the
            // mechanism and why the fallback exists). Either way it's labeled with the same "Network N"
            // overall position used in the .s7dcl placeholder/TIA Portal GUI, since GenerateSource's
            // own AWL output has no notion of a network's position among the block's OTHER (non-STL)
            // networks - without that label, a genuinely mixed block (some STL, some FBD/LAD networks)
            // would give a reader no way to interleave the two sides back into GUI network order.
            var stlOnlyInfos = allNetworkInfos.Where(n => n.IsStl).ToList();
            var awlDoc = TryGenerateStlNetworksAwl(software, block.Name, stlXml, stlOnlyInfos, outDir, relayId);
            if (awlDoc != null)
            {
                docs.Add(awlDoc);
            }
            else
            {
                // Best effort - a navigation aid on top of the (already correct) raw XML, not
                // something that should be able to fail the read.
                try
                {
                    AnnotateStlNetworksXml(stlXml, stlOnlyInfos);
                }
                catch { /* best effort - leave the sidecar XML unlabeled */ }
                docs.Add(new BlockDocument($"{block.Name}.stl-networks.xml", stlXml.ToString()));
            }

            return new ExportResult(true, docs, null);
        }
        finally
        {
            if (relayGroup != null)
            {
                try { relayGroup.Delete(); } catch { /* best effort cleanup */ }
            }
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // Second relay on top of ReadMixedStlBlock's primary one: renders the already-isolated
    // STL-only stlXml through TIA's own GenerateSource converter (the same one ReadPureStlBlock
    // uses for whole-block STL) to get real AWL mnemonic text instead of raw XML - by building a
    // SYNTHETIC whole-block-STL clone out of just the embedded STL networks. GenerateSource's
    // "must be SCL or STL" check reads the block's own top-level ProgrammingLanguage attribute,
    // not each network's own copy - a mixed block carries its primary language there (e.g. FBD)
    // even when every remaining network, after stripping, is STL - so this rewrites that one
    // attribute to STL. SetENOAutomatically - an FBD/LAD-only attribute, invalid on a block
    // declared STL - is dropped for the same reason (Import() rejects it otherwise with an
    // explicit "attribute ... is not supported" error). The resulting temp block needs to be
    // consistent before GenerateSource will touch it (same requirement ReadPureStlBlock has for a
    // real whole-block-STL block) - tries a per-block compile via GetService&lt;ICompilable&gt;()
    // first (cheap, doesn't touch the rest of the PLC's compile state); PlcBlock doesn't
    // statically declare ICompilable but the service resolves at runtime regardless. Tested
    // end-to-end against a real production block with 20+ embedded STL networks in an
    // FBD-declared block. Best-effort: returns null on any failure so the caller falls back to
    // the raw-XML sidecar rather than losing the read - this synthetic-block trick can plausibly
    // fail in ways the established raw-XML route never risks (an interface shape GenerateSource
    // won't accept from an STL-declared block, e.g.), so correctness always wins over the nicer
    // rendering.
    // Block-level attributes valid only on an FBD/LAD-declared block: Import() rejects each with
    // an explicit "Attribute 'X' ... is not supported" error once the block's own
    // ProgrammingLanguage is forced to STL, so each has to be stripped before import can succeed.
    private static readonly string[] FbdLadOnlyBlockAttributes = { "SetENOAutomatically", "IsIECCheckEnabled" };

    private BlockDocument? TryGenerateStlNetworksAwl(PlcSoftware software, string blockName, XDocument stlXml, List<StlNetworkInfo> stlOnlyInfos, DirectoryInfo outDir, string relayId)
    {
        PlcBlockUserGroup? awlRelayGroup = null;
        try
        {
            var awlXdoc = new XDocument(stlXml);

            var blockLangEl = awlXdoc.Descendants("ProgrammingLanguage").FirstOrDefault();
            if (blockLangEl == null) return null;
            blockLangEl.Value = "STL";

            foreach (var incompatibleName in FbdLadOnlyBlockAttributes)
            {
                foreach (var el in awlXdoc.Descendants(incompatibleName).ToList())
                {
                    el.Remove();
                }
            }

            var tempName = "TiaMcpReadRelaySTL_" + relayId;
            var nameEl = awlXdoc.Descendants("Name").FirstOrDefault();
            if (nameEl != null) nameEl.Value = tempName;
            var autoNumEl = awlXdoc.Descendants("AutoNumber").FirstOrDefault();
            if (autoNumEl != null) autoNumEl.Value = "true";

            var strippedFile = new FileInfo(Path.Combine(outDir.FullName, tempName + ".xml"));
            awlXdoc.Save(strippedFile.FullName);

            awlRelayGroup = software.BlockGroup.Groups.Create("TiaMcpReadRelaySTL_" + relayId);
            awlRelayGroup.Blocks.Import(strippedFile, ImportOptions.Override);

            var tempBlock = awlRelayGroup.Blocks.OfType<PlcBlock>().FirstOrDefault(b => b.Name == tempName);
            if (tempBlock == null) return null;

            if (!tempBlock.IsConsistent)
            {
                try
                {
                    tempBlock.GetService<ICompilable>()?.Compile();
                }
                catch { /* fall through - GenerateSource below just fails if still inconsistent */ }
            }

            var awlFile = new FileInfo(Path.Combine(outDir.FullName, tempName + ".awl"));
            software.ExternalSourceGroup.GenerateSource(new IGenerateSource[] { tempBlock }, awlFile);

            var text = File.ReadAllText(awlFile.FullName).Replace(tempName, blockName);
            text = AnnotateAwlNetworkNumbers(text, stlOnlyInfos);
            return new BlockDocument($"{blockName}.stl-networks.awl", text);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (awlRelayGroup != null)
            {
                try { awlRelayGroup.Delete(); } catch { /* best effort cleanup */ }
            }
        }
    }

    // Inserts a "// Network N [: Title]" comment line right before each "NETWORK" keyword in
    // GenerateSource's AWL output, in the same order stlOnlyInfos lists them (both derive from the
    // same original document order, never reordered by anything upstream) - the AWL text itself
    // has no notion of a network's position among the block's OTHER, non-STL networks, so without
    // this label there'd be no way to line an STL network here up with its empty placeholder slot
    // in the relayed .s7dcl (or with the TIA Portal GUI's own network numbering) in a genuinely
    // mixed block. N is 1-based, matching the GUI. Falls back to leaving a network unlabeled
    // (rather than throwing) if the count of "NETWORK" lines found doesn't match stlOnlyInfos - a
    // shape mismatch here means something upstream changed and this should degrade, not corrupt.
    private static string AnnotateAwlNetworkNumbers(string awl, List<StlNetworkInfo> stlOnlyInfos)
    {
        var lines = awl.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        var networkIndex = 0;
        foreach (var line in lines)
        {
            if (line.Trim() == "NETWORK" && networkIndex < stlOnlyInfos.Count)
            {
                var info = stlOnlyInfos[networkIndex];
                var title = info.Title.FirstOrDefault(t => t.Culture == "en-US").Text ?? info.Title.FirstOrDefault().Text;
                sb.Append("// Network ").Append(info.OrdinalAmongAll + 1)
                    .Append(string.IsNullOrEmpty(title) ? "" : ": " + title)
                    .Append('\n');
                networkIndex++;
            }
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    private sealed record StlNetworkInfo(int OrdinalAmongAll, bool IsStl, List<(string Culture, string Text)> Title, List<(string Culture, string Text)> Comment);

    private static List<(string Culture, string Text)> ExtractCompileUnitTexts(XElement compileUnit, string compositionName)
    {
        var result = new List<(string, string)>();
        var mlText = compileUnit.Element("ObjectList")?.Elements("MultilingualText")
            .FirstOrDefault(mt => (string?)mt.Attribute("CompositionName") == compositionName);
        var items = mlText?.Element("ObjectList")?.Elements("MultilingualTextItem") ?? Enumerable.Empty<XElement>();
        foreach (var item in items)
        {
            var culture = (string?)item.Element("AttributeList")?.Element("Culture");
            var text = (string?)item.Element("AttributeList")?.Element("Text");
            if (!string.IsNullOrEmpty(culture) && !string.IsNullOrEmpty(text))
                result.Add((culture!, text!));
        }
        return result;
    }

    // Matches the leading "{ S7_Language := ...; ... }" attribute block that immediately precedes
    // every top-level NETWORK in a relayed .s7dcl export - both the single-line form ("{ S7_Language
    // := "FBD" }") and the multi-line form used once more attributes (S7_NetworkComment/Title) are
    // present. The \k<indent> backreference requires the same indentation before "NETWORK" as before
    // the opening "{", which is what distinguishes a network's own attribute block from an unrelated
    // one nested deeper inside a RUNG (e.g. "{ S7_Templates := ... }" before a timer call).
    private static readonly Regex NetworkStartRegex = new(
        @"(?m)^(?<indent>[ \t]*)\{(?<attrs>[^{}]*)\}[ \t]*\r?\n\k<indent>NETWORK\b",
        RegexOptions.Compiled);

    private static readonly Regex BlockEndRegex = new(@"(?m)^END_(FUNCTION_BLOCK|FUNCTION|DATA_BLOCK)\b", RegexOptions.Compiled);

    // Splices a placeholder "{ S7_Language := "STL"; S7_NetworkComment := "..."; S7_NetworkTitle :=
    // "..." } NETWORK RUNG END_RUNG END_NETWORK" block into the relayed .s7dcl at the exact position
    // each STL network occupies among ALL of the block's networks (stlNetworks carries that original
    // position), and appends the corresponding title/comment text as new MultiLingualTexts entries in
    // .s7res - the same S7_NetworkComment/S7_NetworkTitle mechanism TIA Portal itself already uses for
    // every non-STL network, just populated by hand here instead of by ExportAsDocuments. The
    // "S7_Language := "STL"" attribute (true - that network really is STL) is what tells a reader this
    // particular empty-bodied network isn't actually empty, unlike a genuinely blank FBD/LAD network.
    // The synthesized ids are prefixed "MLC_net" + a document-order index, which cannot collide with
    // TIA Portal's own short random-looking ids (e.g. "MLC_3ds").
    //
    // If the relayed .s7dcl doesn't have the expected "N leading-attribute-blocks-before-NETWORK,
    // matching N surviving (non-STL) networks" shape - the splicing assumption below - this bails out
    // and returns the .s7dcl/.s7res unchanged rather than risk mangling them; every network's
    // title/comment then simply stays available only in '<name>.stl-networks.xml' (STL networks) or
    // wherever the relay left it (surviving networks), same as before this method existed.
    // duplicateIds: text ids whose S7_NetworkTitle/S7_NetworkComment references are dropped and
    // re-added like missing ones - see PatchMissingNetworkTitles.
    private static (string Dcl, string Res) RebuildDclWithNetworkTitles(string dcl, string? res, List<StlNetworkInfo> allNetworkInfos, ISet<string>? duplicateIds = null)
    {
        var starts = NetworkStartRegex.Matches(dcl).Cast<Match>().ToList();
        var blockEndMatch = BlockEndRegex.Match(dcl);
        var tailStart = blockEndMatch.Success ? blockEndMatch.Index : dcl.Length;

        var survivingCount = allNetworkInfos.Count(n => !n.IsStl);
        if (starts.Count != survivingCount)
        {
            return (dcl, res ?? "MultiLingualTexts:\n");
        }

        var chunks = new List<string>();
        for (var i = 0; i < starts.Count; i++)
        {
            var chunkStart = starts[i].Index;
            var chunkEnd = i + 1 < starts.Count ? starts[i + 1].Index : tailStart;
            chunks.Add(dcl.Substring(chunkStart, chunkEnd - chunkStart));
        }

        var head = dcl.Substring(0, starts.Count > 0 ? starts[0].Index : tailStart);
        var tail = dcl.Substring(tailStart);
        var indent = starts.Count > 0 ? starts[0].Groups["indent"].Value : "    ";

        var resSb = new StringBuilder(string.IsNullOrEmpty(res) ? "MultiLingualTexts:\n" : res);
        if (resSb.Length > 0 && resSb[resSb.Length - 1] != '\n') resSb.Append('\n');

        var merged = new StringBuilder(head);
        var chunkIdx = 0;
        foreach (var info in allNetworkInfos)
        {
            merged.Append(info.IsStl
                ? RenderStlPlaceholderNetwork(info, indent, resSb)
                : PatchChunkNetworkTitle(chunks[chunkIdx++], info, resSb, duplicateIds));
        }
        merged.Append(tail);

        // The patching above writes '\n'; keep the files' own line endings so they aren't mixed.
        string Endings(string text, string? like) =>
            like != null && like.Contains("\r\n") ? text.Replace("\r\n", "\n").Replace("\n", "\r\n") : text;
        return (Endings(merged.ToString(), dcl), Endings(resSb.ToString(), res ?? dcl));
    }

    private static string RenderStlPlaceholderNetwork(StlNetworkInfo info, string indent, StringBuilder resSb)
    {
        var attrs = new List<string> { "S7_Language := \"STL\"" };

        if (info.Comment.Count > 0)
        {
            var id = $"MLC_net{info.OrdinalAmongAll}c";
            attrs.Add($"S7_NetworkComment := \"{id}\"");
            AppendResEntry(resSb, id, info.Comment);
        }
        if (info.Title.Count > 0)
        {
            var id = $"MLC_net{info.OrdinalAmongAll}t";
            attrs.Add($"S7_NetworkTitle := \"{id}\"");
            AppendResEntry(resSb, id, info.Title);
        }

        var sb = new StringBuilder();
        sb.Append(indent).Append('{').Append('\n');
        for (var i = 0; i < attrs.Count; i++)
            sb.Append(indent).Append(indent).Append(attrs[i]).Append(i < attrs.Count - 1 ? ";\n" : "\n");
        sb.Append(indent).Append('}').Append('\n');
        sb.Append(indent).Append("NETWORK").Append('\n');
        sb.Append(indent).Append(indent).Append("RUNG").Append('\n');
        sb.Append(indent).Append(indent).Append("END_RUNG").Append('\n');
        sb.Append(indent).Append("END_NETWORK").Append('\n');
        return sb.ToString();
    }

    // Patches a surviving (non-STL) network's own leading attribute block with
    // S7_NetworkTitle/S7_NetworkComment when the relay reimport dropped it - this happens even for
    // networks the relay never touched beyond carrying them through Import()/ExportAsDocuments
    // again. Only adds what's actually missing: a chunk that already carries its own
    // S7_NetworkTitle or S7_NetworkComment keeps it untouched, this only fills the gap - except a
    // reference to one of duplicateIds, which is dropped and re-added from info.
    private static string PatchChunkNetworkTitle(string chunk, StlNetworkInfo info, StringBuilder resSb, ISet<string>? duplicateIds = null)
    {
        var match = NetworkStartRegex.Match(chunk);
        if (!match.Success || match.Index != 0) return chunk;

        var indent = match.Groups["indent"].Value;
        var attrs = match.Groups["attrs"].Value.Split(';').Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        var dropped = duplicateIds == null || duplicateIds.Count == 0 ? 0 : attrs.RemoveAll(a =>
            (a.StartsWith("S7_NetworkTitle") || a.StartsWith("S7_NetworkComment")) && duplicateIds.Any(id => a.Contains($"\"{id}\"")));

        var hasTitle = attrs.Any(a => a.StartsWith("S7_NetworkTitle"));
        var hasComment = attrs.Any(a => a.StartsWith("S7_NetworkComment"));
        var needsTitle = !hasTitle && info.Title.Count > 0;
        var needsComment = !hasComment && info.Comment.Count > 0;
        if (!needsTitle && !needsComment && dropped == 0) return chunk;

        if (needsComment)
        {
            var id = $"MLC_net{info.OrdinalAmongAll}c";
            attrs.Add($"S7_NetworkComment := \"{id}\"");
            AppendResEntry(resSb, id, info.Comment);
        }
        if (needsTitle)
        {
            var id = $"MLC_net{info.OrdinalAmongAll}t";
            attrs.Add($"S7_NetworkTitle := \"{id}\"");
            AppendResEntry(resSb, id, info.Title);
        }

        var pragma = new StringBuilder();
        pragma.Append(indent).Append('{').Append('\n');
        for (var i = 0; i < attrs.Count; i++)
            pragma.Append(indent).Append(indent).Append(attrs[i]).Append(i < attrs.Count - 1 ? ";\n" : "\n");
        pragma.Append(indent).Append('}');

        return pragma + "\n" + indent + "NETWORK" + chunk.Substring(match.Length);
    }

    private static void AppendResEntry(StringBuilder resSb, string id, List<(string Culture, string Text)> texts)
    {
        resSb.Append("  - id: ").Append(id).Append('\n');
        foreach (var (culture, text) in texts)
        {
            var normalized = text.Replace("\r\n", "\n");
            if (normalized.IndexOf('\n') < 0)
            {
                resSb.Append("    ").Append(culture).Append(": '").Append(normalized.Replace("'", "''")).Append("'\n");
                continue;
            }

            // Multi-line text as a YAML block scalar, like TIA's own export: inside a quoted
            // scalar YAML folds each line break into a space, so the import would lose them.
            // '+' keeps a trailing line break, '-' means there is none; an explicit indent (2)
            // is only needed when the first line itself starts with whitespace.
            var keepTrailing = normalized.EndsWith("\n");
            var lines = (keepTrailing ? normalized.Substring(0, normalized.Length - 1) : normalized).Split('\n');
            resSb.Append("    ").Append(culture).Append(": |")
                .Append(lines[0].StartsWith(" ") || lines[0].StartsWith("\t") ? "2" : "")
                .Append(keepTrailing ? '+' : '-').Append('\n');
            foreach (var line in lines)
            {
                if (line.Length > 0) resSb.Append("      ").Append(line);
                resSb.Append('\n');
            }
        }
    }

    // Labels each STL CompileUnit left in the sidecar XML with the same network number/title the
    // relayed .s7dcl now shows for its placeholder, as an XML comment right before the CompileUnit -
    // purely a navigation aid so a network title seen in .s7dcl (or in the TIA Portal GUI) can be
    // located here; the CompileUnit XML itself is untouched.
    private static void AnnotateStlNetworksXml(XDocument stlXml, List<StlNetworkInfo> stlNetworkInfos)
    {
        var units = stlXml.Descendants("SW.Blocks.CompileUnit").ToList();
        for (var i = 0; i < units.Count && i < stlNetworkInfos.Count; i++)
        {
            var title = stlNetworkInfos[i].Title.FirstOrDefault(t => t.Culture == "en-US").Text
                ?? stlNetworkInfos[i].Title.FirstOrDefault().Text;
            var label = $" Network {stlNetworkInfos[i].OrdinalAmongAll + 1}{(string.IsNullOrEmpty(title) ? "" : ": " + title)} ";
            units[i].AddBeforeSelf(new XComment(label));
        }
    }

    // Renders the interface from one XML Export() of the instance. Interface.Members is a flat
    // list with every array element as its own member (10,000+ for an FB with an alarm
    // multi-instance), each read costing a round trip to TIA Portal - seconds per DB. The XML
    // lists the same struct/UDT/multi-instance members once, with arrays as a single member.
    // Falls back to the object model if the export or parse fails.
    private static string FormatInstanceInterface(InstanceDB idb)
    {
        try { return FormatInstanceInterfaceFromXml(idb); }
        catch { return FormatInstanceInterfaceFromMembers(idb); }
    }

    private static string FormatInstanceInterfaceFromXml(InstanceDB idb)
    {
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "idb", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var xmlFile = new FileInfo(Path.Combine(outDir.FullName, "idb.xml"));
            // WithDefaults: without it, UDT members still at their default value are left out.
            idb.Export(xmlFile, ExportOptions.WithDefaults);
            var iface = XDocument.Load(xmlFile.FullName).Descendants().First(e => e.Name.LocalName == "Interface");

            var lines = new List<string>();
            void Walk(IEnumerable<XElement> members, string prefix)
            {
                foreach (var m in members)
                {
                    // Quoted like an SCL access path needs it (e.g. "M1-01", "Date").
                    var name = (string?)m.Attribute("Name") ?? "?";
                    var path = prefix + SclNames.Element(name);
                    lines.Add($"{path} : {(string?)m.Attribute("Datatype") ?? "?"}");
                    Walk(ChildMembers(m), path + ".");
                }
            }
            // A struct/array-of-struct member nests its members directly, a UDT or multi-instance
            // member under Sections/Section.
            static IEnumerable<XElement> ChildMembers(XElement parent) =>
                parent.Elements().SelectMany(e =>
                    e.Name.LocalName == "Member" ? new[] { e } :
                    e.Name.LocalName == "Sections" ? e.Elements().SelectMany(s => s.Elements().Where(m => m.Name.LocalName == "Member")) :
                    Enumerable.Empty<XElement>());

            var sections = iface.Elements().Where(e => e.Name.LocalName == "Sections").Elements()
                .Where(s => (string?)s.Attribute("Name") is not ("Temp" or "Constant"));
            foreach (var section in sections)
                Walk(section.Elements().Where(m => m.Name.LocalName == "Member"), "");

            var sb = new StringBuilder();
            sb.AppendLine($"Resolved interface of '{idb.Name}' (instance of '{idb.InstanceOfName}'), {lines.Count} members:");
            foreach (var line in lines) sb.AppendLine(line);
            return sb.ToString();
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    private static string FormatInstanceInterfaceFromMembers(InstanceDB idb)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Resolved interface of '{idb.Name}' (instance of '{idb.InstanceOfName}'), {idb.Interface.Members.Count} members:");
        foreach (Member member in idb.Interface.Members)
        {
            string dataType;
            try { dataType = member.GetAttribute("DataTypeName")?.ToString() ?? "?"; }
            catch { dataType = "?"; }
            sb.AppendLine($"{SclNames.Element(member.Name)} : {dataType}");
        }
        return sb.ToString();
    }

    // Bulk ListPlcTypes + ReadUdt for read_source_tree - see ReadAllBlocks.
    public IReadOnlyList<(TypeSummary Type, ExportResult Result)> ReadAllUdts(string plcName, Func<string, string, IReadOnlyCollection<string>?>? formats = null, ExportingItem? exporting = null)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var summaries = new List<TypeSummary>();
        var objects = new List<PlcType>();
        WalkTypes(plcName, software.TypeGroup.Types, software.TypeGroup.Groups, "", summaries, objects);
        return Selected(summaries, objects, formats, s => (s.GroupPath, s.Name), exporting)
            .Select(x => (x.Summary, ReadSafely(() => ReadInFormats(x.Object.Name, x.Formats, _ => ReadUdt(x.Object), f => x.Object.Export(f, ExportOptions.WithDefaults))))).ToList();
    }

    // UDTs (PlcType) export via the same ExportAsDocuments/.s7dcl route as SCL/FBD/LAD blocks,
    // producing plain "TYPE Name : STRUCT ... END_STRUCT; END_TYPE" text, plus a .s7res when
    // members carry comments - import then needs that .s7res next to the .s7dcl too.
    private static ExportResult ReadUdt(PlcType type)
    {
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "export-udt", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            Siemens.Engineering.SW.DocumentExportResult? result = null;
            string? exportError = null;
            try
            {
                result = type.ExportAsDocuments(outDir, FileStem(type.Name));
                if (result.State == DocumentResultState.Failure)
                {
                    exportError = string.Join("; ", result.Messages.Select(m => m.Message));
                    result = null;
                }
            }
            catch (Exception ex)
            {
                exportError = ex.Message;
            }

            var docs = result?.ExportedDocuments
                .Select(f => new BlockDocument(f.Name, File.ReadAllText(f.FullName)))
                .ToList() ?? new List<BlockDocument>();

            if (docs.Count == 0)
            {
                return new ExportResult(false, Array.Empty<BlockDocument>(), exportError ?? "Export produced no documents.");
            }

            return new ExportResult(true, docs, null);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // A .s7dcl of a block with embedded STL networks is refused before this: the import would
    // silently delete them (see S7dclSource.FindWriteProblems and BlockKind.Write).
    public ImportResult WriteBlock(string plcName, string blockName, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
        if (found == null)
        {
            return new ImportResult(false, new[] { $"Block '{blockName}' not found in PLC '{plcName}'. Only an existing block can be overwritten; add a new file to the source tree to create one." });
        }

        var (block, owner) = found.Value;

        if (RefusedAfterFailedImport() is { } refused) return refused;
        if (IsFailsafe(block)) return FailsafeFromS7dcl(block.Name, block.ProgrammingLanguage.ToString());

        if (block.ProgrammingLanguage == ProgrammingLanguage.GRAPH)
        {
            return WriteGraphBlock(software, block, owner, documents);
        }

        // A block whose declared language is STL (the whole block) round-trips as real AWL
        // mnemonic text, mirroring ReadPureStlBlock's use of GenerateSource() on the way out.
        if (block.ProgrammingLanguage == ProgrammingLanguage.STL)
        {
            return WriteStlBlock(software, block.Name, documents);
        }

        return Imported(plcName, blockName, ImportBlockDocuments(owner, blockName, documents, ImportDocumentOptions.Override));
    }

    // After a failed call: a message when the TIA Portal process is gone - an Openness error then
    // only says which method failed. Null while it still runs.
    private string? PortalStopped()
    {
        try
        {
            if (_tiaPortal == null) return null;
            using var process = System.Diagnostics.Process.GetProcessById(_tiaPortal.GetCurrentProcess().Id);
            if (!process.HasExited) return null;
        }
        catch
        {
            // Gone: Openness or GetProcessById threw.
        }
        return $"TIA Portal stopped during the import (unsaved changes in the project are lost). Its crash report is under {DiagnosticsFolder}. Start TIA Portal again and call tia_connect.";
    }

    private static string DiagnosticsFolder =>
        $@"C:\ProgramData\Siemens\Automation\Portal {OpennessAssemblyResolver.Selected.PortalVersion}\Diagnostics";

    // GRAPH write, mirroring ReadGraphBlock's use of the separate PlcBlock.Export/
    // PlcBlockComposition.Import XML API (not ImportFromDocuments). Conservative by design -
    // see GraphConverter.ILToXml's doc comment for exactly what it will and won't regenerate.
    private ImportResult WriteGraphBlock(PlcSoftware software, PlcBlock block, PlcBlockComposition owner, IReadOnlyList<BlockDocument> documents)
    {
        if (!block.IsConsistent)
        {
            return new ImportResult(false, new[] { $"Block '{block.Name}' is not consistent. GRAPH write requires a consistent/compiled block - call compile first, then try again." });
        }

        if (documents.Count == 0 || string.IsNullOrWhiteSpace(documents[0].Content))
        {
            return new ImportResult(false, new[] { "No content provided - the '<name>.graph.il' file is empty." });
        }

        var ilContent = documents[0].Content;
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "graph-write", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var originalFile = new FileInfo(Path.Combine(outDir.FullName, block.Name + "_original.xml"));
            try
            {
                block.Export(originalFile, ExportOptions.WithDefaults);
            }
            catch (Exception ex)
            {
                return new ImportResult(false, new[] { $"Could not re-export the current GRAPH XML to compute the edit: {ex.Message}" });
            }

            string newXml;
            try
            {
                newXml = GraphConverter.ILToXml(ilContent, File.ReadAllText(originalFile.FullName));
            }
            catch (Exception ex)
            {
                return new ImportResult(false, new[] { ex.Message });
            }

            var importFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(block.Name) + ".xml"));
            File.WriteAllText(importFile.FullName, newXml);

            try
            {
                // The target block name/identity comes from the XML's own <Name> element, which
                // ILToXml leaves unchanged - this is a true in-place overwrite of the original
                // block (same Number too), not a new block, avoiding the block-Number collision
                // risk documented in the plan's G0 findings.
                owner.Import(importFile, ImportOptions.Override);
            }
            catch (Exception ex)
            {
                return new ImportResult(false, new[] { $"GRAPH import failed: {ex.Message}" });
            }

            var messages = new List<string> { "GRAPH block updated." };

            // Given how much more can silently go wrong in hand-rolled graphical XML than in
            // text SCL/FBD, auto-recompile immediately and surface errors in the same response
            // rather than reporting success on import alone.
            try
            {
                var compileResult = software.GetService<ICompilable>().Compile();
                messages.Add($"Recompiled: {compileResult.State}, {compileResult.ErrorCount} error(s), {compileResult.WarningCount} warning(s).");
                foreach (var m in compileResult.Messages.Cast<CompilerResultMessage>().Where(m => m.State == CompilerResultState.Error))
                {
                    messages.Add($"[Error] {m.Description}");
                }
            }
            catch (Exception ex)
            {
                messages.Add($"(Import succeeded but recompile failed to run: {ex.Message})");
            }

            return new ImportResult(true, messages);
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // Whole-block STL create/write - the import counterpart to ReadPureStlBlock's GenerateSource()
    // export. Openness has no direct "create/overwrite this block from AWL text" API, so this
    // reproduces the GUI's own External source files workflow: write the AWL text to a temp file,
    // register it as a PlcExternalSource via CreateFromFile, then call GenerateBlocksFromSource() -
    // the Openness equivalent of the GUI's right-click "Generate blocks from source" command. If a
    // block with the name embedded in the AWL text (the FUNCTION/FUNCTION_BLOCK/DATA_BLOCK header,
    // not necessarily this method's blockName parameter) already exists anywhere in the PLC, it's
    // updated in place (same group/position); otherwise a new block is created - in targetGroup
    // when given (via the PlcBlockUserGroup-overload), else at the Program blocks root. The
    // external source registration is deleted again afterward so it doesn't linger in the
    // project's "External source files" node. Verified: in-place overwrite (both a no-op and a
    // real content-change round-trip) against a whole-block-STL scratch block; new-block creation
    // at root and in a nested group against fresh probe blocks (see CreateStlBlock).
    private ImportResult WriteStlBlock(PlcSoftware software, string blockName, IReadOnlyList<BlockDocument> documents, PlcBlockUserGroup? targetGroup = null)
    {
        if (documents.Count == 0 || string.IsNullOrWhiteSpace(documents[0].Content))
        {
            return new ImportResult(false, new[] { "No content provided - the '<name>.awl' file is empty." });
        }

        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "stl-write", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var sourceFile = new FileInfo(Path.Combine(outDir.FullName, FileStem(blockName) + ".awl"));
            File.WriteAllText(sourceFile.FullName, documents[0].Content);

            var externalSourceName = "TiaMcpStlWrite_" + Guid.NewGuid().ToString("N");
            PlcExternalSource? externalSource = null;
            try
            {
                externalSource = software.ExternalSourceGroup.ExternalSources.CreateFromFile(externalSourceName, sourceFile.FullName);
                if (targetGroup != null)
                {
                    externalSource.GenerateBlocksFromSource(targetGroup, GenerateBlockOption.None);
                }
                else
                {
                    externalSource.GenerateBlocksFromSource();
                }
            }
            catch (Exception ex)
            {
                return new ImportResult(false, new[] { $"STL import failed: {ex.Message}" });
            }
            finally
            {
                try { externalSource?.Delete(); } catch { /* best effort cleanup */ }
            }

            var written = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
            if (written == null)
            {
                return new ImportResult(false, new[]
                {
                    $"Generate blocks from source completed, but no block named '{blockName}' exists afterward - the AWL text's FUNCTION/FUNCTION_BLOCK/DATA_BLOCK header name must match blockName exactly.",
                });
            }

            return new ImportResult(true, new[] { "STL block written." });
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // Brand-new whole-block-STL creation. Unlike SCL/FBD/LAD, this doesn't go through
    // ImportFromDocuments (it rejects AWL syntax outright, since it's the SCL-oriented .s7dcl
    // importer) - it reuses WriteStlBlock's GenerateBlocksFromSource route,
    // which creates a new block when none by that name exists yet rather than requiring one to
    // already be there. targetGroup is resolved from groupPath here (root maps to no group -
    // omitting the group argument to GenerateBlocksFromSource places new blocks at the Program
    // blocks root, matching the GUI's own default).
    public ImportResult CreateStlBlock(string plcName, string groupPath, string blockName, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        var existing = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
        if (existing != null)
        {
            return new ImportResult(false, new[] { $"A block named '{blockName}' already exists in PLC '{plcName}' (block names are unique per-PLC, not per-group). Pick a different name." });
        }

        PlcBlockUserGroup? targetGroup = null;
        if (!string.IsNullOrEmpty(groupPath))
        {
            targetGroup = FindGroupByPath(software.BlockGroup.Groups, groupPath);
            if (targetGroup == null)
            {
                return new ImportResult(false, new[] { $"Group '{groupPath}' not found in PLC '{plcName}'. Use create_plc_group first, or pass an empty groupPath for the root." });
            }
        }

        return WriteStlBlock(software, blockName, documents, targetGroup);
    }

    // checkExisting: false when the caller already knows the name is free (write_source_tree
    // lists the blocks once) - the lookup walks the whole block tree, per created block.
    public ImportResult CreateBlock(string plcName, string groupPath, string blockName, IReadOnlyList<BlockDocument> documents, bool checkExisting = true)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        if (checkExisting && FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName) != null)
        {
            return new ImportResult(false, new[] { $"A block named '{blockName}' already exists in PLC '{plcName}' (block names are unique per-PLC, not per-group). Pick a different name." });
        }

        var resolved = ResolveGroup(software, groupPath);
        if (resolved == null)
        {
            return new ImportResult(false, new[] { $"Group '{groupPath}' not found in PLC '{plcName}'. Use create_group first, or pass an empty groupPath for the root." });
        }

        if (IsFailsafeSource(documents)) return Imported(plcName, blockName, CreateFailsafeBlock(software, resolved.Value.Blocks, blockName, documents));
        if (RefusedAfterFailedImport() is { } refused) return refused;
        return Imported(plcName, blockName, ImportBlockDocuments(resolved.Value.Blocks, blockName, documents, ImportDocumentOptions.None));
    }

    // Creating a brand-new GRAPH block from nothing isn't possible through Openness:
    // PlcBlockComposition.CreateFB(..., ProgrammingLanguage.GRAPH) is rejected outright regardless
    // of language ("The action \"Create block\" only supports the programming language
    // 'ProDiag'" - not GRAPH-specific, the same call fails for LAD too, so this method is
    // evidently restricted to ProDiag only in this Openness version), and GRAPH has no
    // ImportFromDocuments/.s7dcl route at all (see ReadGraphBlock's doc comment). The only working
    // route: clone an existing GRAPH block via the project's
    // MasterCopy mechanism (the same "copy to library, paste from library" indirection the TIA
    // Portal GUI itself uses for cross-PLC/cross-project block copies - MasterCopyComposition.
    // Create(IMasterCopySource) then PlcBlockComposition.CreateFrom(MasterCopy)), then reshape
    // the resulting real GRAPH block through the existing WriteGraphBlock/ILToXml pipeline to
    // the caller's desired step/transition layout. The template's own step/transition count is
    // irrelevant - reshaping happens unconditionally - so any existing GRAPH block in the PLC
    // works as a template, including ones with a completely different shape.
    public ImportResult CreateGraphBlock(string plcName, string groupPath, string blockName, string templateBlockName, string ilContent)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        var existing = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
        if (existing != null)
        {
            return new ImportResult(false, new[] { $"A block named '{blockName}' already exists in PLC '{plcName}' (block names are unique per-PLC, not per-group). Pick a different name." });
        }

        var resolved = ResolveGroup(software, groupPath);
        if (resolved == null)
        {
            return new ImportResult(false, new[] { $"Group '{groupPath}' not found in PLC '{plcName}'. Use create_plc_group first, or pass an empty groupPath for the root." });
        }

        var templateFound = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, templateBlockName);
        if (templateFound == null)
        {
            return new ImportResult(false, new[] { $"Template block '{templateBlockName}' not found in PLC '{plcName}'. Pass the name of an existing GRAPH block - its step/transition layout doesn't matter, it will be reshaped to match ilContent." });
        }

        var (templateBlock, _) = templateFound.Value;
        if (templateBlock.ProgrammingLanguage != ProgrammingLanguage.GRAPH)
        {
            return new ImportResult(false, new[] { $"Template block '{templateBlockName}' is {templateBlock.ProgrammingLanguage}, not GRAPH. Pass the name of an existing GRAPH block to use as the structural template." });
        }

        var masterCopyFolder = _project!.ProjectLibrary.MasterCopyFolder;

        // Clean up a same-named leftover from a previous run that failed after this point but
        // before its own cleanup ran.
        var leftover = masterCopyFolder.MasterCopies.Find(templateBlock.Name);
        if (leftover != null)
        {
            try { leftover.Delete(); } catch { /* best effort */ }
        }

        MasterCopy masterCopy;
        try
        {
            masterCopy = masterCopyFolder.MasterCopies.Create((IMasterCopySource)templateBlock);
        }
        catch (Exception ex)
        {
            return new ImportResult(false, new[] { $"Could not create a master copy from template block '{templateBlockName}': {ex.Message}" });
        }

        PlcBlock newBlock;
        try
        {
            newBlock = resolved.Value.Blocks.CreateFrom(masterCopy);
        }
        catch (Exception ex)
        {
            try { masterCopy.Delete(); } catch { /* best effort */ }
            return new ImportResult(false, new[] { $"Could not create block from master copy: {ex.Message}" });
        }

        try
        {
            newBlock.Name = blockName;
        }
        catch (Exception ex)
        {
            try { masterCopy.Delete(); } catch { /* best effort */ }
            try { newBlock.Delete(); } catch { /* best effort */ }
            return new ImportResult(false, new[] { $"Block was created but could not be renamed to '{blockName}': {ex.Message}. The partial clone was removed - retry with a different name." });
        }

        try { masterCopy.Delete(); } catch { /* best effort - leftover clutter in the library isn't worth failing the whole operation over */ }

        var messages = new List<string> { $"Created '{blockName}' as a structural clone of '{templateBlockName}'." };

        // Compile so the block is consistent - WriteGraphBlock (like ReadGraphBlock) requires a
        // consistent/compiled block, the same requirement any existing GRAPH block hits.
        try
        {
            var compileResult = software.GetService<ICompilable>().Compile();
            messages.Add($"Compiled: {compileResult.State}, {compileResult.ErrorCount} error(s), {compileResult.WarningCount} warning(s).");
        }
        catch (Exception ex)
        {
            messages.Add($"(Clone created but compile failed to run: {ex.Message})");
        }

        if (!newBlock.IsConsistent)
        {
            messages.Add($"'{blockName}' is not consistent after cloning/compiling, so reshaping to ilContent was skipped. It currently exists as an exact copy of '{templateBlockName}' under its own name - resolve the compile error (see compile), then write its '.graph.il' file again (write_source_tree) to reshape it.");
            return new ImportResult(true, messages);
        }

        var reshapeResult = WriteGraphBlock(software, newBlock, resolved.Value.Blocks, new[] { new BlockDocument($"{blockName}.graph.il", ilContent) });
        messages.Add(reshapeResult.Success
            ? "Reshaped to the requested layout."
            : $"Reshape FAILED - '{blockName}' exists as an exact structural copy of '{templateBlockName}', not yet reshaped. Fix its '.graph.il' file and write it again (write_source_tree) to retry.");
        messages.AddRange(reshapeResult.Messages);

        return new ImportResult(reshapeResult.Success, messages);
    }

    // A block or UDT name may hold characters a file name can't (e.g. '/'), but Openness's
    // ExportAsDocuments/ImportFromDocuments take it as the file name - same replacement as the
    // source tree's file names. The name inside the .s7dcl stays the real one.
    private static string FileStem(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private ImportResult ImportBlockDocuments(PlcBlockComposition target, string blockName, IReadOnlyList<BlockDocument> documents, ImportDocumentOptions options)
    {
        var resFile = documents.FirstOrDefault(d => d.FileName.EndsWith(".s7res", StringComparison.OrdinalIgnoreCase));
        if (resFile != null)
        {
            var dupes = ResourceFileGuard.FindDuplicateIds(resFile.Content);
            if (dupes.Count > 0)
            {
                return new ImportResult(false, new[]
                {
                    $"Refusing to import: the .s7res resource file has {dupes.Count} duplicate multilingual-text ID(s) ({string.Join(", ", dupes)}). " +
                    "This is a known TIA Portal export defect (see Phase 0 findings) where different comment/title texts collide onto the same generated ID. " +
                    "read_source_tree repairs duplicated network titles/comments from the block's XML export, so re-read the block and retry. " +
                    "If it still has duplicates, edit this block manually in the TIA Portal GUI - guessing which entry belongs to which reference could attach the wrong text.",
                });
            }
        }

        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "import", Guid.NewGuid().ToString("N")));
        dir.Create();
        try
        {
            foreach (var doc in documents)
            {
                File.WriteAllText(Path.Combine(dir.FullName, FileStem(doc.FileName)), doc.Content);
            }

            var result = target.ImportFromDocuments(dir, FileStem(blockName), options);
            var messages = result.Messages.Select(m => m.Message).ToArray();
            return new ImportResult(result.State != DocumentResultState.Failure, messages);
        }
        catch (Exception ex)
        {
            return new ImportResult(false, new[] { PortalStopped() ?? ex.Message });
        }
        finally
        {
            try { dir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    public ImportResult WriteUdt(string plcName, string typeName, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindTypeByName(software.TypeGroup.Types, software.TypeGroup.Groups, typeName);
        if (found == null)
        {
            return new ImportResult(false, new[] { $"UDT '{typeName}' not found in PLC '{plcName}'. Only an existing UDT can be overwritten; add a new file to the source tree to create one." });
        }

        var (_, owner) = found.Value;
        return ImportTypeDocuments(owner, typeName, documents, ImportDocumentOptions.Override);
    }

    public ImportResult CreateUdt(string plcName, string groupPath, string typeName, IReadOnlyList<BlockDocument> documents)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        var existing = FindTypeByName(software.TypeGroup.Types, software.TypeGroup.Groups, typeName);
        if (existing != null)
        {
            return new ImportResult(false, new[] { $"A UDT named '{typeName}' already exists in PLC '{plcName}' (type names are unique per-PLC, not per-group). Pick a different name." });
        }

        var resolved = ResolveTypeGroup(software, groupPath);
        if (resolved == null)
        {
            return new ImportResult(false, new[] { $"Type group '{groupPath}' not found in PLC '{plcName}'. Use create_plc_udt_group first, or pass an empty groupPath for the root." });
        }

        return ImportTypeDocuments(resolved.Value.Types, typeName, documents, ImportDocumentOptions.None);
    }

    public SimpleResult DeleteUdt(string plcName, string typeName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindTypeByName(software.TypeGroup.Types, software.TypeGroup.Groups, typeName);
        if (found == null)
        {
            return new SimpleResult(false, $"UDT '{typeName}' not found in PLC '{plcName}'.");
        }

        var (type, _) = found.Value;
        try
        {
            type.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult RenameUdt(string plcName, string typeName, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindTypeByName(software.TypeGroup.Types, software.TypeGroup.Groups, typeName);
        if (found == null)
        {
            return new SimpleResult(false, $"UDT '{typeName}' not found in PLC '{plcName}'.");
        }

        var existing = FindTypeByName(software.TypeGroup.Types, software.TypeGroup.Groups, newName);
        if (existing != null)
        {
            return new SimpleResult(false, $"A UDT named '{newName}' already exists in PLC '{plcName}' (type names are unique per-PLC, not per-group).");
        }

        var (type, _) = found.Value;
        try
        {
            type.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    private ImportResult ImportTypeDocuments(PlcTypeComposition target, string typeName, IReadOnlyList<BlockDocument> documents, ImportDocumentOptions options)
    {
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "import-udt", Guid.NewGuid().ToString("N")));
        dir.Create();
        try
        {
            foreach (var doc in documents)
            {
                File.WriteAllText(Path.Combine(dir.FullName, FileStem(doc.FileName)), doc.Content);
            }

            var result = target.ImportFromDocuments(dir, FileStem(typeName), options);
            // TIA Portal adds "succeeded with comments ignored if any" to every UDT import, also when
            // there are no comments or they all came in through S7_MLC/.s7res - it is about '//' comments.
            var messages = result.Messages
                .Select(m => m.Message.Contains("comments ignored")
                    ? m.Message + " (TIA Portal's standard message: only '//' comments in the source are dropped; S7_MLC comments from the .s7res are imported)"
                    : m.Message)
                .ToArray();
            return new ImportResult(result.State != DocumentResultState.Failure, messages);
        }
        catch (Exception ex)
        {
            return new ImportResult(false, new[] { ex.Message });
        }
        finally
        {
            try { dir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    public SimpleResult CreateInstanceDb(string plcName, string groupPath, string dbName, string instanceOfFbName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        var existing = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, dbName);
        if (existing != null)
        {
            return new SimpleResult(false, $"A block named '{dbName}' already exists in PLC '{plcName}' (block names are unique per-PLC, not per-group).");
        }

        var resolved = ResolveGroup(software, groupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'. Use create_plc_group first, or pass an empty groupPath for the root.");
        }

        try
        {
            // isAutoNumbered:true with number:0 is unreliable - Openness takes 0 literally as a
            // preferred/starting number whenever it happens to be free (the very first instance-DB
            // created after a fresh connect got DB number 0, an invalid S7 block number, while
            // later calls landed on legitimate free numbers once 0 was taken). Seeding with 1 -
            // the lowest valid DB number - instead of 0 keeps auto-numbering from ever proposing
            // an invalid number.
            resolved.Value.Blocks.CreateInstanceDB(dbName, isAutoNumbered: true, number: 1, instanceOfName: instanceOfFbName);
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult CreateBlockGroup(string plcName, string parentGroupPath, string groupName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var resolved = ResolveGroup(software, parentGroupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Parent group '{parentGroupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult DeleteBlockGroup(string plcName, string groupPath)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindGroupByPath(software.BlockGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult RenamePlcGroup(string plcName, string groupPath, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindGroupByPath(software.BlockGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    // Deletes a single block (any language, including GRAPH and instance-DBs) without touching
    // its containing group or siblings - the escape hatch a block beyond repair needs (e.g. a
    // GRAPH block WriteGraphBlock refuses to touch because it's stuck inconsistent - its own
    // Export() call has the same consistency requirement as ReadGraphBlock's, so there's no way
    // to make the write path tolerate that starting point; delete-and-recreate via
    // CreateGraphBlock is the only recovery). Also covers renaming, which Openness has no direct
    // API for either. An instance-DB still bound to an FB/FC must be deleted before the FB/FC
    // itself - TIA Portal refuses block.Delete() on a type block with a live instance; that
    // ordering is surfaced via TIA's own exception message rather than resolved here.
    public SimpleResult DeleteBlock(string plcName, string blockName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
        if (found == null)
        {
            return new SimpleResult(false, $"Block '{blockName}' not found in PLC '{plcName}'.");
        }

        var (block, _) = found.Value;
        try
        {
            block.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    // A plain .Name assignment is safe even on an existing, compiled block with real dependents -
    // a bound instance-DB and a second block calling it. Renaming the FB (or, separately,
    // renaming the instance-DB) leaves both dependents temporarily INCONSISTENT, exactly like any
    // other block edit; a normal compile afterward resolves cleanly, and the caller's call
    // statement text follows the rename automatically. This means TIA resolves block/DB
    // references by internal object identity, not by name text, so a rename is safe project-wide
    // - unlike delete, which TIA refuses outright when a live dependent exists (see DeleteBlock
    // above), rename has no such guard needed because nothing breaks.
    public SimpleResult RenamePlcBlock(string plcName, string blockName, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var found = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, blockName);
        if (found == null)
        {
            return new SimpleResult(false, $"Block '{blockName}' not found in PLC '{plcName}'.");
        }

        var existing = FindBlockByName(software.BlockGroup.Blocks, software.BlockGroup.Groups, newName);
        if (existing != null)
        {
            return new SimpleResult(false, $"A block named '{newName}' already exists in PLC '{plcName}' (block names are unique per-PLC, not per-group).");
        }

        var (block, _) = found.Value;
        try
        {
            block.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    // Whether a group exists: write_source_tree creates only the part of a group path that doesn't.
    public bool BlockGroupExists(string plcName, string groupPath)
    {
        EnsureConnected();
        return ResolveGroup(GetSoftware(plcName), groupPath) != null;
    }

    private static (PlcBlockComposition Blocks, PlcBlockUserGroupComposition Groups)? ResolveGroup(PlcSoftware software, string groupPath)
    {
        if (string.IsNullOrEmpty(groupPath))
        {
            return (software.BlockGroup.Blocks, software.BlockGroup.Groups);
        }

        var group = FindGroupByPath(software.BlockGroup.Groups, groupPath);
        if (group == null) return null;
        return (group.Blocks, group.Groups);
    }

    // A group by its '/'-joined path. A group name may contain '/' itself ('Valve fwd / rev'), so each
    // level tries the longest name the path starts with first, and a shorter one when the rest of
    // the path isn't found below it.
    private static TGroup? FindByPath<TGroup>(string path, Func<string, TGroup?> find, Func<TGroup, Func<string, TGroup?>> findBelow) where TGroup : class
    {
        for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
        {
            var group = find(path.Substring(0, end));
            if (group == null) continue;
            if (end == path.Length) return group;
            var below = FindByPath(path.Substring(end + 1), findBelow(group), findBelow);
            if (below != null) return below;
        }
        return null;
    }

    private static PlcBlockUserGroup? FindGroupByPath(PlcBlockUserGroupComposition rootGroups, string path) =>
        FindByPath<PlcBlockUserGroup>(path, rootGroups.Find, g => g.Groups.Find);

    public bool TypeGroupExists(string plcName, string groupPath)
    {
        EnsureConnected();
        return ResolveTypeGroup(GetSoftware(plcName), groupPath) != null;
    }

    private static (PlcTypeComposition Types, PlcTypeUserGroupComposition Groups)? ResolveTypeGroup(PlcSoftware software, string groupPath)
    {
        if (string.IsNullOrEmpty(groupPath))
        {
            return (software.TypeGroup.Types, software.TypeGroup.Groups);
        }

        var group = FindTypeGroupByPath(software.TypeGroup.Groups, groupPath);
        if (group == null) return null;
        return (group.Types, group.Groups);
    }

    private static PlcTypeUserGroup? FindTypeGroupByPath(PlcTypeUserGroupComposition rootGroups, string path) =>
        FindByPath<PlcTypeUserGroup>(path, rootGroups.Find, g => g.Groups.Find);

    public SimpleResult CreateTypeGroup(string plcName, string parentGroupPath, string groupName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var resolved = ResolveTypeGroup(software, parentGroupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Parent group '{parentGroupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult DeleteTypeGroup(string plcName, string groupPath)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindTypeGroupByPath(software.TypeGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult RenameTypeGroup(string plcName, string groupPath, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindTypeGroupByPath(software.TypeGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    public IReadOnlyList<TagTableSummary> ListTagTables(string plcName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var result = new List<TagTableSummary>();
        WalkTagTables(plcName, software.TagTableGroup.TagTables, software.TagTableGroup.Groups, "", result);
        return result;
    }

    // objects, when given, receives each listed table's object at the same index as its summary.
    private void WalkTagTables(string plcName, PlcTagTableComposition tables, PlcTagTableUserGroupComposition groups, string groupPath, List<TagTableSummary> result, List<PlcTagTable>? objects = null)
    {
        foreach (PlcTagTable table in tables)
        {
            result.Add(new TagTableSummary(plcName, groupPath, table.Name));
            objects?.Add(table);
        }

        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            WalkTagTables(plcName, group.TagTables, group.Groups, childPath, result, objects);
        }
    }

    // All tag table group paths, including empty groups that ListTagTables can't reveal.
    public IReadOnlyList<string> ListTagTableGroups(string plcName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var result = new List<string>();
        WalkTagTableGroups(software.TagTableGroup.Groups, "", result);
        return result;
    }

    private static void WalkTagTableGroups(PlcTagTableUserGroupComposition groups, string groupPath, List<string> result)
    {
        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            result.Add(childPath);
            WalkTagTableGroups(group.Groups, childPath, result);
        }
    }

    // Bulk ListTagTables + ReadTagTable for read_source_tree - see ReadAllBlocks.
    // Each table as '<name>.csv' (see TagTableCsv) and/or '<name>.xml' - see ReadAllBlocks.
    public IReadOnlyList<(TagTableSummary Table, ExportResult Result)> ReadAllTagTables(string plcName, Func<string, string, IReadOnlyCollection<string>?>? formats = null, ExportingItem? exporting = null)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var summaries = new List<TagTableSummary>();
        var objects = new List<PlcTagTable>();
        WalkTagTables(plcName, software.TagTableGroup.TagTables, software.TagTableGroup.Groups, "", summaries, objects);
        return Selected(summaries, objects, formats, s => (s.GroupPath, s.Name), exporting)
            .Select(x => (x.Summary, ReadSafely(() => ReadInFormats(x.Object.Name, x.Formats,
                capture => new ExportResult(true, new[] { new BlockDocument(x.Object.Name + SourceFormat.Extension(SourceFormat.Csv), TagTableCsv.Format(ReadTags(x.Object, capture))) }, null),
                f => x.Object.Export(f, ExportOptions.WithDefaults))))).ToList();
    }

    // Reads the tags from one XML Export() of the table: reading them property by property costs
    // a round trip to TIA Portal per property (~5 ms per tag, against ~1 ms per tag this way).
    // Falls back to the object model if the export or parse fails.
    private static TagInfo[] ReadTags(PlcTagTable table, RawXmlCapture? capture)
    {
        try { return ReadTagsFromXml(table, capture); }
        catch
        {
            return table.Tags
                .Select(t => new TagInfo(t.Name, t.DataTypeName, t.LogicalAddress, ExtractText(t.Comment),
                    t.ExternalAccessible, t.ExternalVisible, t.ExternalWritable))
                .ToArray();
        }
    }

    private static TagInfo[] ReadTagsFromXml(PlcTagTable table, RawXmlCapture? capture)
    {
        var outDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "tagtable", Guid.NewGuid().ToString("N")));
        outDir.Create();
        try
        {
            var xmlFile = new FileInfo(Path.Combine(outDir.FullName, "tagtable.xml"));
            table.Export(xmlFile, ExportOptions.WithDefaults);
            capture?.Take(xmlFile);

            // The XML lists comment languages in a different order than the object model's
            // Comment.Items, which ExtractText (and so every earlier export) follows. Take that
            // order from one tag - the languages are the project's, the same for every tag.
            var cultureOrder = table.Tags.FirstOrDefault()?.Comment?.Items
                .Select(i => i.Language.Culture.Name).ToList() ?? new List<string>();
            int CultureRank(string? culture)
            {
                var rank = culture == null ? -1 : cultureOrder.IndexOf(culture);
                return rank < 0 ? int.MaxValue : rank;
            }

            return XDocument.Load(xmlFile.FullName).Descendants("SW.Tags.PlcTag").Select(tag =>
            {
                var attributes = tag.Element("AttributeList") ?? throw new FormatException("PlcTag without AttributeList.");
                string Required(string name) => (string?)attributes.Element(name) ?? throw new FormatException($"PlcTag without {name}.");
                // Same rule as ExtractText: every non-empty language, in item order, joined with " | ".
                var comment = string.Join(" | ", tag.Elements("ObjectList").Elements("MultilingualText")
                    .Where(t => (string?)t.Attribute("CompositionName") == "Comment")
                    .Descendants("MultilingualTextItem")
                    .Select(i => i.Element("AttributeList"))
                    .OrderBy(a => CultureRank((string?)a?.Element("Culture")))
                    .Select(a => (string?)a?.Element("Text"))
                    .Where(t => !string.IsNullOrEmpty(t)));
                return new TagInfo(Required("Name"), Required("DataTypeName"), Required("LogicalAddress"),
                    comment.Length == 0 ? null : comment,
                    bool.Parse(Required("ExternalAccessible")), bool.Parse(Required("ExternalVisible")), bool.Parse(Required("ExternalWritable")));
            }).ToArray();
        }
        finally
        {
            try { outDir.Delete(true); } catch { /* best effort cleanup */ }
        }
    }

    // dryRun: change nothing, only report per tag what would be Created/Updated/Deleted.
    public WriteTagsResult WriteTagTable(string plcName, string tableName, IReadOnlyList<TagSpec> tags, bool deleteMissing = false, bool dryRun = false)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var table = FindTagTableByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, tableName);
        if (table == null)
        {
            return new WriteTagsResult(false, new[] { $"Tag table '{tableName}' not found in PLC '{plcName}'." });
        }

        // Validate the whole input before touching the table, so a bad spec (especially with
        // deleteMissing) can't leave it half-written.
        var errors = new List<string>();
        foreach (var dup in tags.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            errors.Add($"FAILED: tag name '{dup.Key}' appears {dup.Count()} times in the input.");
        }
        foreach (var spec in tags.Where(t => t.ExternalAccessible == false && (t.ExternalVisible == true || t.ExternalWritable == true)))
        {
            errors.Add($"FAILED '{spec.Name}': ExternalVisible/ExternalWritable require ExternalAccessible=True.");
        }
        if (errors.Count > 0)
        {
            errors.Add("Nothing was written.");
            return new WriteTagsResult(false, errors);
        }

        // Indexed once: looking each tag up by walking table.Tags costs a round trip to TIA per tag
        // walked, which made writing a table quadratic (~0.2 s per tag at a few hundred tags).
        var byName = IndexByName(table.Tags.OfType<PlcTag>(), t => t.Name);
        if (dryRun) return DryRunTags(tags.Select(t => t.Name), byName.Keys, deleteMissing);
        var messages = new List<string>();
        foreach (var spec in tags)
        {
            try
            {
                byName.TryGetValue(spec.Name, out var existing);
                var tag = existing;
                if (tag != null)
                {
                    tag.DataTypeName = spec.DataType;
                    if (spec.LogicalAddress != null) tag.LogicalAddress = spec.LogicalAddress;
                }
                else
                {
                    tag = table.Tags.Create(spec.Name, spec.DataType, spec.LogicalAddress ?? "");
                    byName[tag.Name] = tag;
                }
                // A working copy's CSV is the whole table: an empty cell there clears the comment.
                var comment = spec.Comment ?? (deleteMissing ? "" : null);
                if (comment != null) SetComment(tag.Comment, comment);
                SetExternalFlags(tag, spec);
                messages.Add(existing != null ? $"Updated '{spec.Name}'." : $"Created '{spec.Name}'.");
            }
            catch (Exception ex)
            {
                messages.Add($"FAILED '{spec.Name}': {ex.Message}");
            }
        }

        if (deleteMissing)
        {
            var keep = new HashSet<string>(tags.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var tag in table.Tags.OfType<PlcTag>().Where(t => !keep.Contains(t.Name)).ToArray())
            {
                var name = tag.Name;
                try
                {
                    tag.Delete();
                    messages.Add($"Deleted '{name}'.");
                }
                catch (Exception ex)
                {
                    messages.Add($"FAILED '{name}': delete failed: {ex.Message}");
                }
            }
        }

        var success = messages.All(m => !m.StartsWith("FAILED"));
        return new WriteTagsResult(success, messages);
    }

    // What writing a tag table would do, in the messages a real write gives.
    private static WriteTagsResult DryRunTags(IEnumerable<string> names, IEnumerable<string> existing, bool deleteMissing)
    {
        var existingSet = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var keep = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var messages = keep.Select(n => existingSet.Contains(n) ? $"Updated '{n}'." : $"Created '{n}'.").ToList();
        if (deleteMissing) messages.AddRange(existingSet.Where(n => !keep.Contains(n)).Select(n => $"Deleted '{n}'."));
        return new WriteTagsResult(true, messages);
    }

    // Renames the tag object in place (same as renaming in the GUI), so blocks keep their
    // reference to it - unlike a renamed row in a tag table CSV, which makes a new tag.
    public SimpleResult RenameTag(string plcName, string tagName, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var tag = FindTagByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, tagName);
        if (tag == null)
        {
            return new SimpleResult(false, $"Tag '{tagName}' not found in any tag table of PLC '{plcName}'.");
        }

        var existing = FindTagByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, newName);
        if (existing != null && !string.Equals(tagName, newName, StringComparison.OrdinalIgnoreCase))
        {
            return new SimpleResult(false, $"A tag named '{newName}' already exists in PLC '{plcName}' (tag names are unique per-PLC).");
        }

        try
        {
            tag.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    private static PlcTag? FindTagByName(PlcTagTableComposition tables, PlcTagTableUserGroupComposition groups, string name)
    {
        foreach (PlcTagTable table in tables)
        {
            var tag = table.Tags.Find(name);
            if (tag != null) return tag;
        }

        foreach (var group in groups)
        {
            var found = FindTagByName(group.TagTables, group.Groups, name);
            if (found != null) return found;
        }

        return null;
    }

    // Case-insensitive name index for the write loops; reads each item's Name once.
    private static Dictionary<string, T> IndexByName<T>(IEnumerable<T> items, Func<T, string> name)
    {
        var index = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items) index[name(item)] = item;
        return index;
    }

    // Visible/Writable depend on Accessible: enable Accessible before them, disable it after them.
    private static void SetExternalFlags(PlcTag tag, TagSpec spec)
    {
        if (spec.ExternalAccessible == true && !tag.ExternalAccessible) tag.ExternalAccessible = true;
        if (spec.ExternalVisible is bool visible && tag.ExternalVisible != visible) tag.ExternalVisible = visible;
        if (spec.ExternalWritable is bool writable && tag.ExternalWritable != writable) tag.ExternalWritable = writable;
        if (spec.ExternalAccessible == false && tag.ExternalAccessible) tag.ExternalAccessible = false;
    }

    private static string? ExtractText(MultilingualText? text)
    {
        if (text == null) return null;
        var items = text.Items.Cast<MultilingualTextItem>().Where(i => !string.IsNullOrEmpty(i.Text)).ToArray();
        if (items.Length == 0) return null;
        return string.Join(" | ", items.Select(i => i.Text));
    }

    // Tag comments are plain text (unlike Unified alarm texts, see SetText) and are written into
    // the project's editing language only. ExtractText joins every non-empty language with " | ",
    // so a value read back unchanged (e.g. a read -> write or read_source_tree round trip) is skipped
    // rather than collapsing all languages into the editing-language item.
    private void SetComment(MultilingualText? text, string value)
    {
        if (text == null) return;
        if (value == (ExtractText(text) ?? "")) return;
        var item = text.Items.Find(_project!.LanguageSettings.EditingLanguage);
        if (item != null) item.Text = value;
    }

    private static PlcTagTable? FindTagTableByName(PlcTagTableComposition tables, PlcTagTableUserGroupComposition groups, string name)
    {
        var direct = tables.OfType<PlcTagTable>().FirstOrDefault(t => t.Name == name);
        if (direct != null) return direct;

        foreach (var group in groups)
        {
            var found = FindTagTableByName(group.TagTables, group.Groups, name);
            if (found != null) return found;
        }

        return null;
    }

    public SimpleResult CreateTagTable(string plcName, string groupPath, string tableName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);

        var existing = FindTagTableByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, tableName);
        if (existing != null)
        {
            return new SimpleResult(false, $"A tag table named '{tableName}' already exists in PLC '{plcName}' (tag table names are unique per-PLC, not per-group).");
        }

        var resolved = ResolveTagTableGroup(software, groupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'. Use create_plc_tag_table_group first, or pass an empty groupPath for the root.");
        }

        try
        {
            resolved.Value.TagTables.Create(tableName);
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult DeleteTagTable(string plcName, string tableName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var table = FindTagTableByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, tableName);
        if (table == null)
        {
            return new SimpleResult(false, $"Tag table '{tableName}' not found in PLC '{plcName}'.");
        }

        try
        {
            table.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult RenameTagTable(string plcName, string tableName, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var table = FindTagTableByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, tableName);
        if (table == null)
        {
            return new SimpleResult(false, $"Tag table '{tableName}' not found in PLC '{plcName}'.");
        }

        var existing = FindTagTableByName(software.TagTableGroup.TagTables, software.TagTableGroup.Groups, newName);
        if (existing != null)
        {
            return new SimpleResult(false, $"A tag table named '{newName}' already exists in PLC '{plcName}' (tag table names are unique per-PLC, not per-group).");
        }

        try
        {
            table.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public bool TagTableGroupExists(string plcName, string groupPath)
    {
        EnsureConnected();
        return ResolveTagTableGroup(GetSoftware(plcName), groupPath) != null;
    }

    private static (PlcTagTableComposition TagTables, PlcTagTableUserGroupComposition Groups)? ResolveTagTableGroup(PlcSoftware software, string groupPath)
    {
        if (string.IsNullOrEmpty(groupPath))
        {
            return (software.TagTableGroup.TagTables, software.TagTableGroup.Groups);
        }

        var group = FindTagTableGroupByPath(software.TagTableGroup.Groups, groupPath);
        if (group == null) return null;
        return (group.TagTables, group.Groups);
    }

    private static PlcTagTableUserGroup? FindTagTableGroupByPath(PlcTagTableUserGroupComposition rootGroups, string path) =>
        FindByPath<PlcTagTableUserGroup>(path, rootGroups.Find, g => g.Groups.Find);

    public SimpleResult CreateTagTableGroup(string plcName, string parentGroupPath, string groupName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var resolved = ResolveTagTableGroup(software, parentGroupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Parent group '{parentGroupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult DeleteTagTableGroup(string plcName, string groupPath)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindTagTableGroupByPath(software.TagTableGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    public SimpleResult RenameTagTableGroup(string plcName, string groupPath, string newName)
    {
        EnsureConnected();
        var software = GetSoftware(plcName);
        var group = FindTagTableGroupByPath(software.TagTableGroup.Groups, groupPath);
        if (group == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in PLC '{plcName}'.");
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

    // ---- WinCC Unified HMI tags and alarms ----
    // Mirrors the PLC tag-table methods above with Plc*->Hmi* type substitutions. One real
    // structural difference: PlcSoftware bundles root tag tables and root groups under one
    // "TagTableGroup" property; HmiSoftware exposes them as two
    // separate flat properties, "TagTables" and "TagTableGroups", directly on HmiSoftware itself.

    private HmiSoftware GetHmiSoftware(string hmiName)
    {
        if (!_hmiSoftwareByName.TryGetValue(hmiName, out var software))
        {
            var available = string.Join(", ", _hmiSoftwareByName.Keys);
            throw new InvalidOperationException(
                $"Unknown HMI '{hmiName}'. Known HMIs: [{available}]. " +
                "If an HMI device was renamed in the TIA Portal GUI since the last tia_connect, call tia_connect again - the HMI name index is only built at connect time.");
        }
        return software;
    }

    public IReadOnlyList<HmiTagTableSummary> ListHmiTagTables(string hmiName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var result = new List<HmiTagTableSummary>();
        WalkHmiTagTables(hmiName, software.TagTables, software.TagTableGroups, "", result);
        return result;
    }

    private void WalkHmiTagTables(string hmiName, HmiTagTableComposition tables, HmiTagTableGroupComposition groups, string groupPath, List<HmiTagTableSummary> result)
    {
        foreach (HmiTagTable table in tables)
        {
            result.Add(new HmiTagTableSummary(hmiName, groupPath, table.Name));
        }

        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            WalkHmiTagTables(hmiName, group.TagTables, group.Groups, childPath, result);
        }
    }

    // All HMI tag table group paths, including empty groups that ListHmiTagTables can't reveal.
    public IReadOnlyList<string> ListHmiTagTableGroups(string hmiName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var result = new List<string>();
        WalkHmiTagTableGroups(software.TagTableGroups, "", result);
        return result;
    }

    private static void WalkHmiTagTableGroups(HmiTagTableGroupComposition groups, string groupPath, List<string> result)
    {
        foreach (var group in groups)
        {
            var childPath = string.IsNullOrEmpty(groupPath) ? group.Name : $"{groupPath}/{group.Name}";
            result.Add(childPath);
            WalkHmiTagTableGroups(group.Groups, childPath, result);
        }
    }

    private static HmiTagTable? FindHmiTagTableByName(HmiTagTableComposition tables, HmiTagTableGroupComposition groups, string name)
    {
        var direct = tables.OfType<HmiTagTable>().FirstOrDefault(t => t.Name == name);
        if (direct != null) return direct;

        foreach (var group in groups)
        {
            var found = FindHmiTagTableByName(group.TagTables, group.Groups, name);
            if (found != null) return found;
        }

        return null;
    }

    // readLength: also read each String/WString tag's MaxLength - an extra Openness call per tag,
    // which makes reading a large table noticeably slower.
    public HmiTagTableResult ReadHmiTagTable(string hmiName, string tableName, bool readLength = false)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var table = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, tableName);
        if (table == null)
        {
            return new HmiTagTableResult(false, Array.Empty<HmiTagInfo>(), $"HMI tag table '{tableName}' not found in HMI '{hmiName}'.");
        }

        var tags = table.Tags
            .OfType<HmiTag>()
            .Select(t => new HmiTagInfo(t.Name, t.DataType, t.Address, t.Connection, t.PlcName, t.PlcTag, ExtractText(t.Comment), t.AcquisitionCycle,
                readLength && IsStringType(t.DataType) ? t.MaxLength : null))
            .ToArray();
        return new HmiTagTableResult(true, tags, null);
    }

    // "<Internal tag>": a connection name can't start with '<'.
    private static bool IsNoConnection(string? connection) =>
        connection is { Length: > 1 } c && c[0] == '<' && c[c.Length - 1] == '>';

    // String and WString are the HMI types with a length (HmiTag.MaxLength).
    private static bool IsStringType(string? dataType) =>
        string.Equals(dataType, "String", StringComparison.OrdinalIgnoreCase) || string.Equals(dataType, "WString", StringComparison.OrdinalIgnoreCase);

    // dryRun: as WriteTagTable.
    public WriteTagsResult WriteHmiTagTable(string hmiName, string tableName, IReadOnlyList<HmiTagSpec> tags, bool deleteMissing = false, bool dryRun = false)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var table = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, tableName);
        if (table == null)
        {
            return new WriteTagsResult(false, new[] { $"HMI tag table '{tableName}' not found in HMI '{hmiName}'." });
        }

        // Same up-front check as WriteTagTable: a bad spec must not leave the table half-written.
        var duplicates = tags.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToArray();
        if (duplicates.Length > 0)
        {
            var errors = duplicates.Select(d => $"FAILED: tag name '{d.Key}' appears {d.Count()} times in the input.").ToList();
            errors.Add("Nothing was written.");
            return new WriteTagsResult(false, errors);
        }

        // An internal tag reads back with TIA's placeholder for "no connection" ("<Internal tag>",
        // in the UI language) as its Connection: written back, that means no connection.
        tags = tags.Select(t => IsNoConnection(t.Connection) ? t with { Connection = null } : t).ToList();

        // A connection that doesn't exist otherwise fails every row bound to it, with TIA's
        // misleading "The controller tag ... was not found".
        var connections = software.Connections.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = tags.Where(t => !string.IsNullOrEmpty(t.Connection) && !connections.Contains(t.Connection!))
            .GroupBy(t => t.Connection!, StringComparer.OrdinalIgnoreCase).ToArray();
        if (unknown.Length > 0)
        {
            var available = connections.Count == 0 ? "it has none" : $"it has: {string.Join(", ", connections.OrderBy(c => c))}";
            var errors = unknown.Select(g => $"FAILED: connection '{g.Key}' ({g.Count()} tag(s)) does not exist in HMI '{hmiName}' - {available}.").ToList();
            errors.Add("Nothing was written.");
            return new WriteTagsResult(false, errors);
        }

        // Indexed once: looking each tag up by walking table.Tags costs a round trip to TIA per tag
        // walked, which made writing a table quadratic (~0.2 s per tag at a few hundred tags).
        var byName = IndexByName(table.Tags.OfType<HmiTag>(), t => t.Name);
        if (dryRun) return DryRunTags(tags.Select(t => t.Name), byName.Keys, deleteMissing);
        var messages = new List<string>();
        foreach (var spec in tags)
        {
            try
            {
                byName.TryGetValue(spec.Name, out var existing);
                // Bound either by this spec or already in the project - a row that only updates,
                // say, the comment of a bound tag carries no Connection/PlcTag of its own.
                bool isPlcBound = (!string.IsNullOrEmpty(spec.Connection) && !string.IsNullOrEmpty(spec.PlcTag))
                    || (existing != null && !string.IsNullOrEmpty(existing.PlcTag));
                // Checked before Create, so a bad row doesn't leave a new tag behind.
                if (spec.Length != null && !isPlcBound && !IsStringType(spec.DataType))
                    throw new InvalidOperationException($"Length only applies to String/WString tags, not to {spec.DataType}.");
                var tag = existing ?? table.Tags.Create(spec.Name);
                if (existing == null) byName[tag.Name] = tag;
                if (!isPlcBound && tag.DataType != spec.DataType)
                {
                    // No PLC binding (an internal tag) - nothing else can tell TIA what type this
                    // is, so DataType must be set explicitly here.
                    tag.DataType = spec.DataType;
                }
                if (spec.Address != null) tag.Address = spec.Address;
                if (spec.Connection != null) tag.Connection = spec.Connection;
                // PlcName is derived from Connection, not independently settable: HmiTag.PlcName
                // has no public setter, and even SetAttribute("PlcName", ...) throws
                // "'set_PlcName' is not supported by type HmiTag". Setting Connection (+ PlcTag)
                // alone is sufficient; TIA resolves and populates PlcName itself. spec.PlcName is
                // intentionally ignored here (kept on the record only so read/write share one shape).
                if (spec.PlcTag != null) tag.PlcTag = spec.PlcTag;
                // For a PLC-bound tag, DataType is intentionally left untouched above and NOT set
                // from spec.DataType: when a tag has a PLC tag binding, the GUI never sets Data
                // type itself, it is auto-derived by TIA from the bound PLC tag and shown
                // read-only. Explicitly calling set_DataType on a struct/UDT-typed bound tag is
                // what throws "Empty data type or HMI data type at tag <name>" - the actual root
                // cause of the long-standing "cannot create struct/UDT-typed HMI tags" limitation,
                // not a genuine Openness restriction on struct-typed HMI tags. spec.DataType is
                // still accepted/required by the tool schema for the bound case (kept so callers
                // don't need two shapes), but is ignored here.
                // A working copy's CSV is the whole table: an empty cell there clears the comment.
                var comment = spec.Comment ?? (deleteMissing ? "" : null);
                if (comment != null) SetComment(tag.Comment, comment);
                if (spec.Length != null && tag.MaxLength != spec.Length.Value)
                {
                    if (!IsStringType(tag.DataType))
                        throw new InvalidOperationException($"Length only applies to String/WString tags, not to {tag.DataType}.");
                    // TIA locks it to the PLC tag's length ("Set is not allowed for disabled fields").
                    if (isPlcBound)
                        throw new InvalidOperationException($"The Length of a PLC-bound tag follows its PLC tag ({tag.MaxLength}); change the PLC tag's string length instead.");
                    tag.MaxLength = spec.Length.Value;
                }
                if (spec.AcquisitionCycle != null && tag.AcquisitionCycle != spec.AcquisitionCycle)
                {
                    // TIA locks the cycle of internal tags (always T1s) and rejects the set with
                    // an opaque "Set is not allowed for disabled fields".
                    if (!isPlcBound)
                        throw new InvalidOperationException($"AcquisitionCycle can only be changed on PLC-bound tags; internal tags are fixed at '{tag.AcquisitionCycle}'.");
                    tag.AcquisitionCycle = spec.AcquisitionCycle;
                }
                messages.Add(existing != null ? $"Updated '{spec.Name}'." : $"Created '{spec.Name}'.");
            }
            catch (Exception ex)
            {
                messages.Add($"FAILED '{spec.Name}': {ex.Message}");
            }
        }

        if (deleteMissing)
        {
            var keep = new HashSet<string>(tags.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var tag in table.Tags.OfType<HmiTag>().Where(t => !keep.Contains(t.Name)).ToArray())
            {
                var name = tag.Name;
                try
                {
                    tag.Delete();
                    messages.Add($"Deleted '{name}'.");
                }
                catch (Exception ex)
                {
                    messages.Add($"FAILED '{name}': delete failed: {ex.Message}");
                }
            }
        }

        var success = messages.All(m => !m.StartsWith("FAILED"));
        return new WriteTagsResult(success, messages);
    }

    // Renames the tag object in place, mirroring RenameTag on the PLC side.
    public SimpleResult RenameHmiTag(string hmiName, string tagName, string newName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var tag = software.Tags.Find(tagName);
        if (tag == null)
        {
            return new SimpleResult(false, $"HMI tag '{tagName}' not found in HMI '{hmiName}'.");
        }

        if (software.Tags.Find(newName) != null && !string.Equals(tagName, newName, StringComparison.OrdinalIgnoreCase))
        {
            return new SimpleResult(false, $"An HMI tag named '{newName}' already exists in HMI '{hmiName}' (tag names are unique per-HMI).");
        }

        try
        {
            tag.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult CreateHmiTagTable(string hmiName, string groupPath, string tableName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);

        var existing = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, tableName);
        if (existing != null)
        {
            return new SimpleResult(false, $"An HMI tag table named '{tableName}' already exists in HMI '{hmiName}' (tag table names are unique per-HMI, not per-group).");
        }

        var resolved = ResolveHmiTagTableGroup(software, groupPath);
        if (resolved == null)
        {
            return new SimpleResult(false, $"Group '{groupPath}' not found in HMI '{hmiName}'. Use create_hmi_tag_table_group first, or pass an empty groupPath for the root.");
        }

        try
        {
            // TIA can silently create the table as '<name>_1' when the name is still reserved
            // (seen after deleting a table of that name), so the caller's follow-up lookup by
            // name would miss it. Renaming it back is accepted.
            var table = resolved.Value.TagTables.Create(tableName);
            if (table.Name != tableName) table.Name = tableName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult DeleteHmiTagTable(string hmiName, string tableName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var table = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, tableName);
        if (table == null)
        {
            return new SimpleResult(false, $"HMI tag table '{tableName}' not found in HMI '{hmiName}'.");
        }

        try
        {
            table.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult RenameHmiTagTable(string hmiName, string tableName, string newName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var table = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, tableName);
        if (table == null)
        {
            return new SimpleResult(false, $"HMI tag table '{tableName}' not found in HMI '{hmiName}'.");
        }

        var existing = FindHmiTagTableByName(software.TagTables, software.TagTableGroups, newName);
        if (existing != null)
        {
            return new SimpleResult(false, $"An HMI tag table named '{newName}' already exists in HMI '{hmiName}' (tag table names are unique per-HMI, not per-group).");
        }

        try
        {
            table.Name = newName;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public bool HmiTagTableGroupExists(string hmiName, string groupPath)
    {
        EnsureConnected();
        return ResolveHmiTagTableGroup(GetHmiSoftware(hmiName), groupPath) != null;
    }

    private static (HmiTagTableComposition TagTables, HmiTagTableGroupComposition Groups)? ResolveHmiTagTableGroup(HmiSoftware software, string groupPath)
    {
        if (string.IsNullOrEmpty(groupPath))
        {
            return (software.TagTables, software.TagTableGroups);
        }

        var group = FindHmiTagTableGroupByPath(software.TagTableGroups, groupPath);
        if (group == null) return null;
        return (group.TagTables, group.Groups);
    }

    private static HmiTagTableGroup? FindHmiTagTableGroupByPath(HmiTagTableGroupComposition rootGroups, string path) =>
        FindByPath<HmiTagTableGroup>(path, rootGroups.Find, g => g.Groups.Find);

    public SimpleResult CreateHmiTagTableGroup(string hmiName, string parentGroupPath, string groupName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var resolved = ResolveHmiTagTableGroup(software, parentGroupPath);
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

    public SimpleResult DeleteHmiTagTableGroup(string hmiName, string groupPath)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var group = FindHmiTagTableGroupByPath(software.TagTableGroups, groupPath);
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

    public SimpleResult RenameHmiTagTableGroup(string hmiName, string groupPath, string newName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var group = FindHmiTagTableGroupByPath(software.TagTableGroups, groupPath);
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

    // Alarms and alarm classes have no group/folder concept in Openness - HmiDiscreteAlarmComposition/
    // HmiAnalogAlarmComposition/HmiAlarmClassComposition expose only Create/Find/Count/Item/Parent,
    // even though TIA Portal's GUI may show them organized into folders.

    public IReadOnlyList<HmiAlarmClassInfo> ListHmiAlarmClasses(string hmiName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        return software.AlarmClasses
            .Select(c => new HmiAlarmClassInfo(c.Name, c.Priority, c.Log, (int)c.Id, c.IsSystem))
            .ToArray();
    }

    public SimpleResult WriteHmiAlarmClass(string hmiName, HmiAlarmClassSpec spec)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        try
        {
            var alarmClass = software.AlarmClasses.Find(spec.Name) ?? software.AlarmClasses.Create(spec.Name);
            // Only write what differs: system classes reject any Priority set, even an unchanged
            // one, so a read_source_tree round trip would otherwise fail on every one of them.
            if (spec.Priority.HasValue && alarmClass.Priority != spec.Priority.Value) alarmClass.Priority = (byte)spec.Priority.Value;
            if (spec.Log != null && alarmClass.Log != spec.Log) alarmClass.Log = spec.Log;
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    public SimpleResult DeleteHmiAlarmClass(string hmiName, string name)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var alarmClass = software.AlarmClasses.Find(name);
        if (alarmClass == null)
        {
            return new SimpleResult(false, $"Alarm class '{name}' not found in HMI '{hmiName}'.");
        }

        try
        {
            alarmClass.Delete();
            return new SimpleResult(true, null);
        }
        catch (Exception ex)
        {
            return new SimpleResult(false, ex.Message);
        }
    }

    // repair: texts nested by an earlier round trip come back repaired (see AlarmText); false
    // gives them as the project has them, for a write to compare with.
    public IReadOnlyList<HmiAlarmInfo> ListHmiAlarms(string hmiName, string? type = null, bool repair = true)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var result = new List<HmiAlarmInfo>();

        if (type == null || string.Equals(type, "Discrete", StringComparison.OrdinalIgnoreCase))
        {
            result.AddRange(software.DiscreteAlarms.Select(a => ToHmiAlarmInfo(a, repair)));
        }
        if (type == null || string.Equals(type, "Analog", StringComparison.OrdinalIgnoreCase))
        {
            result.AddRange(software.AnalogAlarms.Select(a => ToHmiAlarmInfo(a, repair)));
        }

        return result;
    }

    // Several AlarmBase properties throw "PropertyDoesNotExists" rather than returning null when
    // the underlying feature isn't enabled/configured for a given alarm (e.g. AuditClass, on an
    // alarm in a project without audit trail set up) - every property read here must tolerate
    // that, or reading the alarms crashes outright on any real project with alarms that predate this
    // server.
    private static string? TryGet(Func<string?> getter)
    {
        try { return getter(); }
        catch { return null; }
    }

    private HmiAlarmInfo ToHmiAlarmInfo(HmiDiscreteAlarm a, bool repair) =>
        new("Discrete", a.Name, TryGet(() => a.AlarmClass), TryGet(() => AlarmText(a.EventText, repair)), TryGet(() => AlarmText(a.InfoText, repair)),
            TryGet(() => a.TriggerBitAddress), null, null, TryGet(() => a.RaisedStateTag), TryGet(() => a.AuditClass), TryGet(() => a.Area), TryGet(() => a.Origin));

    private HmiAlarmInfo ToHmiAlarmInfo(HmiAnalogAlarm a, bool repair) =>
        new("Analog", a.Name, TryGet(() => a.AlarmClass), TryGet(() => AlarmText(a.EventText, repair)), TryGet(() => AlarmText(a.InfoText, repair)),
            TryGet(() => a.TriggerAddress), TryGet(() => a.Condition.ToString()), TryGet(() => a.ConditionValue?.ToString()), TryGet(() => a.RaisedStateTag), TryGet(() => a.AuditClass), TryGet(() => a.Area), TryGet(() => a.Origin));

    // Alarm property interdependencies (e.g. whether AlarmClass must be set before
    // RaisedStateTag/TriggerBitAddress, which likely reference other HMI tags) aren't verified
    // against a live project yet, so each property is set independently via SetIfPresent - one
    // failure doesn't abort the rest, and the caller sees exactly which property failed.
    public SimpleResult WriteHmiAlarm(string hmiName, HmiAlarmSpec spec)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);
        var messages = new List<string>();

        if (string.Equals(spec.Type, "Discrete", StringComparison.OrdinalIgnoreCase))
        {
            HmiDiscreteAlarm alarm;
            try { alarm = software.DiscreteAlarms.Find(spec.Name) ?? software.DiscreteAlarms.Create(spec.Name); }
            catch (Exception ex) { return new SimpleResult(false, $"Could not find/create discrete alarm '{spec.Name}': {ex.Message}"); }

            SetIfPresent(() => { if (spec.AlarmClass != null) alarm.AlarmClass = spec.AlarmClass; }, "AlarmClass", messages);
            if (spec.TriggerAddress != null) messages.Add(TriggerAddressUnsupportedMessage("TriggerBitAddress"));
            SetIfPresent(() => { if (spec.RaisedStateTag != null) alarm.RaisedStateTag = spec.RaisedStateTag; }, "RaisedStateTag", messages);
            if (spec.RaisedStateTag != null) VerifyRaisedStateTagBound(spec.RaisedStateTag, () => TryGet(() => alarm.TriggerBitAddress), messages);
            SetIfPresent(() => { if (spec.AuditClass != null) alarm.AuditClass = spec.AuditClass; }, "AuditClass", messages);
            SetIfPresent(() => { if (spec.Area != null) alarm.Area = spec.Area; }, "Area", messages);
            SetIfPresent(() => { if (spec.Origin != null) alarm.Origin = spec.Origin; }, "Origin", messages);
            SetIfPresent(() => { if (spec.EventText != null) SetText(alarm.EventText, spec.EventText); }, "EventText", messages);
            SetIfPresent(() => { if (spec.InfoText != null) SetText(alarm.InfoText, spec.InfoText); }, "InfoText", messages);
        }
        else if (string.Equals(spec.Type, "Analog", StringComparison.OrdinalIgnoreCase))
        {
            HmiAnalogAlarm alarm;
            try { alarm = software.AnalogAlarms.Find(spec.Name) ?? software.AnalogAlarms.Create(spec.Name); }
            catch (Exception ex) { return new SimpleResult(false, $"Could not find/create analog alarm '{spec.Name}': {ex.Message}"); }

            SetIfPresent(() => { if (spec.AlarmClass != null) alarm.AlarmClass = spec.AlarmClass; }, "AlarmClass", messages);
            if (spec.TriggerAddress != null) messages.Add(TriggerAddressUnsupportedMessage("TriggerAddress"));
            SetIfPresent(() => { if (spec.Condition != null) alarm.Condition = (HmiAlarmCondition)Enum.Parse(typeof(HmiAlarmCondition), spec.Condition, true); }, "Condition", messages);
            // ConditionValue is typed System.Object but rejects a string at runtime ("the type of
            // the argument 'ConditionValue' (System.String) is invalid"); it wants an actual
            // numeric value, so the incoming text is parsed to double first.
            SetIfPresent(() => { if (spec.ConditionValue != null) alarm.ConditionValue = double.Parse(spec.ConditionValue, System.Globalization.CultureInfo.InvariantCulture); }, "ConditionValue", messages);
            SetIfPresent(() => { if (spec.RaisedStateTag != null) alarm.RaisedStateTag = spec.RaisedStateTag; }, "RaisedStateTag", messages);
            if (spec.RaisedStateTag != null) VerifyRaisedStateTagBound(spec.RaisedStateTag, () => TryGet(() => alarm.TriggerAddress), messages);
            SetIfPresent(() => { if (spec.AuditClass != null) alarm.AuditClass = spec.AuditClass; }, "AuditClass", messages);
            SetIfPresent(() => { if (spec.Area != null) alarm.Area = spec.Area; }, "Area", messages);
            SetIfPresent(() => { if (spec.Origin != null) alarm.Origin = spec.Origin; }, "Origin", messages);
            SetIfPresent(() => { if (spec.EventText != null) SetText(alarm.EventText, spec.EventText); }, "EventText", messages);
            SetIfPresent(() => { if (spec.InfoText != null) SetText(alarm.InfoText, spec.InfoText); }, "InfoText", messages);
        }
        else
        {
            return new SimpleResult(false, $"Unknown alarm type '{spec.Type}'. Use 'Discrete' or 'Analog'.");
        }

        var success = messages.Count == 0;
        return new SimpleResult(success, success ? null : string.Join(" | ", messages));
    }

    public SimpleResult DeleteHmiAlarm(string hmiName, string type, string alarmName)
    {
        EnsureConnected();
        var software = GetHmiSoftware(hmiName);

        if (string.Equals(type, "Discrete", StringComparison.OrdinalIgnoreCase))
        {
            var alarm = software.DiscreteAlarms.Find(alarmName);
            if (alarm == null) return new SimpleResult(false, $"Discrete alarm '{alarmName}' not found in HMI '{hmiName}'.");
            try { alarm.Delete(); return new SimpleResult(true, null); }
            catch (Exception ex) { return new SimpleResult(false, ex.Message); }
        }
        if (string.Equals(type, "Analog", StringComparison.OrdinalIgnoreCase))
        {
            var alarm = software.AnalogAlarms.Find(alarmName);
            if (alarm == null) return new SimpleResult(false, $"Analog alarm '{alarmName}' not found in HMI '{hmiName}'.");
            try { alarm.Delete(); return new SimpleResult(true, null); }
            catch (Exception ex) { return new SimpleResult(false, ex.Message); }
        }
        return new SimpleResult(false, $"Unknown alarm type '{type}'. Use 'Discrete' or 'Analog'.");
    }

    private static void SetIfPresent(Action setter, string propertyName, List<string> messages)
    {
        try
        {
            setter();
        }
        catch (Exception ex)
        {
            messages.Add($"FAILED '{propertyName}': {ex.Message}");
        }
    }

    // A dotted RaisedStateTag (a member path into a structured HMI tag, e.g.
    // "Device1.Alarm.Fault") is accepted by the RaisedStateTag setter with no exception -
    // it's a real, working WinCC Unified addressing convention - but Openness resolves
    // RaisedStateTag by exact-name lookup against the flat HMI tag list, not by walking into a
    // struct's members, so the lookup finds nothing and the alarm's own read-only, auto-computed
    // trigger address stays blank: the write reports Success but the alarm will never fire.
    // Detected here by re-reading that computed address right after the set and failing loudly if
    // it's still blank, since Openness gives no other signal that the bind didn't take. Only
    // checked for a dotted reference - a bare tag name always resolves to *something*, even if
    // wrong for a struct tag, so blankness there wouldn't be a good failure signal.
    private static void VerifyRaisedStateTagBound(string raisedStateTag, Func<string?> readTriggerAddress, List<string> messages)
    {
        if (!raisedStateTag.Contains('.')) return;
        if (string.IsNullOrEmpty(readTriggerAddress()))
        {
            messages.Add($"FAILED 'RaisedStateTag': set to '{raisedStateTag}' but no trigger address was resolved - WinCC Unified's Openness API does not bind a struct-member dotted path via RaisedStateTag (only an exact flat tag name), so this alarm was written but will never fire. Workaround: TIA Portal's native GUI 'Import from Excel' bulk alarm import, or bind to a dedicated flat Bool tag instead of a struct member.");
        }
    }

    // Every route this file uses elsewhere for "read-only-looking" properties fails here too:
    // HmiDiscreteAlarm.TriggerBitAddress / HmiAnalogAlarm.TriggerAddress have no public setter;
    // SetAttribute(propertyName, ...) under that same name throws "not supported"; TIA Portal's
    // own GUI labels this field "Trigger tag" (not "trigger address"), but
    // SetAttribute("TriggerTag", ...) also throws "not supported"; and GetAttributeInfos() on the
    // live alarm object itself throws "PropertyDoesNotExists", so the real attribute name can't
    // even be discovered that way. This narrow attribute (the raw combined
    // TriggerBitAddress/TriggerAddress string) has no working Openness setter, full stop. BUT
    // this does NOT mean an alarm's trigger can't be bound via Openness at all - RaisedStateTag
    // does that job (set two lines below this call site): pointing a new alarm's RaisedStateTag
    // at a tag already used as another alarm's real trigger causes this same TriggerBitAddress to
    // auto-compute correctly, matching the source alarm's address exactly. Only verified for the
    // common case (a dedicated bool tag at bit 0 already wired to some existing alarm) - not
    // verified for a signal with no existing alarm binding yet, or a non-zero bit/explicit
    // connection.
    private static string TriggerAddressUnsupportedMessage(string propertyName) =>
        $"FAILED '{propertyName}': WinCC Unified's Openness API (V21) exposes no working setter for this specific field - every route tried (the property setter, SetAttribute(\"{propertyName}\", ...), SetAttribute(\"TriggerTag\", ...), and GetAttributeInfos()) is rejected or fails. Set RaisedStateTag instead to bind the alarm's trigger.";

    // An alarm EventText/InfoText in the project's editing language, as plain text (see
    // UnifiedText). repair: a text nested by an earlier round trip comes back repaired, so the file
    // shows the fix; the write compares with it unrepaired (one level), so it writes the fix.
    private string? AlarmText(MultilingualText? text, bool repair)
    {
        var raw = text?.Items.Find(_project!.LanguageSettings.EditingLanguage)?.Text;
        return string.IsNullOrEmpty(raw) ? null : repair ? UnifiedText.Repair(raw!) : UnifiedText.HtmlToPlain(raw!);
    }

    // MultilingualTextItemComposition has no Create - items for every project editing language
    // pre-exist, only .Text is mutable - so writing an event/info text means finding the item for
    // the project's current editing language and setting its Text. WinCC Unified alarm texts store
    // an HTML fragment (see UnifiedText), not plain text - setting a bare string throws "invalid
    // format". Plain text is wrapped to match; a "<body>" fragment (formatted text, as read) is
    // written as is. Unchanged text isn't written; a text nested by an earlier round trip is.
    private void SetText(MultilingualText? text, string value)
    {
        var item = text?.Items.Find(_project!.LanguageSettings.EditingLanguage);
        if (item == null) return;
        var current = item.Text ?? "";
        if (current == value || (current.Length > 0 && UnifiedText.HtmlToPlain(current) == value)) return;
        item.Text = value.StartsWith("<body", StringComparison.OrdinalIgnoreCase) ? value : UnifiedText.PlainToHtml(value);
    }

    // A PLC, a WinCC Unified HMI or a classic WinCC HMI target, by its software name.
    public CompileResult Compile(string softwareName)
    {
        EnsureConnected();
        return _softwareByName.TryGetValue(softwareName, out var plc)
            ? Compile(plc.GetService<ICompilable>())
            : CompileHmi(softwareName);
    }

    private CompileResult CompileHmi(string hmiName)
    {
        // HmiSoftware doesn't declare GetService. Candidates for the compiler, most specific
        // first: the software itself at runtime, the device item holding it and the items and
        // device above that (the GUI compiles the HMI device).
        var candidates = new List<object>();
        if (_hmiSoftwareByName.TryGetValue(hmiName, out var unified))
        {
            candidates.Add(unified);
            if (_hmiDeviceItemByName.TryGetValue(hmiName, out var item))
            {
                candidates.Add(item);
                candidates.AddRange(Ancestors(item));
            }
        }
        else if (_hmiTargetByName.TryGetValue(hmiName, out var classic)) candidates.Add(classic);
        else
        {
            var available = string.Join(", ", _softwareByName.Keys.Concat(_hmiSoftwareByName.Keys).Concat(_hmiTargetByName.Keys));
            throw new InvalidOperationException($"Unknown PLC or HMI '{hmiName}'. Known: [{available}]. " +
                "If a device was renamed in the TIA Portal GUI since the last tia_connect, call tia_connect again - the name index is only built at connect time.");
        }

        foreach (var candidate in candidates)
        {
            ICompilable? compilable = null;
            try { compilable = (candidate as IEngineeringServiceProvider)?.GetService<ICompilable>(); }
            catch { /* not a compiler here - try the next */ }
            if (compilable != null) return Compile(compilable);
        }
        throw new InvalidOperationException($"Openness has no compiler for HMI '{hmiName}' (tried: {string.Join(", ", candidates.Select(c => c.GetType().Name))}).");
    }

    private static IEnumerable<IEngineeringObject> Ancestors(IEngineeringObject obj)
    {
        for (var parent = obj.Parent; parent != null; parent = parent.Parent) yield return parent;
    }

    private static CompileResult Compile(ICompilable compilable)
    {
        var result = compilable.Compile();
        // The top-level messages are only the summary; the errors and warnings
        // are nested per object (block > network > message). Report every
        // error/warning leaf with the path of the objects above it.
        var messages = new List<string>();
        CollectCompileMessages(result.Messages, "", messages);
        const int maxMessages = 100;
        if (messages.Count > maxMessages)
            messages = messages.Take(maxMessages).Append($"... {messages.Count - maxMessages} more").ToList();
        return new CompileResult(result.State.ToString(), result.ErrorCount, result.WarningCount, messages);
    }

    private static void CollectCompileMessages(CompilerResultMessageComposition messages, string path, List<string> output)
    {
        foreach (CompilerResultMessage m in messages)
        {
            var here = string.IsNullOrEmpty(m.Path) ? path : string.IsNullOrEmpty(path) ? m.Path : $"{path} > {m.Path}";
            if (m.Messages.Count > 0)
                CollectCompileMessages(m.Messages, here, output);
            else if (m.State is CompilerResultState.Error or CompilerResultState.Warning && !string.IsNullOrWhiteSpace(m.Description))
                output.Add($"[{m.State}] {(string.IsNullOrEmpty(here) ? "" : here + ": ")}{m.Description}");
        }
    }

    // Block names are unique per-PLC regardless of group (enforced by TIA Portal itself, and
    // relied on elsewhere - see CreateBlock's "not per-group" duplicate-name message), but
    // list_blocks reports each block as "<groupPath>/<name>" for display. Accept that same
    // group-path-qualified form here too - not just the bare name - by matching on the last path
    // segment, so a name round-tripped straight from list_blocks' output works without the
    // caller having to strip the path themselves.
    // name is the block name or 'group/path/Name'. A block name can hold a '/' itself
    // ("Pump 1/2"), so the whole name is tried before the part after the last '/'.
    private static (PlcBlock block, PlcBlockComposition owner)? FindBlockByName(PlcBlockComposition blocks, PlcBlockUserGroupComposition groups, string name)
    {
        var slash = name.LastIndexOf('/');
        return FindBlockByExactName(blocks, groups, name)
            ?? (slash >= 0 ? FindBlockByExactName(blocks, groups, name.Substring(slash + 1)) : null);
    }

    private static (PlcBlock block, PlcBlockComposition owner)? FindBlockByExactName(PlcBlockComposition blocks, PlcBlockUserGroupComposition groups, string name)
    {
        var direct = blocks.OfType<PlcBlock>().FirstOrDefault(b => b.Name == name);
        if (direct != null) return (direct, blocks);

        foreach (var group in groups)
        {
            var found = FindBlockByExactName(group.Blocks, group.Groups, name);
            if (found != null) return found;
        }

        return null;
    }

    private static (PlcType type, PlcTypeComposition owner)? FindTypeByName(PlcTypeComposition types, PlcTypeUserGroupComposition groups, string name)
    {
        var direct = types.FirstOrDefault(t => t.Name == name);
        if (direct != null) return (direct, types);

        foreach (var group in groups)
        {
            var found = FindTypeByName(group.Types, group.Groups, name);
            if (found != null) return found;
        }

        return null;
    }

    private PlcSoftware GetSoftware(string plcName)
    {
        if (!_softwareByName.TryGetValue(plcName, out var software))
        {
            if (_hmiSoftwareByName.ContainsKey(plcName) || _hmiTargetByName.ContainsKey(plcName))
                throw new InvalidOperationException($"'{plcName}' is an HMI, not a PLC - use the HMI tools.");
            var available = string.Join(", ", _softwareByName.Keys);
            throw new InvalidOperationException(
                $"Unknown PLC '{plcName}'. Known PLCs: [{available}]. " +
                "If a PLC/device was renamed in the TIA Portal GUI since the last tia_connect, call tia_connect again - the PLC name index is only built at connect time.");
        }
        return software;
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected. Call tia_connect first.");
        }
    }

    public void Dispose()
    {
        _tiaPortal?.Dispose();
    }
}
