using System.IO;

namespace TiaMcp.Tests;

public class ScreenYamlClassicTests
{
    private const string Button = """
        <Hmi.Screen.Button ID="1" CompositionName="ScreenItems"><AttributeList><BackColor>255, 0, 0</BackColor><Enabled>true</Enabled><ForeColor>1, 2, 3</ForeColor><ObjectName>Start</ObjectName><Top>5</Top></AttributeList>
          <LinkList><PictureOn TargetID="@OpenLink"><Name>Motor</Name></PictureOn></LinkList>
          <ObjectList>
            <Hmi.Event.Event ID="2" CompositionName="Events"><AttributeList><Name>Press</Name></AttributeList><ObjectList>
              <Hmi.Event.FunctionListEventHandler ID="3" CompositionName="EventHandler"><ObjectList>
                <Hmi.Event.FunctionListEntry ID="4" CompositionName="FunctionListEntries"><AttributeList><Name>SetTag</Name><Type>SystemFunction</Type></AttributeList><ObjectList>
                  <Hmi.Event.FunctionListEntryParameter ID="5" CompositionName="Parameters"><AttributeList><Name>Tag</Name></AttributeList><LinkList><Value TargetID="@OpenLink"><Name>Pump.run</Name></Value></LinkList></Hmi.Event.FunctionListEntryParameter>
                  <Hmi.Event.FunctionListEntryParameter ID="6" CompositionName="Parameters"><AttributeList><Name>Value</Name><Value Type="System.Double">10</Value></AttributeList></Hmi.Event.FunctionListEntryParameter>
                </ObjectList></Hmi.Event.FunctionListEntry>
                <Hmi.Event.FunctionListEntry ID="7" CompositionName="FunctionListEntries"><AttributeList><Name>SetTag</Name><Type>SystemFunction</Type></AttributeList><ObjectList>
                  <Hmi.Event.FunctionListEntryParameter ID="8" CompositionName="Parameters"><AttributeList><Name>Screen</Name></AttributeList><LinkList><Value TargetID="#0" /></LinkList></Hmi.Event.FunctionListEntryParameter>
                  <Hmi.Event.FunctionListEntryParameter ID="9" CompositionName="Parameters"><AttributeList><Name>Nothing</Name></AttributeList></Hmi.Event.FunctionListEntryParameter>
                </ObjectList></Hmi.Event.FunctionListEntry>
              </ObjectList></Hmi.Event.FunctionListEventHandler></ObjectList></Hmi.Event.Event>
            <Hmi.Globalization.MultiLingualFont ID="A" CompositionName="Font"><ObjectList>
              <Hmi.Globalization.FontItem ID="B" CompositionName="Items"><AttributeList><Culture>nl-NL</Culture><FontFamily>Tahoma</FontFamily><FontSize>13</FontSize><FontStyle>Bold</FontStyle></AttributeList></Hmi.Globalization.FontItem>
              <Hmi.Globalization.FontItem ID="C" CompositionName="Items"><AttributeList><Culture>en-US</Culture><FontFamily>Tahoma</FontFamily><FontSize>12</FontSize><FontStyle>Regular</FontStyle></AttributeList></Hmi.Globalization.FontItem></ObjectList></Hmi.Globalization.MultiLingualFont>
            <MultilingualText ID="D" CompositionName="HelpText"><ObjectList>
              <MultilingualTextItem ID="E" CompositionName="Items"><AttributeList><Culture>en-US</Culture><Text /></AttributeList></MultilingualTextItem>
              <MultilingualTextItem ID="F" CompositionName="Items"><AttributeList><Culture>nl-NL</Culture><Text /></AttributeList></MultilingualTextItem></ObjectList></MultilingualText>
            <MultilingualText ID="10" CompositionName="TextOff"><ObjectList>
              <MultilingualTextItem ID="11" CompositionName="Items"><AttributeList><Culture>en-US</Culture><Text><body><p>Start<br />pump </p></body></Text></AttributeList></MultilingualTextItem>
              <MultilingualTextItem ID="12" CompositionName="Items"><AttributeList><Culture>nl-NL</Culture><Text><body><p /></body></Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText>
          </ObjectList></Hmi.Screen.Button>
        """;

