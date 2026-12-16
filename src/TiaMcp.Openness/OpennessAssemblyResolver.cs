using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace TiaMcp.Openness;

/// <summary>
/// Resolves Siemens Openness assemblies from the local TIA Portal install at runtime,
/// since they are not in the GAC and are not otherwise discoverable via normal probing.
/// Must be registered (via <see cref="Register"/>) before any code path touches a
/// Siemens.Engineering.* type - the CLR resolves a method's type tokens as a whole when
/// that method is JIT-compiled, not lazily per-instruction, so the registering method
/// itself must not reference any Openness type or the registration comes too late.
///
/// Which TIA Portal: TiaMcp is compiled against the V21 API (assembly version 21.0.0.0) and
/// can run on any later one. Each TIA Portal install registers the API versions it ships under
/// HKLM\SOFTWARE\Siemens\Automation\Openness\&lt;portal&gt;\PublicAPI\&lt;api&gt;\net48; V21.1 ships
/// both 21.0.0.0 and 21.1.0.0. The install is picked once, when the first Openness assembly is
/// needed (see <see cref="Selected"/>), and the newest API it ships is loaded - so the API of a
/// newer version than the one compiled against stands in for the requested one, and what only
/// that version has is reached by reflection (see <see cref="OpennessFeatures"/>). An Openness
/// client only sees TIA Portal processes of its own version, so switching versions means
/// restarting this server.
/// </summary>
public static class OpennessAssemblyResolver
{
    public const string VersionVariable = "TIAMCP_TIA_VERSION";

    private const string OpennessKey = @"SOFTWARE\Siemens\Automation\Openness";
    private const string PortalProcessName = "Siemens.Automation.Portal";

    // Before the registry had per-version keys (and the fallback when it can't be read).
    private const string DefaultInstallDir = @"C:\Program Files\Siemens\Automation\Portal V21";

    private static readonly Lazy<OpennessInstall> _selected = new(Select);
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    /// <summary>The TIA Portal install whose Openness API this server loads.</summary>
    public static OpennessInstall Selected => _selected.Value;

    /// <summary>The version of the Siemens.Engineering.Base actually loaded; null until it is.</summary>
    public static Version? LoadedApiVersion { get; private set; }

    /// <summary>Every TIA Portal install that registered an Openness API, oldest first.</summary>
    public static IReadOnlyList<OpennessInstall> Installed() => ReadInstalls();

    /// <summary>
    /// Running TIA Portal processes of another version than <see cref="Selected"/>: this server
    /// can't see or attach to them. Version is null when the install couldn't be told.
    /// </summary>
    public static IReadOnlyList<(int ProcessId, string? PortalVersion)> OtherVersionProcesses()
    {
        var installs = ReadInstalls();
        var selected = Selected;
        return RunningPortals()
            .Where(p => !IsUnder(p.Exe, selected.InstallDir))
            .Select(p => (p.Id, installs.FirstOrDefault(i => IsUnder(p.Exe, i.InstallDir))?.PortalVersion))
            .ToList();
    }

    private static Assembly? Resolve(object? sender, ResolveEventArgs args)
    {
        var name = new AssemblyName(args.Name).Name;
        if (!name.StartsWith("Siemens.", StringComparison.OrdinalIgnoreCase)) return null;
        var install = Selected;
        foreach (var dir in new[] { install.ApiDir, Path.Combine(install.InstallDir, "Bin", "PublicAPI"), Path.Combine(install.InstallDir, "Bin") })
        {
            var path = Path.Combine(dir, name + ".dll");
            if (File.Exists(path))
            {
                var assembly = Assembly.LoadFrom(path);
                if (name == "Siemens.Engineering.Base") LoadedApiVersion = assembly.GetName().Version;
                return assembly;
            }
        }
        return null;
    }

    // TIAMCP_TIA_VERSION when set; else the version of the running TIA Portal, if they are all
    // one version; else the newest installed.
    private static OpennessInstall Select()
    {
        var installs = ReadInstalls();
        if (installs.Count == 0)
        {
            return new OpennessInstall("V21", new Version(21, 0, 0, 0), DefaultInstallDir,
                Path.Combine(DefaultInstallDir, "PublicAPI", "V21", "net48"), "default folder (no Openness entry in the registry)");
        }

        var wanted = Environment.GetEnvironmentVariable(VersionVariable);
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var match = installs.LastOrDefault(i => SameVersion(i.PortalVersion, wanted!));
            if (match != null) return match with { Reason = $"{VersionVariable}={wanted!.Trim()}" };
            var newest = installs[installs.Count - 1];
            return newest with { Reason = $"newest installed; {VersionVariable}={wanted!.Trim()} matches none of {string.Join(", ", installs.Select(i => i.PortalVersion))}" };
        }

