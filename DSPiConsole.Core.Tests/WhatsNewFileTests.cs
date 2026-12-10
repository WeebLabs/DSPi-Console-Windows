using System.Text.RegularExpressions;
using DSPiConsole.Core.Models;
using DSPiConsole.Core.Onboarding;

namespace DSPiConsole.Core.Tests;

/// <summary>The WhatsNew.json the app ships: it parses, follows the house
/// style, and its newest entry is the version the project builds.</summary>
public class WhatsNewFileTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DSPiConsole", "WhatsNew.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    [Fact]
    public void ParsesWithEveryEntryNamingAVersion()
    {
        var notes = WhatsNew.Parse(File.ReadAllText(RepoFile("DSPiConsole", "WhatsNew.json")));
        Assert.NotEmpty(notes);
        Assert.All(notes, n =>
        {
            Assert.NotNull(n.ParsedVersion);
            Assert.False(string.IsNullOrWhiteSpace(n.Headline));
            Assert.NotEmpty(n.Items);
        });
        Assert.Equal(notes.Count, notes.Select(n => n.Version).Distinct().Count());
    }

    [Fact]
    public void HasNoEmDashes()
    {
        var text = File.ReadAllText(RepoFile("DSPiConsole", "WhatsNew.json"));
        Assert.DoesNotContain("—", text);
    }

    [Fact]
    public void NewestEntryIsTheProjectVersion()
    {
        var csproj = File.ReadAllText(RepoFile("DSPiConsole", "DSPiConsole.csproj"));
        var version = Regex.Match(csproj, "<Version>([^<]+)</Version>").Groups[1].Value;
        var notes = WhatsNew.Parse(File.ReadAllText(RepoFile("DSPiConsole", "WhatsNew.json")));
        Assert.Equal(FirmwareVersion.Parse(version), notes[0].ParsedVersion);
    }
}
