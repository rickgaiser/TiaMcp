using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using TiaMcp.Formats;

namespace TiaMcp.Openness;

// The hardware configuration (TIA Portal V21.1+): read as TIA Portal's own export. Its import only
// takes an empty project, so changed values are set through the object model, one by one.
public sealed partial class TiaConnection
{
    /// <summary>Whether the open project's hardware configuration can be read (see OpennessFeatures).</summary>
    public bool HasHardwareExport()
    {
        EnsureConnected();
        return OpennessFeatures.HasHardwareExport(_project!);
    }

    public HardwareExport ExportHardware()
    {
        EnsureConnected();
        const string stem = "Hardware";
        var directory = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "TiaMcp", "hardware", Guid.NewGuid().ToString("N")));
        try
        {
            Directory.CreateDirectory(directory.FullName);
            var (state, messages) = OpennessFeatures.ExportHardware(_project!, directory, stem);
            var file = Path.Combine(directory.FullName, stem + SourceFormat.Extension(SourceFormat.Yml));
            if (state == "Failure" || !File.Exists(file))
                return HardwareExport.Failed($"TIA Portal's hardware export failed: {(messages.Count == 0 ? state : string.Join(" | ", messages.Skip(messages.Count - 5)))}");

            var yaml = File.ReadAllText(file);
            var lockFile = Path.Combine(directory.FullName, stem + HardwareYaml.LockSuffix);
            var names = File.Exists(lockFile) ? File.ReadAllText(lockFile) : "";
            var devices = HardwareDevices().Select(d => d.Name).ToList();
            return new HardwareExport(yaml, names, devices.Count, HardwareYaml.Skipped(devices, yaml, names, messages), null);
        }
        catch (Exception ex) when (!IsLostProject(ex))
        {
            return HardwareExport.Failed(DescribeException(ex));
        }
        finally
        {
            try { if (directory.Exists) Directory.Delete(directory.FullName, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Sets the changed values, all of them or (when one fails) none: they are set in one
    /// transaction. dryRun only checks that each exists, can be written and has its old value.
    /// </summary>
    public HardwareWriteResult WriteHardware(IReadOnlyList<HardwareChange> changes, bool dryRun = false)
    {
        EnsureConnected();
        var failed = new List<string>();
        var setters = new List<(HardwareChange Change, Action Set)>();
        var devices = HardwareDevices().GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var change in changes)
        {
            try { setters.Add((change, FindHardwareValue(devices, change))); }
            catch (Exception ex) when (!IsLostProject(ex)) { failed.Add($"{change.Describe()}: {DescribeException(ex)}"); }
        }
        if (dryRun || failed.Count > 0 || setters.Count == 0) return new HardwareWriteResult(failed.Count == 0, failed);

        using var access = _tiaPortal!.ExclusiveAccess("TiaMcp: changing the hardware configuration");
        using var transaction = access.Transaction(_project!, "Change hardware configuration");

        // A value can depend on another one that is changed too (an option that has to be on first),
        // so what fails is tried again for as long as something else succeeds.
        var left = setters;
        while (left.Count > 0)
        {
            var errors = new List<(HardwareChange Change, Action Set, string Error)>();
            foreach (var (change, set) in left)
            {
                try { set(); }
                catch (Exception ex) when (!IsLostProject(ex)) { errors.Add((change, set, DescribeException(ex))); }
            }
            if (errors.Count == left.Count)
            {
                failed.AddRange(errors.Select(e => $"{e.Change.Describe()}: {e.Error}"));
                break;
            }
            left = errors.Select(e => (e.Change, e.Set)).ToList();
        }

        // Otherwise disposing the transaction rolls back what was set.
        if (failed.Count == 0) transaction.CommitOnDispose();
        return new HardwareWriteResult(failed.Count == 0, failed);
    }

    // Every device of the project, those in groups and "Ungrouped devices" too.
    private List<Device> HardwareDevices()
    {
        var result = new List<Device>();
        void Walk(DeviceComposition devices, DeviceUserGroupComposition groups)
        {
            result.AddRange(devices);
            foreach (DeviceUserGroup group in groups) Walk(group.Devices, group.Groups);
        }
        Walk(_project!.Devices, _project.DeviceGroups);
        result.AddRange(_project.UngroupedDevicesGroup.Devices);
        return result;
    }

    // What sets a value, after checking that the project has it as the export says. Throws when the
    // value isn't found, or is found twice.
    private Action FindHardwareValue(Dictionary<string, List<Device>> devices, HardwareChange change)
    {
        var node = change.Node;
        switch (node.Kind)
        {
            case HardwareNodeKind.Subnet:
                return AttributeSetter(new[] { OneNamed(_project!.Subnets, s => s.Name, node) }, change);
            case HardwareNodeKind.IoSystem:
                return AttributeSetter(new[] { OneNamed(_project!.Subnets.SelectMany(s => s.IoSystems), s => s.Name, node) }, change);
        }

        if (!devices.TryGetValue(node.Device, out var found) || found.Count != 1)
            throw new InvalidOperationException(found == null ? $"the project has no device '{node.Device}'" : $"the project has {found.Count} devices named '{node.Device}'");
        var module = FindHardwareModule(found[0], node);
        if (node.Kind == HardwareNodeKind.Module)
            return change.Kind == HardwareValueKind.Parameter ? AttributeSetter(new IEngineeringObject[] { module }, change) : AddressSetter(new[] { module }, change);

        var path = FindHardwareItem(module, node);
        var item = path[path.Count - 1];
        if (change.Kind is HardwareValueKind.InputAddress or HardwareValueKind.OutputAddress)
            return AddressSetter(Enumerable.Reverse(path).ToList(), change);

        var network = ((IEngineeringServiceProvider)item).GetService<NetworkInterface>();
        switch (node.Kind)
        {
            case HardwareNodeKind.IoController when network != null:
                return AttributeSetter(network.IoControllers.Cast<IEngineeringObject>().Concat(new IEngineeringObject[] { network, item }), change);
            case HardwareNodeKind.IoDevice when network != null:
                return AttributeSetter(network.IoConnectors.Cast<IEngineeringObject>().Concat(new IEngineeringObject[] { network, item }), change);
            case HardwareNodeKind.Interface when network != null:
                if (change.Kind == HardwareValueKind.Parameter)
                    return AttributeSetter(new IEngineeringObject[] { item, network }.Concat(network.Nodes), change);
                var address = network.Nodes.Count == 1 ? network.Nodes[0] : throw new InvalidOperationException($"the interface has {network.Nodes.Count} nodes");
                return change.Kind == HardwareValueKind.IPv4Address ? IpAddressSetter(address, change) : DeviceNameSetter(address, change);
            case HardwareNodeKind.Port when ((IEngineeringServiceProvider)item).GetService<NetworkPort>() is { } port:
                return AttributeSetter(new IEngineeringObject[] { item, port }, change);
            default:
                return AttributeSetter(new IEngineeringObject[] { item }, change);
        }
    }

    private static T OneNamed<T>(IEnumerable<T> items, Func<T, string> name, HardwareNode node) where T : class
    {
        var named = items.Where(i => name(i) == node.Item).ToList();
        // IO systems in different subnets can share a name, and nothing in the export tells which is which.
        if (named.Count != 1) throw new InvalidOperationException(named.Count == 0 ? $"the project has no '{node.Item}'" : $"the project has {named.Count} of them named '{node.Item}'");
        return named[0];
    }

    // The module as high in the device as there is one: a submodule can have its module's name.
    private static DeviceItem FindHardwareModule(Device device, HardwareNode node)
    {
        var level = device.DeviceItems.ToList();
        while (level.Count > 0)
        {
            var named = level.Where(i => i.Name == node.Module).ToList();
            if (named.Count > 1) named = named.Where(i => i.PositionNumber == node.ModuleSlot).ToList();
            if (named.Count == 1) return named[0];
            if (named.Count > 1) throw new InvalidOperationException($"device '{device.Name}' has {named.Count} modules '{node.Module}' in slot {node.ModuleSlot}");
            level = level.SelectMany(i => i.DeviceItems).ToList();
        }
        throw new InvalidOperationException($"device '{device.Name}' has no module '{node.Module}'");
    }

    // The item below a module, with the items it is in (module first). The export lists all items
    // below a module as one level, with their label and slot to tell those with one name apart.
    private static List<DeviceItem> FindHardwareItem(DeviceItem module, HardwareNode node)
    {
        var found = new List<List<DeviceItem>>();
        void Walk(List<DeviceItem> path)
        {
            foreach (var item in path[path.Count - 1].DeviceItems)
            {
                var next = path.Concat(new[] { item }).ToList();
                if (item.Name == node.Item) found.Add(next);
                Walk(next);
            }
        }
        Walk(new List<DeviceItem> { module });

        bool Is<T>(DeviceItem item) where T : class, IEngineeringService => ((IEngineeringServiceProvider)item).GetService<T>() != null;
        if (found.Count > 1)
        {
            found = found.Where(path => node.Kind switch
            {
                HardwareNodeKind.Port => Is<NetworkPort>(path[path.Count - 1]),
                HardwareNodeKind.Submodule => path[path.Count - 1].PositionNumber == node.ItemSlot,
                _ => Is<NetworkInterface>(path[path.Count - 1]),
            }).ToList();
        }
        if (found.Count > 1 && node.Label != null)
        {
            string Label(DeviceItem item) { try { return item.GetAttribute("Label") as string ?? ""; } catch (EngineeringException) { return ""; } }
            found = found.Where(path => node.Label == Label(path[path.Count - 1])
                || (path.Count > 1 && node.Label == $"{Label(path[path.Count - 2])} {Label(path[path.Count - 1])}")).ToList();
        }
        if (found.Count == 1) return found[0];
        throw new InvalidOperationException(found.Count == 0 ? $"module '{module.Name}' has no '{node.Item}'{(node.Label == null ? "" : $" ({node.Label})")}"
            : $"module '{module.Name}' has {found.Count} items '{node.Item}' that can't be told apart");
    }

    // Sets an attribute on the first of owners that has it.
    private Action AttributeSetter(IEnumerable<IEngineeringObject> owners, HardwareChange change)
    {
        var readOnly = false;
        foreach (var owner in owners)
        {
            var info = owner.GetAttributeInfos().FirstOrDefault(i => i.Name == change.Key);
            if (info == null) continue;
            if ((info.AccessMode & EngineeringAttributeAccessMode.Write) == 0) { readOnly = true; continue; }

            var current = owner.GetAttribute(change.Key);
            CheckOld(change, HardwareText(current));
            if (current is MultilingualText text)
            {
                var item = text.Items.Find(_project!.LanguageSettings.EditingLanguage) ?? throw new InvalidOperationException("it has no text in the editing language");
                return () => item.Text = change.New ?? "";
            }
            var value = ToAttribute(change.New ?? "", current);
            return () => owner.SetAttribute(change.Key, value);
        }
        throw new InvalidOperationException(readOnly ? "read-only in Openness; change it in TIA Portal" : "Openness doesn't have this parameter; change it in TIA Portal");
    }

    private static Action AddressSetter(IReadOnlyList<DeviceItem> items, HardwareChange change)
    {
        var type = change.Kind == HardwareValueKind.InputAddress ? AddressIoType.Input : AddressIoType.Output;
        if (!int.TryParse(change.New, NumberStyles.None, CultureInfo.InvariantCulture, out var start)) throw new FormatException($"'{change.New}' is not a byte address");
        foreach (var item in items)
        {
            var addresses = item.Addresses.Where(a => a.IoType == type).ToList();
            if (addresses.Count == 0) continue;
            if (addresses.Count > 1) throw new InvalidOperationException($"it has {addresses.Count} {type} address ranges");
            CheckOld(change, HardwareText(addresses[0].StartAddress));
            return () => addresses[0].StartAddress = start;
        }
        throw new InvalidOperationException($"it has no {type} address");
    }

    private static Action IpAddressSetter(Node node, HardwareChange change)
    {
        var (address, mask) = HardwareYaml.ParseAddress(change.New!);
        if (change.Old != null)
        {
            var (oldAddress, oldMask) = HardwareYaml.ParseAddress(change.Old);
            if (HardwareText(node.GetAttribute("Address")) != oldAddress || HardwareText(node.GetAttribute("SubnetMask")) != oldMask)
                throw new InvalidOperationException($"the project has {node.GetAttribute("Address")} / {node.GetAttribute("SubnetMask")} instead");
        }
        return () =>
        {
            if (HardwareText(node.GetAttribute("SubnetMask")) != mask) node.SetAttribute("SubnetMask", mask);
            if (HardwareText(node.GetAttribute("Address")) != address) node.SetAttribute("Address", address);
        };
    }

    // The export only has a name that isn't generated from the device's name.
    private static Action DeviceNameSetter(Node node, HardwareChange change)
    {
        if (change.Old != null) CheckOld(change, HardwareText(node.GetAttribute("PnDeviceName")));
        return () =>
        {
            node.SetAttribute("PnDeviceNameAutoGeneration", change.New == null);
            if (change.New != null) node.SetAttribute("PnDeviceName", change.New);
        };
    }

    // A value found under the right name that differs from the export's is another one, or was
    // changed since.
    private static void CheckOld(HardwareChange change, string current)
    {
        if (change.Old != null && current != change.Old) throw new InvalidOperationException($"the project has '{current}' instead of '{change.Old}'");
    }

    // An attribute's value as the export writes it.
    private static string HardwareText(object? value) => value switch
    {
        null => "",
        DateTime time => time.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        MultilingualText text => text.Items.FirstOrDefault()?.Text ?? "",
        IFormattable number when !value.GetType().IsEnum => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static object ToAttribute(string text, object? current)
    {
        if (current is null or string) return text;
        var type = current.GetType();
        try
        {
            if (type.IsEnum)
            {
                var value = Enum.Parse(type, text);
                return Enum.IsDefined(type, value) ? value : throw new FormatException();
            }
            return current is DateTime ? DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or InvalidCastException)
        {
            throw new FormatException($"'{text}' is not a valid {type.Name}{(type.IsEnum ? $" ({string.Join(", ", Enum.GetNames(type))})" : "")}");
        }
    }
}
