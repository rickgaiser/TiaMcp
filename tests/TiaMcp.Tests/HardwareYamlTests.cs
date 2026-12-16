using System;
using System.Linq;

namespace TiaMcp.Tests;

public class HardwareYamlTests
{
    // The shape of a TIA Portal V21.1 hardware export: a PLC and a GSD device in one IO system.
    private const string Export = """
        Devices:
        - Name: 'S71500ET200MPstation_1'
          Modules:
          - Name: 'PLC_1'
            Slot: 1
            TypeIdentifier:
              OrderNumber: '6ES7 515-2AN03-0AB0'
              Version: 'V4.0'
            Interfaces:
            - Name: 'PROFINETinterface_1'
              Label: 'X1'
              Addresses:
              - Type: 'IPv4'
                Address: '192.168.0.1/24'
              Parameters:
                Comment: ""
                PnSendClock: 1000000
            Ports:
            - Name: 'Port_1'
              Label: 'X1 P1R'
              Parameters:
                PortActivation: True
            - Name: 'Port_1_1'
              Label: 'X2 P1'
              Parameters:
                PortActivation: True
            Parameters:
              Comment: ""
              CycleCommunicationLoad: 20
            Submodules:
            - Name: 'CPUdisplay_1'
              Slot: 3
              Parameters:
                DisplayUpdateInterval: 5
        - Name: 'Mixer'
          Modules:
          - Name: 'Mixer-IO'
            Slot: 0
            TypeIdentifier:
              FileName: 'GSDML-V2.3-EXAMPLE-MIXER.XML'
              GsdId: 'DAP_1'
              GsdType: 'DAP'
            Interfaces:
            - Name: 'PN-IO'
              Label: 'X1'
              Addresses:
              - Type: 'IPv4'
                Address: '192.168.0.2/24'
              - Type: 'Profinet'
                ProfinetDeviceName: 'mixer-01'
          - Name: '32Bytein'
            Slot: 2
            TypeIdentifier:
              FileName: 'GSDML-V2.3-EXAMPLE-MIXER.XML'
              GsdId: '32bytein'
              GsdType: 'M'
            Submodules:
            - Name: '32Bytein_1'
              Slot: 0
              IoConfiguration:
                InputAddress: '256'
        SimaticSubnets:
        - Name: 'PNIE_1'
          S7SubnetId: 'ABCD-1'
          Type: 'Ethernet'
          Interfaces:
          - Ref: 'S71500ET200MPstation_1/PLC_1/PROFINETinterface_1'
          - Ref: 'Mixer/Mixer-IO/PN-IO'
        IoSystems:
        - Name: 'PROFINETIO-System'
          Type: 'Ethernet'
          ControllerInterfaces:
          - Ref: 'S71500ET200MPstation_1/PLC_1/PROFINETinterface_1'
            Parameters: {}
          DeviceInterfaces:
          - Ref: 'Mixer/Mixer-IO/PN-IO'
            Parameters:
              PnDeviceNumber: 1
          Parameters:
            Number: 100

        """;

    private const string Lock = """
        {
          "Version": 1,
          "TiaImExEntries": [
            { "Ref": "S71500ET200MPstation_1", "Parameters": { "Name": "S71500/ET200MP station_1" } },
            { "Ref": "S71500ET200MPstation_1/PLC_1", "Parameters": { "Name": "PLC_1" } },
            { "Ref": "S71500ET200MPstation_1/PLC_1/PROFINETinterface_1", "Parameters": { "Name": "PROFINET interface_1" } },
            { "Ref": "S71500ET200MPstation_1/PLC_1/Port_1_1", "Parameters": { "Name": "Port_1" } },
            { "Ref": "Mixer/32Bytein", "Parameters": { "Name": "32 Byte in" } },
            { "Ref": "Mixer/32Bytein/32Bytein_1", "Parameters": { "Name": "32 Byte in" } },
            { "Ref": "PROFINETIO-System", "Parameters": { "Name": "PROFINET IO-System" } }
          ]
        }
        """;

    private static HardwareDiff Edit(string from, string to)
    {
        Assert.Contains(from, Export);
        return HardwareYaml.Compare(Export, Lock, Export.Replace(from, to));
    }

    private static HardwareChange OneChange(string from, string to)
    {
        var diff = Edit(from, to);
        Assert.Empty(diff.Refused);
        return Assert.Single(diff.Changes);
    }

    [Fact]
    public void AnUnchangedFileHasNoChanges()
    {
        var diff = HardwareYaml.Compare(Export, Lock, Export.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Refused);
    }

