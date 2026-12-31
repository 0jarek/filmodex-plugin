using System.Text.RegularExpressions;
using Jellyfin.Plugin.Filmodex.Sync;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

public class ServerLanguageTests
{
    [Theory]
    [InlineData("pl", true)]
    [InlineData("pl-PL", true)]
    [InlineData("en-US", false)]
    [InlineData("de", false)]
    [InlineData("pr", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Polski_tylko_na_polskim_serwerze(string? culture, bool polish)
        => Assert.Equal(polish ? "po polsku" : "in English", new ServerLanguage(() => culture).Pick("in English", "po polsku"));

    [Fact]
    public async Task Zmiana_jezyka_zmienia_nazwe_ale_nie_klucz_zadania()
    {
        await using var rig = await Rig.CreateAsync();
        var culture = "pl";
        var task = new FullSyncTask(rig.Engine, null!, new ServerLanguage(() => culture));
        Assert.Equal(("Filmodex: pełna synchronizacja", "FilmodexFullSync"), (task.Name, task.Key));
        culture = "en-US";
        Assert.Equal(("Filmodex: full sync", "FilmodexFullSync"), (task.Name, task.Key));
    }

    /// <summary>Dziennik Jellyfina jest po angielsku, więc wpisy pluginu też.</summary>
    [Fact]
    public void Wpisy_dziennika_sa_po_angielsku()
    {
        var folder = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(folder, "src", "Jellyfin.Plugin.Filmodex")))
        {
            folder = Path.GetDirectoryName(folder)!;
        }

        var lines = Directory.EnumerateFiles(Path.Combine(folder, "src", "Jellyfin.Plugin.Filmodex"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\bLog(?:Trace|Debug|Information|Warning|Error|Critical)\(\s*(?:ex,\s*)?""([^""]*)"""))
            .Select(m => m.Groups[1].Value).ToList();
        Assert.True(lines.Count > 40);
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, "[ąćęłńóśźż]|\\b(portalu|nie|się|z|po|przy)\\b", RegexOptions.IgnoreCase));
    }
}
