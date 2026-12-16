using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Siemens.Engineering;
using Siemens.Engineering.HmiUnified.UI.Screens;

namespace TiaMcp.Openness;

/// <summary>
/// Openness API that only newer TIA Portal versions have. TiaMcp is compiled against the V21 API
/// and runs on the newest API of the TIA Portal it picked (see OpennessAssemblyResolver), so
/// these are reached by reflection and are null/false where the loaded API lacks them.
/// </summary>
internal static class OpennessFeatures
{
    // V21.1: Project.Save(ProjectSaveMode), and ProjectSaveMode.SaveAsNewVersion.
    private static readonly Lazy<(MethodInfo Save, object AsNewVersion)?> _saveWithMode = new(() =>
    {
        var modeType = typeof(Project).Assembly.GetType("Siemens.Engineering.ProjectSaveMode");
        if (modeType == null || !modeType.IsEnum) return null;
        var save = typeof(Project).GetMethod("Save", new[] { modeType });
        if (save == null || !Enum.IsDefined(modeType, "SaveAsNewVersion")) return null;
        return (save, Enum.Parse(modeType, "SaveAsNewVersion"));
    });

    /// <summary>Whether the loaded API can save a project as a new TIA Portal version (V21.1+).</summary>
    public static bool CanSaveAsNewVersion => _saveWithMode.Value != null;

    /// <summary>
    /// Saves the project, converting it to the running TIA Portal's version when saving needs that.
    /// Only call when <see cref="CanSaveAsNewVersion"/>.
    /// </summary>
    public static void SaveAsNewVersion(Project project)
    {
        var (save, asNewVersion) = _saveWithMode.Value ?? throw new NotSupportedException("This Openness API has no Project.Save(ProjectSaveMode).");
        Invoke(save, project, asNewVersion);
    }

    // V21.1: HmiScreen.Export(DirectoryInfo, string) and HmiScreenComposition.Import(DirectoryInfo, string).
    private static readonly Lazy<(MethodInfo Export, MethodInfo Import)?> _screenDocuments = new(() =>
    {
        var parameters = new[] { typeof(DirectoryInfo), typeof(string) };
        var export = typeof(HmiScreen).GetMethod("Export", parameters);
        var import = typeof(HmiScreenComposition).GetMethod("Import", parameters);
        return export == null || import == null ? null : (export, import);
    });

    /// <summary>Whether the loaded API can export and import WinCC Unified screens (V21.1+).</summary>
    public static bool HasScreenDocuments => _screenDocuments.Value != null;

    /// <summary>
    /// Exports a screen into directory, as files that start with stem (see ScreenDocuments).
    /// Only call when <see cref="HasScreenDocuments"/>.
    /// </summary>
    public static void ExportScreen(HmiScreen screen, DirectoryInfo directory, string stem) =>
        Invoke(ScreenDocumentsApi.Export, screen, directory, stem);

    /// <summary>
    /// Imports a screen from directory into screens, creating or replacing it; mainFileName is
    /// the full name of its '.screen.hmi.yml'. False when TIA Portal didn't import it.
    /// Only call when <see cref="HasScreenDocuments"/>.
    /// </summary>
    public static bool ImportScreen(HmiScreenComposition screens, DirectoryInfo directory, string mainFileName) =>
        Invoke(ScreenDocumentsApi.Import, screens, directory, mainFileName) is not false;

    private static (MethodInfo Export, MethodInfo Import) ScreenDocumentsApi =>
        _screenDocuments.Value ?? throw new NotSupportedException("This Openness API has no export and import for WinCC Unified screens.");

    // V21.1: the project service HwdProvider, with ExportAsDocuments(DirectoryInfo, string).
    private static readonly Lazy<(MethodInfo GetService, MethodInfo Export)?> _hardwareExport = new(() =>
    {
        var provider = typeof(Project).Assembly.GetType("Siemens.Engineering.HW.Features.HwdProvider");
        var export = provider?.GetMethod("ExportAsDocuments", new[] { typeof(DirectoryInfo), typeof(string) });
        var getService = typeof(IEngineeringServiceProvider).GetMethod("GetService");
        return export == null || getService == null ? null : (getService.MakeGenericMethod(provider!), export);
    });

    /// <summary>Whether the project's hardware configuration can be exported as YAML (V21.1+).</summary>
    public static bool HasHardwareExport(ProjectBase project) =>
        _hardwareExport.Value is { } api && Invoke(api.GetService, project) != null;

    /// <summary>
    /// Exports the project's hardware configuration into directory, as files that start with stem
    /// (see HardwareYaml). Returns the result's state (Success, PartialSuccess, Failure) and messages.
    /// Only call when <see cref="HasHardwareExport"/>.
    /// </summary>
    public static (string State, IReadOnlyList<string> Messages) ExportHardware(ProjectBase project, DirectoryInfo directory, string stem)
    {
        var provider = _hardwareExport.Value is { } api ? Invoke(api.GetService, project) : null;
        if (provider == null) throw new NotSupportedException("This Openness API has no hardware configuration export.");
        var result = Invoke(_hardwareExport.Value!.Value.Export, provider, directory, stem)!;
        var messages = ((IEnumerable?)result.GetType().GetProperty("Messages")?.GetValue(result))?.Cast<object>()
            .Select(m => m.GetType().GetProperty("Message")?.GetValue(m)?.ToString() ?? "").ToList() ?? new List<string>();
        return (result.GetType().GetProperty("State")?.GetValue(result)?.ToString() ?? "", messages);
    }

    // Throws what the method throws, not the wrapper reflection puts around it.
    private static object? Invoke(MethodInfo method, object target, params object[] arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>
    /// Whether ex (or what it wraps) is V21.1's EngineeringProjectVersionException: saving would
    /// need to convert the project to the running TIA Portal's version.
    /// </summary>
    public static bool IsProjectVersionException(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex.GetType().Name == "EngineeringProjectVersionException") return true;
        }
        return false;
    }
}
