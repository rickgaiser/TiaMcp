using System.Text.Json.Nodes;

namespace TiaMcp.Tests;

public class ScreenYamlTests
{
    private static readonly string[] Languages = { "en-US", "nl-NL" };

    private static Dictionary<string, string> Convert(string json, out IReadOnlyList<string> notes)
    {
        var result = ScreenYaml.FromJson((JsonObject)JsonNode.Parse(json)!, "Main", Languages, "en-US");
        notes = result.Notes;
        return result.Files.ToDictionary(f => f.Name, f => f.Content);
    }

    private static string MainOf(string item) =>
        Convert($$"""{"name":"Main","Width":800,"items":[{{item}}]}""", out _)["Main.screen.hmi.yml"].Replace("\r\n", "\n");

    [Fact]
    public void Screen_IsWrittenAsTiaPortalDoes()
    {
        var files = Convert("""
            {"name":"Main","BackColor":"#FFB6B6B6","Width":800,"items":[
              {"name":"Title","type":"Text","Left":10,"ForeColor":"#FF000000","Text":{"$text":{"en-US":"Pump","nl-NL":"Pomp\nlinks"}},
               "Font":{"$type":"HmiFontPart","Name":"Arial","Size":12,"Weight":"Bold","Italic":false,"Underline":true,"StrikeOut":false}}]}
            """, out var notes);

        Assert.Empty(notes);
        Assert.Equal("""
            #Version: 2.0
            #DirectExport

            Screens:
              Main:
                ObjectType: HmiScreen
                BackColor: 0xFFB6B6B6
                Width: 800
                Layers:
                  Layer_0:
                    ObjectType: HmiLayerPart
                    Items:
                      Title:
                        ObjectType: HmiTextItem
                        Left: 10
                        ForeColor: Black
                        Text: TextLibrary.Text_1
                        Font:
                          ObjectType: HmiFontPart
                          Description: FontLibrary.Font_1


            """.Replace("\r\n", "\n"), files["Main.screen.hmi.yml"].Replace("\r\n", "\n"));
        Assert.Contains("    Languages:\r\n    - en-US\r\n    - nl-NL\r\n    DefaultLanguage: en-US\r\n", files["Main.screen.TextLibrary.hmi.yml"]);
        Assert.Contains("        Text:\r\n        - Pump\r\n        - |-\r\n          Pomp\r\n          links\r\n", files["Main.screen.TextLibrary.hmi.yml"]);
        Assert.Contains("        - Arial;12;0;1;0;700\r\n", files["Main.screen.FontLibrary.hmi.yml"]);
        Assert.Equal(3, files.Count);
        Assert.Null(ScreenDocuments.Check("Main", "Main", files.Select(f => (f.Key, f.Value)).ToList()));
    }

    [Fact]
    public void TagDynamization_GetsAValueConverterWithTheStaticValueAsDefault()
    {
        var main = MainOf("""
            {"name":"Pipe","type":"Line","LineColor":"#FF00FF00","dynamizations":{"LineColor":{"type":"Tag","ReadOnly":true,"Tag":"Pump.state","ValueConverter":{"MappingTable":{"ConditionType":"Range","Entries":[
              {"type":"MappingTableEntryRange","From":1,"To":2,"Value":"#FFFF0000","AlternateValue":"#FF000000","Flashing":true,"FlashingRate":"Slow"}]}}}}}
            """);

        Assert.Contains("        ObjectType: HmiValueConverter\n        ConditionType: Range\n        Default AS Color: Lime\n", main);
        Assert.Contains("            From AS DInt: 1\n            To AS DInt: 2\n            Value AS Color: Red\n            Flashing: True\n            AlternateValue AS Color: Black\n            Rate: Slow\n", main);
        Assert.Contains("                Tag: Pump.state\n                Indirect: False\n                Direction: toTag\n                ValueConverter: ValueConverter\n                Property: LineColor\n", main);
    }