    private static string Screen(string items) => $"""
        <Document><Engineering version="V21" /><Hmi.Screen.Screen ID="0"><AttributeList><Height>800</Height><Name>Main</Name><Number>7</Number></AttributeList>
          <LinkList><Template TargetID="@OpenLink"><Name>Base</Name></Template></LinkList>
          <ObjectList><Hmi.Screen.ScreenLayer ID="20" CompositionName="Layers"><AttributeList><Index>0</Index><Name /></AttributeList><ObjectList>{items}</ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen></Document>
        """;

    private static Dictionary<string, string> Files(string xml) =>
        ScreenYaml.FromXml(xml, "Main").Files.ToDictionary(f => f.Name, f => f.Content.Replace("\r\n", "\n"));

    private static string Xml(Dictionary<string, string> files) => ScreenYaml.ToXml(files.Select(f => (f.Key, f.Value)).ToList());

    private static Dictionary<string, string> Edited(string from, string to)
    {
        var files = Files(Screen(Button));
        Assert.Contains(from, files["Main.screen.hmi.yml"]);
        files["Main.screen.hmi.yml"] = files["Main.screen.hmi.yml"].Replace(from, to);
        return files;
    }

    private static string Item(string attributes = "", string objects = "", string type = "Hmi.Screen.TextField") =>
        $"""<{type} ID="30" CompositionName="ScreenItems"><AttributeList>{attributes}<ObjectName>A</ObjectName></AttributeList>{(objects == "" ? "" : $"<ObjectList>{objects}</ObjectList>")}</{type}>""";

    private static string Text(string content) =>
        $"""<MultilingualText ID="31" CompositionName="Text"><ObjectList><MultilingualTextItem ID="32" CompositionName="Items"><AttributeList><Culture>en-US</Culture><Text>{content}</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText>""";

    [Fact]
    public void Screen_IsWrittenInTheUnifiedStyle()
    {
        var files = Files(Screen(Button));
        Assert.Equal("""
            #Version: 1.0
            #Classic WinCC, made from the Openness XML

            Engineering: V21
            Screens:
              Main:
                ObjectType: Hmi.Screen.Screen
                Height: 800
                Number: 7
                Template: Base
                Layers:
                  Layer_0:
                    Index: 0
                    Name: ''
                    ScreenItems:
                      Start:
                        ObjectType: Hmi.Screen.Button
                        BackColor: Red
                        Enabled: True
                        ForeColor: 0xFF010203
                        Top: 5
                        PictureOn: Motor
                        Events:
                          Press:
                            EventHandler:
                              FunctionListEntries:
                                SetTag:
                                  Type: SystemFunction
                                  Parameters:
                                    Tag AS Link: Pump.run
                                    Value AS Double: 10
                                Entry_0:
                                  Name: SetTag
                                  Type: SystemFunction
                                  Parameters:
                                    Screen AS Ref: '@Screen'
                                    Nothing: {}
                        Font: FontLibrary.Font_1
                        HelpText: ''
                        TextOff: TextLibrary.Text_1

            """.Replace("\r\n", "\n"), files["Main.screen.hmi.yml"]);
        Assert.Contains("    - nl-NL\n    - en-US\n    Entries:\n      Font_1:\n        FontDescription:\n        - Tahoma;13;Bold\n        - Tahoma;12;Regular\n", files["Main.screen.FontLibrary.hmi.yml"]);
        Assert.Contains("      Text_1:\n        Text:\n        - |-\n          Start\n          pump \n        - ''\n", files["Main.screen.TextLibrary.hmi.yml"]);
        Assert.Null(ScreenDocuments.Check("Main", "Main", files.Select(f => (f.Key, f.Value)).ToList()));
    }

    [Fact]
    public void RoundTrip_GivesTheSameXml()
    {
        var xml = Xml(Files(Screen(Button)));
        Assert.Null(ScreenYaml.ClassicDifference(Screen(Button), xml));
        Assert.Contains("<Text><body><p>Start<br />pump </p></body></Text>", xml);
        Assert.Contains("<Value TargetID=\"#0\" />", xml);
    }