    [Fact]
    public void QuotingIsNoChange()
    {
        var diff = Edit("CycleCommunicationLoad: 20", "CycleCommunicationLoad: '20'");
        Assert.Empty(diff.Changes);
        Assert.Empty(diff.Refused);
    }

    [Fact]
    public void AModuleParameterHasTiaPortalsNames()
    {
        var change = OneChange("CycleCommunicationLoad: 20", "CycleCommunicationLoad: 30");
        Assert.Equal((HardwareNodeKind.Module, HardwareValueKind.Parameter, "CycleCommunicationLoad", "20", "30"), (change.Node.Kind, change.Kind, change.Key, change.Old, change.New));
        Assert.Equal(("S71500/ET200MP station_1", "PLC_1", 1), (change.Node.Device, change.Node.Module, change.Node.ModuleSlot));
        Assert.Equal("S71500ET200MPstation_1/PLC_1: CycleCommunicationLoad '20' -> '30'", change.Describe());
    }

    [Fact]
    public void APortKeepsItsLabelToTellItFromOneWithTheSameName()
    {
        var change = OneChange("""
                  Label: 'X2 P1'
                  Parameters:
                    PortActivation: True
            """, """
                  Label: 'X2 P1'
                  Parameters:
                    PortActivation: False
            """);
        Assert.Equal((HardwareNodeKind.Port, "Port_1", "X2 P1"), (change.Node.Kind, change.Node.Item, change.Node.Label));
    }

    [Fact]
    public void AddressesAreChanges()
    {
        var ip = OneChange("192.168.0.1/24", "192.168.0.9/16");
        Assert.Equal((HardwareNodeKind.Interface, HardwareValueKind.IPv4Address, "192.168.0.9/16", "PROFINET interface_1"), (ip.Node.Kind, ip.Kind, ip.New, ip.Node.Item));
        var name = OneChange("'mixer-01'", "'mixer-02'");
        Assert.Equal((HardwareValueKind.ProfinetDeviceName, "mixer-01", "mixer-02"), (name.Kind, name.Old, name.New));
        var io = OneChange("InputAddress: '256'", "InputAddress: '512'");
        Assert.Equal((HardwareNodeKind.Submodule, HardwareValueKind.InputAddress, "512", "32 Byte in", "32 Byte in", 2, 0), (io.Node.Kind, io.Kind, io.New, io.Node.Module, io.Node.Item, io.Node.ModuleSlot, io.Node.ItemSlot));
    }

    [Fact]
    public void AProfinetNameCanBeAddedAndTakenOut()
    {
        const string entry = """
                  - Type: 'Profinet'
                    ProfinetDeviceName: 'mixer-01'

            """;
        Assert.Contains(entry, Export);
        var removed = Assert.Single(HardwareYaml.Compare(Export, Lock, Export.Replace(entry, "")).Changes);
        Assert.Equal((HardwareValueKind.ProfinetDeviceName, "mixer-01", null), (removed.Kind, removed.Old, removed.New));
        var added = Assert.Single(HardwareYaml.Compare(Export.Replace(entry, ""), Lock, Export).Changes);
        Assert.Equal((HardwareValueKind.ProfinetDeviceName, null, "mixer-01"), (added.Kind, added.Old, added.New));
    }

    [Fact]
    public void AnIoDeviceParameterBelongsToItsInterface()
    {
        var change = OneChange("PnDeviceNumber: 1", "PnDeviceNumber: 7");
        Assert.Equal((HardwareNodeKind.IoDevice, "Mixer", "Mixer-IO", "PN-IO"), (change.Node.Kind, change.Node.Device, change.Node.Module, change.Node.Item));
        var system = OneChange("Number: 100", "Number: 101");
        Assert.Equal((HardwareNodeKind.IoSystem, "PROFINET IO-System"), (system.Node.Kind, system.Node.Item));
    }

    [Fact]
    public void AnAddedParameterHasNoOldValue() =>
        Assert.Null(OneChange("CycleCommunicationLoad: 20", "CycleCommunicationLoad: 20\n      CycleMinimumCycleTime: 1").Old);