    [Fact]
    public void EntriesOfAnotherConditionType_AreLeftOut()
    {
        var main = MainOf("""
            {"name":"B","type":"Button","dynamizations":{"BackColor":{"type":"Tag","Tag":"Run","ValueConverter":{"Formula":"old","MappingTable":{"ConditionType":"Singlebit","Entries":[
              {"type":"MappingTableEntryRange","From":1,"To":1,"Value":"#FF00FF00"},
              {"type":"MappingTableEntryBitmask","BitDynamizationType":"SingleBit","Condition":1,"Value":"#FFFF0000"}]}}}}}
            """);
        Assert.DoesNotContain("HmiRangeValueConverterEntry", main);
        Assert.Contains("          Entry_0:\n            ObjectType: HmiBitValueConverterEntry\n            ConditionPattern: b1\n            Value AS Color: Red\n", main);
    }

    [Fact]
    public void FaceplateInterface_SaysWhatEachValueIs()
    {
        var main = MainOf("""
            {"name":"P1","type":"FaceplateContainer","ContainedType":"V1.0.2\\Pump","Interface":{"Data":{"$structureTag":"Pump1"},"Speed":{"$tag":"Pump1.speed"},
             "Right":{"$authorization":"Operate"},"Steps":{"$textList":"Steps"},"Kind":{"$dataType":"ULInt","Value":2},"Side":"L"}}
            """);

        Assert.Contains("ContainedType: Pump_V_1_0_2\n", main);
        Assert.Contains("ObjectType: HmiFaceplateStructureTagProperty\n                Tag: Pump1\n", main);
        Assert.Contains("ObjectType: HmiFaceplateTagProperty\n                Tag: Pump1.speed\n", main);
        Assert.Contains("Value: Default function right container for the device .Operate\n                DataType: Ref\n", main);
        Assert.Contains("Value: '@Default.Steps'\n                DataType: Ref\n", main);
        Assert.Contains("Value: 2\n                DataType: ULInt\n", main);
        Assert.Contains("Value: L\n                DataType: String\n", main);
    }

    [Fact]
    public void Scripts_GoToTheirModules()
    {
        var files = Convert("""
            {"name":"Main","items":[{"name":"1 Start","type":"Button","events":{
              "Down":{"ScriptCode":"\r\nHMIRuntime.Tags.SysFct.SetTagValue(\"Run\", 1);\r\n","Async":true,"GlobalDefinitionAreaScriptCode":"// [FunctionListModule]"},
              "Up":{"ScriptCode":"\r\n  let a = limit;\r\n","GlobalDefinitionAreaScriptCode":"const limit = 5;"}}}]}
            """, out _);

        var main = files["Main.screen.hmi.yml"];
        Assert.Contains("Script: VirtualEventModule.__Start_OnDown\r\n                ESOrigin: FunctionList\r\n", main);
        Assert.Contains("Script: VirtualEventModule.__Start_OnUp\r\n", main);
        var events = files["Main.screen.VirtualEventModule.hmi.js"];
        Assert.StartsWith("const limit = 5;\r\n\r\n/*<auto-generated>\r\n***End of Global definition area***\r\n", events);
        Assert.Contains("@functionList: *autogenerated*", events);
        Assert.Contains("export async function __Start_OnDown(item, x, y, modifiers, trigger) {\r\nHMIRuntime.Tags.SysFct.SetTagValue(\"Run\", 1);\r\n}\r\n", events);
        Assert.Contains("export function __Start_OnUp(item, x, y, modifiers, trigger) {\r\n  let a = limit;\r\n}\r\n", events);
        Assert.Contains("//Insert definitions for script dynamizations here", files["Main.screen.VirtualTriggerModule.hmi.js"]);
    }

    [Theory]
    [InlineData("#B2FFFF00", "Yellow 70%")]
    [InlineData("#B3FFFF00", "Yellow 70%")]
    [InlineData("#B3336699", "0xB3336699")]
    [InlineData("#FFFF00FF", "Magenta")]
    [InlineData("#00006CB7", "0x6CB7")]
    [InlineData("#FFD9D9D9", "0xFFD9D9D9")]
    public void Colors_AreNamedAsTiaPortalDoes(string value, string expected) =>
        Assert.Contains($"BackColor: {expected}\n", MainOf($$"""{"name":"R","type":"Rectangle","BackColor":"{{value}}"}"""));

    [Fact]
    public void CombinedFlags_AreANumber()
    {
        Assert.Contains("WindowFlags: 5\n", MainOf("""{"name":"W","type":"ScreenWindow","WindowFlags":"ShowCaption, AlwaysOnTop"}"""));
        Assert.Contains("WindowFlags: CanMove\n", MainOf("""{"name":"W","type":"ScreenWindow","WindowFlags":"CanMove"}"""));
    }

