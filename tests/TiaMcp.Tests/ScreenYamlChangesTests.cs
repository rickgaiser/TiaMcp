using System.Text.Json.Nodes;

namespace TiaMcp.Tests;

// Writing a screen's YAML to a TIA Portal without an import for it: read the files back, and
// work out what differs from the screen in the project.
public class ScreenYamlChangesTests
{
    private const string Screen = """
        {"name":"Main","Width":800,"items":[
          {"name":"Title","type":"Text","Left":10,"ForeColor":"#FF00FF00","Text":{"$text":{"en-US":"Pump","nl-NL":"Pomp"}},
           "Font":{"$type":"HmiFontPart","Name":"Arial","Size":12,"Weight":"Bold","Italic":false,"Underline":false,"StrikeOut":false}},
          {"name":"Start","type":"Button","Left":20,"BackColor":"#FFFF0000","Authorization":"Operate",
           "dynamizations":{"BackColor":{"type":"Tag","ReadOnly":true,"Tag":"Run","ValueConverter":{"MappingTable":{"ConditionType":"Singlebit","Entries":[
             {"type":"MappingTableEntryBitmask","BitDynamizationType":"SingleBit","Condition":1,"Value":"#FF00FF00","AlternateValue":"#FF000000","Flashing":false,"FlashingRate":"Medium"}]}}},
             "Visible":{"type":"Script","ScriptCode":"return true;","Trigger":{"Type":"Tags","Tags":["Run","Stop"]}}},
           "events":{"Down":{"ScriptCode":"\n  Start();\n","Async":true},"Up":"\n  Stop();\n"}},
          {"name":"Motor","type":"FaceplateContainer","ContainedType":"V1.0.2\\FP_Motor","Interface":{"State":{"$tag":"Motor1.state"},"Access":{"$authorization":"Operate"},"Count":3,"Back":"#FF0000FF"}},
          {"name":"Trend","type":"TrendControl","TrendAreas":[{"$type":"HmiTrendAreaPart","Name":"Area","SizeFactor":2,
             "Trends":[{"$type":"HmiTrendPart","Name":"Level","LineWidth":3}]}]},
          {"name":"Pipe","type":"Polyline","Points":[{"X":1,"Y":2},{"X":30,"Y":40}]}]}
        """;

    private static List<(string Name, string Content)> Files(string screen = Screen) =>
        ScreenYaml.FromJson((JsonObject)JsonNode.Parse(screen)!, "Main", new[] { "en-US", "nl-NL" }, "en-US").Files.ToList();

    private static List<(string Name, string Content)> Edited(string from, string to)
    {
        var files = Files();
        Assert.Contains(files, f => f.Content.Contains(from));
        return files.Select(f => (f.Name, f.Content.Replace(from, to))).ToList();
    }

    private static ScreenYaml.ChangeSet Changes(IReadOnlyCollection<(string, string)> files, Func<JsonObject, JsonObject?>? defaults = null) =>
        ScreenYaml.Changes(ScreenYaml.ToJson(files), ScreenYaml.ToJson(Files()), defaults ?? (_ => null));

    private static JsonObject OnlyItem(ScreenYaml.ChangeSet changes)
    {
        Assert.Empty(changes.Errors);
        Assert.Single(changes.Json);
        return (JsonObject)Assert.Single((JsonArray)changes.Json["items"]!)!;
    }