    [Theory]
    [InlineData("- Name: 'Mixer'", "- Name: 'Blender'", "device 'Blender' is not in the project")]
    [InlineData("- Name: 'Mixer'", "- Name: 'Blender'", "device 'Mixer' is missing from the file")]
    [InlineData("'6ES7 515-2AN03-0AB0'", "'6ES7 516-3AN02-0AB0'", "S71500ET200MPstation_1/PLC_1: TypeIdentifier can't be changed here")]
    [InlineData("Slot: 2", "Slot: 3", "Mixer/32Bytein: Slot can't be changed here")]
    [InlineData("      CycleCommunicationLoad: 20", "", "Parameters/CycleCommunicationLoad is missing from the file")]
    [InlineData("  - Ref: 'Mixer/Mixer-IO/PN-IO'\nIoSystems:", "IoSystems:", "interface in subnet 'PNIE_1' 'Mixer/Mixer-IO/PN-IO' is missing from the file")]
    [InlineData("'192.168.0.1/24'", "'192.168.0.1'", "is not an IPv4 address with the length of its subnet mask")]
    [InlineData("SimaticSubnets:", "Stations: 'x'\nSimaticSubnets:", "'Stations' is not a section")]
    public void WhatIsNoValueIsRefused(string from, string to, string expected)
    {
        var diff = Edit(from, to);
        Assert.Contains(diff.Refused, r => r.Contains(expected));
        Assert.Empty(diff.Changes);
    }

    [Fact]
    public void ValuesListsEveryValue()
    {
        var values = HardwareYaml.Values(Export, Lock);
        Assert.Equal(13, values.Count);
        Assert.Contains(values, v => v.Kind == HardwareValueKind.IPv4Address && v.Value == "192.168.0.2/24" && v.Node.Device == "Mixer");
    }

    [Theory]
    [InlineData("192.168.0.1/24", "192.168.0.1", "255.255.255.0")]
    [InlineData("10.0.0.1/22", "10.0.0.1", "255.255.252.0")]
    [InlineData("10.0.0.1/32", "10.0.0.1", "255.255.255.255")]
    public void AnAddressHasItsMask(string text, string address, string mask) => Assert.Equal((address, mask), HardwareYaml.ParseAddress(text));

    [Theory]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.0/24")]
    [InlineData("192.168.0.300/24")]
    [InlineData("192.168.0.1/33")]
    [InlineData("192.168.00.1/24")]
    public void ABadAddressIsRefused(string text) => Assert.Throws<FormatException>(() => HardwareYaml.ParseAddress(text));

    [Fact]
    public void SkippedDevicesAreListedWithTheModulesThatCauseIt()
    {
        var messages = new[]
        {
            "Processing device 'S71500/ET200MP station_1'.",
            "Data for the module 'PLC_1' has been processed.",
            "Processing device 'Panel_1'.",
            "Module 'Panel_1', '6AV2 128-3UB06-0AXx' is currently not supported. It will not be imported or exported.",
            // A module with the name of a device: still part of Panel_1.
            "Data for the module 'Drive_1' has been processed.",
            "Device 'Panel_1' skipped. It contains modules that are currently not supported.",
            "Processing device 'Drive_1'.",
            "Device 'Drive_1' skipped. The network interface type is not supported.",
            "Processing device 'Mixer'.",
        };
        var skipped = HardwareYaml.Skipped(new[] { "S71500/ET200MP station_1", "Panel_1", "Drive_1", "Mixer" }, Export, Lock, messages);
        Assert.Equal(new[] { "Panel_1", "Drive_1" }, skipped.Select(d => d.Name));
        var text = HardwareYaml.FormatSkipped(skipped, 4);
        Assert.Contains("2 of the project's 4 devices", text);
        Assert.Contains("Panel_1: not supported: 6AV2 128-3UB06-0AXx", text);
        Assert.Contains("Drive_1: Device 'Drive_1' skipped. The network interface type is not supported.", text);
    }

    [Fact]
    public void ItsFilesAreOfOneFormat()
    {
        Assert.Equal(SourceFormat.Yml, SourceTreeManifest.FormatOf("Devices & networks/Hardware.yml"));
        Assert.Equal(SourceFormat.Yml, SourceTreeManifest.FormatOf("Devices & networks/Hardware.tia.lock.json"));
        Assert.Equal(SourceFormat.Yml, SourceTreeManifest.FormatOf("Devices & networks/Hardware.skipped.txt"));
        Assert.True(SourceTreeManifest.IsReadOnlyCompanion("Devices & networks/Hardware.tia.lock.json"));
        Assert.True(SourceTreeManifest.IsReadOnlyCompanion("Devices & networks/Hardware.skipped.txt"));
        Assert.False(SourceTreeManifest.IsReadOnlyCompanion("Devices & networks/Hardware.yml"));
    }
}
