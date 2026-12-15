using System.IO;

namespace TiaMcp.Tests;

/// <summary>
/// Reads real screen exports (TIA Portal V21.1, '*.screen.hmi.yml' in any folder below it) from a folder
/// outside the repository, named by the TIAMCP_SCREEN_SAMPLES environment variable. Real exports
/// are customer data: never copy them into the repository. Without the variable this test does nothing.
/// </summary>
public class ScreenRealSampleTests
{
    [Fact]
    public void RealExports_AreReadWithoutErrors()
    {
        var dir = Environment.GetEnvironmentVariable("TIAMCP_SCREEN_SAMPLES");
        if (string.IsNullOrEmpty(dir)) return;
        Assert.True(Directory.Exists(dir), $"TIAMCP_SCREEN_SAMPLES '{dir}' does not exist.");

        var files = Directory.GetFiles(dir, "*" + ScreenDocuments.MainSuffix, SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        var failures = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            var name = file.Substring(dir.Length);
            if (ScreenDocuments.FindSyntaxError(text) is { } error) { failures.Add($"{name}: {error}"); continue; }
            if (ScreenDocuments.ScreenNames(text).Count != 1) failures.Add($"{name}: no single screen name");
            if (ScreenDocuments.Properties(text).Count == 0) failures.Add($"{name}: no properties found");
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {files.Length} file(s) failed:\n" + string.Join("\n", failures));
    }
}