    private static void Same(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual?.ToJsonString() ?? "null")), actual?.ToJsonString());

    [Fact]
    public void Files_AreReadBack()
    {
        var items = (JsonArray)ScreenYaml.ToJson(Files())["items"]!;

        Same("""{"$type":"HmiFontPart","Name":"Arial","Size":"12","Italic":false,"Underline":false,"StrikeOut":false,"Weight":"Bold"}""", items[0]!["Font"]);
        Same("""{"$text":{"en-US":"Pump","nl-NL":"Pomp"}}""", items[0]!["Text"]);
        Assert.Equal("Operate", items[1]!["Authorization"]!.ToString());
        Same("""{"type":"Tag","Tag":"Run","UseIndirectAddressing":false,"ReadOnly":true,"$default":"#FFFF0000","ValueConverter":{"MappingTable":{"ConditionType":"Singlebit","Entries":[{"type":"MappingTableEntryBitmask","BitDynamizationType":"SingleBit","Condition":1,"Value":"#FF00FF00","Flashing":false,"AlternateValue":"#FF000000","FlashingRate":"Medium"}]}}}""",
            items[1]!["dynamizations"]!["BackColor"]);
        Same("""{"ScriptCode":"\r\nreturn true;\r\n","Async":false,"type":"Script","Trigger":{"Type":"Tags","Tags":["Run","Stop"]}}""", items[1]!["dynamizations"]!["Visible"]);
        Same("""{"ScriptCode":"\r\n  Start();\r\n","Async":true,"GlobalDefinitionAreaScriptCode":"// [FunctionListModule]"}""", items[1]!["events"]!["Down"]);
        Assert.Equal("V1.0.2\\FP_Motor", items[2]!["ContainedType"]!.ToString());
        Same("""{"State":"Motor1.state","Access":"Operate","Count":3,"Back":"#FF0000FF"}""", items[2]!["Interface"]);
        Same("""[{"X":1,"Y":2},{"X":30,"Y":40}]""", items[4]!["Points"]);
    }

    [Fact]
    public void UneditedFiles_GiveNoChanges()
    {
        var changes = Changes(Files());

        Same("""{"items":[]}""", changes.Json);
        Assert.Empty(changes.Notes);
        Assert.Empty(changes.Errors);
    }

    [Theory]
    [InlineData("Left: 20", "Left: 25", """{"Left":"25","name":"Start"}""")]
    [InlineData("- Pomp", "- Pompje", """{"Text":{"$text":{"en-US":"Pump","nl-NL":"Pompje"}},"name":"Title"}""")]
    [InlineData("Arial;12;", "Arial;14;", """{"Font":{"Size":"14"},"name":"Title"}""")]
    [InlineData("Tag: Run\r\n                Indirect", "Tag: Run2\r\n                Indirect", """{"dynamizations":{"BackColor":{"Tag":"Run2","type":"Tag"}},"name":"Start"}""")]
    [InlineData("  Start();", "  Go();", """{"events":{"Down":{"ScriptCode":"\r\n  Go();\r\n"}},"name":"Start"}""")]
    [InlineData("Tag: Motor1.state", "Tag: Motor2.state", """{"Interface":{"State":"Motor2.state"},"name":"Motor"}""")]
    [InlineData("Default AS Color: Red", "Default AS Color: Blue", """{"BackColor":"#FF0000FF","name":"Start"}""")]
    [InlineData("- 30,40", "- 30,50", """{"Points":[{"X":1,"Y":2},{"X":30,"Y":50}],"name":"Pipe"}""")]
    public void AnEdit_IsTheOnlyChange(string from, string to, string expected)
    {
        var changes = Changes(Edited(from, to));

        Same(expected, OnlyItem(changes));
        Assert.Empty(changes.Notes);
    }

    [Fact]
    public void ARemovedProperty_GoesBackToItsDefault()
    {
        var files = Edited("            ForeColor: Lime\r\n", "");

        Same("""{"ForeColor":"#FF000000","name":"Title"}""", OnlyItem(Changes(files, _ => new JsonObject { ["ForeColor"] = "#FF000000" })));
        var unknown = Changes(files);
        Assert.Empty((JsonArray)unknown.Json["items"]!);
        Assert.Contains("ForeColor", Assert.Single(unknown.Notes));
    }

    [Fact]
    public void AValueAtItsDefault_IsNoChange()
    {
        var changes = Changes(Edited("            Left: 20\r\n", "            Left: 20\r\n            TabIndex: 0\r\n            ForeColor: White\r\n            Visible: True\r\n"),
            _ => new JsonObject { ["TabIndex"] = 0, ["ForeColor"] = "#FFFFFFFF", ["Visible"] = true });

        Assert.Empty((JsonArray)changes.Json["items"]!);
    }

    [Fact]
    public void ARemovedDynamizationAndEvent_AreDeleted()
    {
        const string without = """{"name":"Main","Width":800,"items":[{"name":"Start","type":"Button","Left":20,"BackColor":"#FFFF0000","Authorization":"Operate"}]}""";
        var item = OnlyItem(ScreenYaml.Changes(ScreenYaml.ToJson(Files(without)), ScreenYaml.ToJson(Files()), _ => null));

        Same("""{"dynamizations":{"BackColor":null,"Visible":null},"events":{"Down":null,"Up":null},"name":"Start"}""", item);
    }

    [Fact]
    public void AListElement_GetsTheDefaultOfWhatTheFileLeavesOut()
    {
        var item = OnlyItem(Changes(Edited("                    LineWidth: 3\r\n", "")));

        Assert.Equal("1", item["TrendAreas"]![0]!["Trends"]![0]!["LineWidth"]!.ToString());
    }

    [Fact]
    public void ANewItem_IsWrittenAsAWhole_ButNotInAGroup()
    {
        const string layers = "    Layers:\r\n      Layer_0:\r\n        ObjectType: HmiLayerPart\r\n        Items:\r\n";
        const string item = "          Lamp:\r\n            ObjectType: HmiCircle\r\n            Radius: 5\r\n            BackColor: Yellow 70%\r\n";
        var below = Changes(Edited(layers, layers + item));
        Same("""{"name":"Lamp","type":"Circle","Radius":"5","BackColor":"Yellow 70%"}""", OnlyItem(below));
        Assert.Contains("order", Assert.Single(below.Notes));

        var grouped = layers + "          Group_1:\r\n            ObjectType: HmiGroup\r\n            Items:\r\n              Lamp:\r\n                ObjectType: HmiCircle\r\n";
        Assert.Contains("Group_1", Assert.Single(Changes(Edited(layers, grouped)).Errors));
    }

    [Fact]
    public void WhatOpennessHasNoNameFor_IsLeftOutWithANote()
    {
        var font = Changes(Edited("Arial;12;", "Tahoma;12;"));

        Assert.Empty((JsonArray)font.Json["items"]!);
        Assert.Contains("Tahoma", Assert.Single(font.Notes));
    }

    [Fact]
    public void AMissingReference_IsRefused()
    {
        Assert.Contains("Text_1", Assert.Throws<FormatException>(() => ScreenYaml.ToJson(Files().Where(f => !f.Name.Contains("TextLibrary")).ToList())).Message);
        Assert.Contains("Start_OnDown", Assert.Throws<FormatException>(() => ScreenYaml.ToJson(Edited("function Start_OnDown", "function Other"))).Message);
    }

    [Theory]
    [InlineData("Lime", "#FF00FF00")]
    [InlineData("Yellow 70%", "#B2FFFF00")]
    [InlineData("0xB3FFFF00", "#B3FFFF00")]
    [InlineData("#ff000000", "#FF000000")]
    [InlineData("Pump", null)]
    public void Colors_AreReadAsTheFilesWriteThem(string text, string? expected) => Assert.Equal(expected, ScreenYaml.ParseColor(text));
}