        var running = RunningPortals()
            .Select(p => installs.LastOrDefault(i => IsUnder(p.Exe, i.InstallDir)))
            .Where(i => i != null)
            .Select(i => i!)
            .GroupBy(i => i.PortalVersion)
            .ToList();
        if (running.Count == 1) return running[0].First() with { Reason = "the running TIA Portal" };

        var last = installs[installs.Count - 1];
        return last with
        {
            Reason = running.Count > 1
                ? $"newest installed; TIA Portal {string.Join(" and ", running.Select(g => g.Key))} are both running - set {VersionVariable} to pick one"
                : "newest installed",
        };
    }

    // Per TIA Portal version in the registry, the newest API it ships for .NET Framework.
    private static List<OpennessInstall> ReadInstalls()
    {
        var result = new List<OpennessInstall>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(OpennessKey);
            if (root == null) return result;
            foreach (var portalKeyName in root.GetSubKeyNames())
            {
                if (!Version.TryParse(portalKeyName, out _)) continue;
                using var portalKey = root.OpenSubKey(portalKeyName);
                using var apis = portalKey?.OpenSubKey("PublicAPI");
                if (portalKey == null || apis == null) continue;
                var portalVersion = portalKey.GetValue("PortalVersion") as string ?? "V" + portalKeyName;

                OpennessInstall? best = null;
                foreach (var apiKeyName in apis.GetSubKeyNames())
                {
                    if (!Version.TryParse(apiKeyName, out var apiVersion)) continue;
                    using var net48 = apis.OpenSubKey(apiKeyName + @"\net48");
                    if (net48?.GetValue("Siemens.Engineering.Base") is not string basePath || !File.Exists(basePath)) continue;
                    var apiDir = Path.GetDirectoryName(basePath)!;
                    // <install>\PublicAPI\<api>\net48
                    var installDir = Directory.GetParent(apiDir)?.Parent?.Parent?.FullName;
                    if (installDir == null) continue;
                    if (best == null || apiVersion > best.ApiVersion)
                        best = new OpennessInstall(portalVersion, apiVersion, installDir, apiDir, "");
                }
                if (best != null) result.Add(best);
            }
        }
        catch
        {
            // No registry access: the caller falls back to the default folder.
        }
        result.Sort((a, b) => a.ApiVersion.CompareTo(b.ApiVersion));
        return result;
    }

    private static List<(int Id, string Exe)> RunningPortals()
    {
        var result = new List<(int, string)>();
        foreach (var process in Process.GetProcessesByName(PortalProcessName))
        {
            using (process)
            {
                try
                {
                    var exe = process.MainModule?.FileName;
                    if (exe != null) result.Add((process.Id, exe));
                }
                catch
                {
                    // Another user's process, or it just exited.
                }
            }
        }
        return result;
    }

    private static bool IsUnder(string file, string dir) =>
        file.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // "21", "V21", "21.0" all mean V21; "21.1", "V21.1" mean V21.1.
    private static bool SameVersion(string portalVersion, string wanted)
    {
        static Version? Parse(string s)
        {
            s = s.Trim().TrimStart('V', 'v');
            if (s.IndexOf('.') < 0) s += ".0";
            return Version.TryParse(s, out var v) ? v : null;
        }
        var a = Parse(portalVersion);
        var b = Parse(wanted);
        return a != null && a == b;
    }
}

/// <summary>
/// A TIA Portal install and the Openness API loaded from it. PortalVersion as TIA Portal names
/// itself ("V21.1"); ApiDir holds Siemens.Engineering.*.dll; Reason says why it was picked.
/// </summary>
public sealed record OpennessInstall(string PortalVersion, Version ApiVersion, string InstallDir, string ApiDir, string Reason)
{
    public string Describe() =>
        $"TIA Portal {PortalVersion} (Openness API {(OpennessAssemblyResolver.LoadedApiVersion ?? ApiVersion).ToString(2)}, picked: {Reason})";
}
