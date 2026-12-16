namespace TiaMcp.Tests;

public sealed class ScreenDocumentsTests
{
    private const string Main = """
        #Version: 2.0
        #DirectExport

        Screens:
          Overview:
            ObjectType: HmiScreen
            ScriptModules:
              VirtualEventModule:
                ObjectType: HmiScriptModule
                ScriptFile: Overview.screen.VirtualEventModule.hmi.js
            Layers:
              Layer_0:
                Items:
                  Level:
                    ObjectType: HmiIOField
                    Dynamics:
                      ProcessValue:
                        ObjectType: HmiTagDynamic
                        Tag: Tank1.Level
                  User:
                    ObjectType: HmiText
                    Dynamics:
                      Text:
                        Tag: '@UserName'
                  Pump:
                    .CustomProperties:
                      .Motor:
                        Tag: ''
                      .Spare:
                        Tag: 'It''s: spare'
                      .Again:
                        Tag: tank1.level
        """;

    private static (string, string)[] Files(string main = Main, string stem = "Overview") =>
        new[] { (stem + ".screen.hmi.yml", main), (stem + ".screen.VirtualEventModule.hmi.js", "//") };

    [Theory]
    [InlineData("Overview.screen.hmi.yml", true)]
    [InlineData("01 - Tank a.b.screen.TextLibrary.hmi.yml", true)]
    [InlineData("Overview.screen.VirtualEventModule.hmi.js", true)]
    [InlineData("Overview.json", false)]
    [InlineData("Overview.js", false)]
    [InlineData("TextLists.hmi.yml", false)]
    public void IsScreenFile_AndItsFormat(string fileName, bool expected)
    {
        Assert.Equal(expected, ScreenDocuments.IsScreenFile(fileName));
        Assert.Equal(expected, SourceTreeManifest.FormatOf("HMI_1/Screens/Overview/" + fileName) == SourceFormat.HmiYml);
    }

    [Fact]
    public void BelongsTo_TellsNamesWithDotsApart()
    {
        Assert.True(ScreenDocuments.BelongsTo("a.b.screen.hmi.yml", "a.b"));
        Assert.False(ScreenDocuments.BelongsTo("a.b.screen.hmi.yml", "a"));
        Assert.False(ScreenDocuments.BelongsTo("a.screen.hmi.yml", "a.b"));
    }

    [Fact]
    public void Tags_AreUnquotedOnce_WithoutEmptyAndSystemTags()
    {
        Assert.Equal(new[] { "Tank1.Level", "It's: spare" }, ScreenDocuments.Tags(Main));
        Assert.Equal(ScreenDocuments.Tags(Main), ScreenDocuments.Tags(Main.Replace("\r\n", "\n").Replace("\n", "\r\n")));
    }

    [Fact]
    public void TagCandidates_LongestFirst() =>
        Assert.Equal(new[] { "A.b[1].c", "A.b[1]", "A.b", "A" }, ScreenDocuments.TagCandidates("A.b[1].c"));

    [Fact]
    public void Properties_LeaveOutStructureAndInterface()
    {
        var main = """
            Screens:
              Overview:
                ObjectType: HmiScreen
                Width: 1920
                Layers:
                  Layer_0:
                    ObjectType: HmiLayerPart
                    Items:
                      'Pump: 1':
                        ObjectType: HmiFaceplateContainer
                        ToolTip AS String: x
                        .CustomProperties:
                          .Motor:
                            Tag: Motor_1
                      Box:
                        ObjectType: HmiRectangle
                        Font:
                          ObjectType: HmiFontPart
                          Size: 12
                        Colour: Red
            """;
        Assert.Equal(new[]
        {
            ("Overview", "HmiScreen", "Width"), ("Pump: 1", "HmiFaceplateContainer", "ToolTip"),
            ("Box", "HmiRectangle", "Font"), ("Box", "HmiRectangle", "Colour"), ("Font", "HmiFontPart", "Size"),
        }, ScreenDocuments.Properties(main));
    }

    [Fact]
    public void FindSyntaxError_NamesTheLine()
    {
        Assert.Null(ScreenDocuments.FindSyntaxError(Main));
        Assert.StartsWith("line 3:", ScreenDocuments.FindSyntaxError("Screens:\n  Overview:\n    Width: [1920\n"));
    }

    [Fact]
    public void Check_AcceptsAnExport() => Assert.Null(ScreenDocuments.Check("Overview", "Overview", Files()));

    [Fact]
    public void Check_RefusesAnotherScreensName()
    {
        // A copy whose files were renamed, but not the screen in it: the import would overwrite 'Overview'.
        var main = Main.Replace("ScriptFile: Overview", "ScriptFile: Copy");
        Assert.Contains("holds screen 'Overview', not 'Copy'", ScreenDocuments.Check("Copy", "Copy", Files(main, "Copy")));
    }

    [Fact]
    public void Check_RefusesAMissingScriptFile()
    {
        var main = Main.Replace("  Overview:", "  Copy:");
        Assert.Contains("'Overview.screen.VirtualEventModule.hmi.js'", ScreenDocuments.Check("Copy", "Copy", Files(main, "Copy")));
    }

    [Fact]
    public void Check_RefusesNoMainFile_NoScreen_AndTwoScreens()
    {
        Assert.Contains("no Overview.screen.hmi.yml", ScreenDocuments.Check("Overview", "Overview", new[] { ("x", "") }));
        Assert.Contains("none", ScreenDocuments.Check("Overview", "Overview", Files("Screens:\n")));
        Assert.Contains("'A', 'B'", ScreenDocuments.Check("Overview", "Overview", Files("Screens:\n  A:\n    Width: 1\n  B:\n    Width: 1\n")));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Normalize_TakesBackTheBlankLinesAnImportAdds(string nl)
    {
        var exported = "export function A() {\n  f();\n\n}\n\nexport function B() {\n  if (x) {\n\n\n  }\n}\n".Replace("\n", nl);
        var grown = exported.Replace($"f();{nl}{nl}}}", $"f();{nl}{nl}{nl}{nl}}}");
        Assert.NotEqual(exported, grown);
        Assert.Equal(exported, ScreenDocuments.Normalize("A.screen.VirtualEventModule.hmi.js", grown));
        Assert.Equal(exported, ScreenDocuments.Normalize("A.screen.VirtualEventModule.hmi.js", exported));
        Assert.Equal(grown, ScreenDocuments.Normalize("A.screen.hmi.yml", grown));
    }
}