    [Theory]
    [InlineData("<Left>1</Left>", "")]
    [InlineData("<Title>TextLibrary.Text_1</Title>", "")]
    [InlineData("<Title>True</Title><Unit> x: #1</Unit>", "")]
    [InlineData("<Tag>a</Tag>", "")]
    [InlineData("<Limit Type=\"Siemens.Some.Enum\">a</Limit>", "")]
    [InlineData("<SegmentColoring>Entire</SegmentColoring>", "")]
    public void UnusualValues_SurviveTheRoundTrip(string attributes, string objects)
    {
        var xml = Screen(Item(attributes, objects));
        Assert.Null(ScreenYaml.ClassicDifference(xml, Xml(Files(xml))));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("<body><p>a</p><p>b</p></body>")]
    [InlineData("<body><p><b>a</b> &lt;b&gt;</p></body>")]
    [InlineData("<body><p>&lt;body&gt;</p></body>")]
    [InlineData("<body><p><br /><br />a<br /></p></body>")]
    public void Texts_SurviveTheRoundTrip(string content)
    {
        var xml = Screen(Item(objects: Text(content)));
        Assert.Contains($"<Text>{content}</Text>", Xml(Files(xml)));
    }

    [Fact]
    public void IndentationOfAFormattedXml_IsNotPartOfAText() =>
        Assert.Contains("<p><br />a</p>", Xml(Files(Screen(Item(objects: Text("<body><p>\n      <br />a</p></body>"))))));

    [Fact]
    public void ObjectsWithTheSameName_AreBothKept()
    {
        var xml = Screen(Item("<Left>1</Left>") + Item("<Left>2</Left>").Replace("\"30\"", "\"40\""));
        Assert.Null(ScreenYaml.ClassicDifference(xml, Xml(Files(xml))));
    }

    [Theory]
    [InlineData("<Left ReadOnly=\"true\">1</Left>", "")]
    [InlineData("", "<Hmi.Dynamic.Range ID=\"50\" CompositionName=\"RangeTag\" /><Hmi.Dynamic.Range ID=\"51\" CompositionName=\"RangeTag\" />")]
    public void WhatHasNoNotation_IsRefusedRatherThanLost(string attributes, string objects) =>
        Assert.Contains("read it as xml instead", Assert.Throws<FormatException>(() => ScreenYaml.FromXml(Screen(Item(attributes, objects)), "Main")).Message);

    [Theory]
    [InlineData("BackColor: Red", "BackColor: Red 50%", "can't be transparent")]
    [InlineData("TextLibrary.Text_1", "TextLibrary.Text_9", "no 'TextLibrary.Text_9'")]
    [InlineData("'@Screen'", "'@Screen/Layers/Layer_0/ScreenItems/Stop'", "ScreenItems/Stop")]
    [InlineData("Value AS Double: 10", "Value: 10", "Value AS Double")]
    [InlineData("ObjectType: Hmi.Screen.Button", "Left: 1", "has no ObjectType")]
    [InlineData("ObjectType: Hmi.Screen.Screen", "ObjectType: HmiScreen", "not a classic WinCC screen")]
    public void Mistakes_AreNamed(string from, string to, string message) =>
        Assert.Contains(message, Assert.Throws<FormatException>(() => Xml(Edited(from, to))).Message);

    [Fact]
    public void Edits_EndUpInTheXml()
    {
        var xml = Xml(Edited("BackColor: Red", "BackColor: 0xFF102030\n            Left: 12"));
        Assert.Contains("<BackColor>16, 32, 48</BackColor>", xml);
        Assert.Contains("<Left>12</Left><ObjectName>Start</ObjectName>", xml);
    }

    private static string Polyline => Screen(Item("<Color>0, 0, 0</Color><Height>10</Height><Left>5</Left><Points>\uFEFF&lt;Item&gt;5, 30&lt;/Item&gt;&lt;Item&gt;25, 20&lt;/Item&gt;</Points><Width>20</Width>", type: "Hmi.Screen.Polyline"));