    [Theory]
    [InlineData("""{"type":"Script","ScriptCode":"return 1;","Trigger":{"Type":"T1s"}}""", "Property: Visible\n                Triggers:\n                  Trigger_0:\n                    ObjectType: HmiCyclicTrigger\n                    Cycle: T1s\n                    TriggerType: Cyclic\n")]
    [InlineData("""{"type":"Script","ScriptCode":"return 1;","Trigger":{"Type":"CustomCycle","CustomDuration":"T3s"}}""", "                    Cycle: T3s\n")]
    [InlineData("""{"type":"Script","ScriptCode":"return 1;","Trigger":{"Type":"Tags","Tags":["Run"]}}""", "                    ObjectType: HmiTagTrigger\n                    Tag: Run\n                    TriggerType: Tag\n")]
    [InlineData("""{"type":"Script","ScriptCode":"return 1;","Trigger":{"Type":"AutomaticTags"}}""", "                TagTriggerMode: Automatic\n                Property: Visible\n")]
    [InlineData("""{"type":"ResourceList","ResourceList":"States","Tag":"Run"}""", "                ObjectType: HmiResourceListDynamic\n                ResourceList: '@Default.States'\n                Tag: Run\n                Property: Visible\n")]
    [InlineData("""{"type":"Flashing","Color":"#FFFF0000","AlternateColor":"#FF00FF00","FlashingCondition":"Always","FlashingRate":"Fast"}""", "                ObjectType: HmiFlashingDynamic\n                Value AS Color: Red\n                AlternateValue AS Color: Lime\n                FlashingCondition: Always\n                FlashingRate: Fast\n                Property: Visible\n")]
    public void OtherDynamizations_AreWrittenAsTiaPortalDoes(string dynamization, string expected) =>
        Assert.Contains(expected, MainOf("""{"name":"R","type":"Rectangle","dynamizations":{"Visible":""" + dynamization + "}}"));

    [Fact]
    public void PropertyEvent_NamesItsProperty() =>
        Assert.Contains("EventName: PropertyChange\n                Property: Width\n                Type: Script\n                Script: VirtualEventModule.R_Width_OnPropertyChanged\n",
            MainOf("""{"name":"R","type":"Rectangle","propertyEvents":{"Width:Change":"let a = 1;"}}"""));

    [Fact]
    public void BarElements_GetTheirFunctionBack()
    {
        var main = MainOf("""{"name":"W","type":"WebControl","ToolBar":{"$type":"HmiToolBarPart","Elements":[{"$type":"HmiControlBarButtonPart","Visible":true},{"$type":"HmiControlBarButtonPart","Visible":false},{"$type":"HmiControlBarTextBoxPart","Visible":true}]}}""");
        Assert.Matches("Elements_0:\n +ObjectType: HmiControlBarButtonPart\n +Visible: True\n +Mapping: Home\n", main);
        Assert.Contains("Mapping: Reload\n", main);
        Assert.Contains("Mapping: Address\n", main);
    }

    [Fact]
    public void WhatHasNoNotation_IsReported()
    {
        Convert("""{"name":"Main","items":[{"name":"R","type":"Rectangle","dynamizations":{"BackColor":{"type":"Expression"}}}]}""", out var notes);
        Assert.Contains("'R.BackColor'", Assert.Single(notes));
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("ends with one\n")]
    [InlineData("two\n\nparagraphs\n\n")]
    [InlineData("  indented\nfirst line")]
    public void TextBlocks_SurviveARoundTrip(string text)
    {
        var map = new YMap();
        var seq = new YSeq();
        seq.Items.Add(new YScalar(text, '|'));
        seq.Items.Add(new YScalar("next"));
        map.Set("Text", seq);
        var yaml = SimpleYaml.Emit(new SimpleYaml.Document("", map, "\r\n"));
        var read = (YSeq)SimpleYaml.Parse(yaml).Root.Get("Text")!;
        Assert.Equal(text, ((YScalar)read.Items[0]).Value);
        Assert.Equal("next", ((YScalar)read.Items[1]).Value);
    }
}