    [Fact]
    public void AnObjectDrawnByPoints_HasNoPositionOfItsOwn()
    {
        var files = Files(Polyline);
        Assert.Contains("            Color: Black\n            Points:\n            - 5, 30\n            - 25, 20\n", files["Main.screen.hmi.yml"]);
        files["Main.screen.hmi.yml"] = files["Main.screen.hmi.yml"].Replace("- 25, 20", "- 45, 12");
        var xml = Xml(files);
        Assert.Contains("<Left>5</Left>", xml);
        Assert.Contains("<Top>12</Top><Width>40</Width>", xml);
        Assert.Contains("<Height>18</Height>", xml);
    }

    [Theory]
    [InlineData("Circle", "<Height>21</Height><Radius>10</Radius><Width>21</Width>", "Width: 21", "Width: 31\n            Height: 31", "<Radius>15</Radius>")]
    [InlineData("Ellipse", "<Height>20</Height><RadiusHeight>10</RadiusHeight><RadiusWidth>15</RadiusWidth><Width>30</Width>", "Width: 30", "Width: 40", "<RadiusWidth>20</RadiusWidth>")]
    public void ARadius_FollowsFromTheSize(string type, string attributes, string from, string to, string expected)
    {
        var files = Files(Screen(Item(attributes, type: "Hmi.Screen." + type)));
        Assert.DoesNotContain("Radius", files["Main.screen.hmi.yml"]);
        files["Main.screen.hmi.yml"] = files["Main.screen.hmi.yml"].Replace(to.Contains("Height") ? "            Height: 21\n" : "\0", "").Replace(from, to);
        Assert.Contains(expected, Xml(files));
    }

    [Fact]
    public void AContradictionInRawXml_IsFound()
    {
        Assert.Null(ScreenYaml.FindContradiction(Polyline));
        Assert.Contains("'A': Left is 6, but by its points it is 5", ScreenYaml.FindContradiction(Polyline.Replace("<Left>5<", "<Left>6<")));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("-1", "")]
    [InlineData("2,1,-1", "")]
    [InlineData("1,1,2", "")]
    [InlineData("2,3", "1")]
    [InlineData("1,5,3", "2,4")]
    public void GapsInTheTabOrder_TellOfObjectsThatAreNotExported(string numbers, string missing)
    {
        var xml = "<Document>" + string.Concat(numbers.Split(',').Select(n => $"<TabIndex>{n}</TabIndex>")) + "</Document>";
        Assert.Equal(missing, string.Join(",", ScreenYaml.MissingTabNumbers(xml)));
    }

    [Theory]
    [InlineData("Color: Black", "Color: Black\n            Left: 9", "Left is 9, but by its points it is 5")]
    [InlineData("- 25, 20", "- 25", "a point is written as")]
    public void MistakesInPoints_AreNamed(string from, string to, string message)
    {
        var files = Files(Polyline);
        files["Main.screen.hmi.yml"] = files["Main.screen.hmi.yml"].Replace(from, to);
        Assert.Contains(message, Assert.Throws<FormatException>(() => Xml(files)).Message);
    }

    [Fact]
    public void AReference_FollowsItsObject()
    {
        var xml = Xml(Edited("'@Screen'", "'@Screen/Layers/Layer_0/ScreenItems/Start'"));
        var id = System.Text.RegularExpressions.Regex.Match(xml, "<Hmi.Screen.Button ID=\"(\\w+)\"").Groups[1].Value;
        Assert.Contains($"<Value TargetID=\"#{id}\" />", xml);
    }

    // As ScreenRealSampleTests: real exports (Openness .xml of classic screens) outside the repository.
    [Fact]
    public void RealExports_SurviveTheRoundTrip()
    {
        var dir = Environment.GetEnvironmentVariable("TIAMCP_CLASSIC_SCREEN_SAMPLES");
        if (string.IsNullOrEmpty(dir)) return;
        var failures = new List<string>();
        foreach (var file in Directory.GetFiles(dir, "*.xml", SearchOption.AllDirectories))
        {
            var xml = File.ReadAllText(file);
            if (!System.Text.RegularExpressions.Regex.IsMatch(xml, @"<Hmi\.Screen\.(Screen|ScreenTemplate|ScreenPopup) ")) continue;
            try { ScreenYaml.FromXml(xml, "Screen"); }
            catch (FormatException ex) { failures.Add($"{file.Substring(dir.Length)}: {ex.Message}"); }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
