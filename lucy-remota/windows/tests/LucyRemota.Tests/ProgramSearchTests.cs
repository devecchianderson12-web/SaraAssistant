using LucyRemota.Core.Commands;
using Xunit;

namespace LucyRemota.Tests;

public class ProgramSearchTests
{
    static readonly string[] Installed =
    [
        "Google Chrome", "Microsoft Edge", "Visual Studio Code", "Adobe Photoshop 2024", "Photos", "Spotify",
        "Steam", "OBS Studio", "Bloc de notas", "Calculadora", "WhatsApp", "Discord", "VLC media player",
        "Microsoft Word", "Microsoft Excel", "Paint", "Notepad++", "CPU-Z", "Counter-Strike 2",
    ];

    static List<string> Top(string q, int n = 3) =>
        ProgramSearch.Search(q, Installed, x => x, x => x, _ => "app", limit: n).Select(h => h.Name).ToList();

    [Fact]
    public void Filtra_letra_por_letra_como_el_buscador()
    {
        Assert.Contains("Spotify", Top("s"));
        Assert.Contains("Steam", Top("s"));
        Assert.Equal("Spotify", Top("sp")[0]);
        Assert.Equal("Steam", Top("ste")[0]);
        Assert.Equal("Discord", Top("dis")[0]);
        Assert.Equal("Google Chrome", Top("chr")[0]);
        Assert.Equal("Visual Studio Code", Top("vsc")[0]);
        Assert.Equal("Visual Studio Code", Top("visual co")[0]);
        Assert.Equal("OBS Studio", Top("obs")[0]);
        Assert.Equal("Adobe Photoshop 2024", Top("photoshop")[0]);
        Assert.Equal("Adobe Photoshop 2024", Top("fotoshop")[0]);
        Assert.Equal("Google Chrome", Top("navegador")[0]);
        Assert.Equal("Bloc de notas", Top("bloc")[0]);
        Assert.Equal("Counter-Strike 2", Top("counter")[0]);
        Assert.Equal("WhatsApp", Top("whatsap")[0]);
        Assert.Empty(Top("zzzz"));
    }

    [Fact]
    public void Abre_directo_solo_si_coincide_bien()
    {
        var best = ProgramSearch.Search("spotify", Installed, x => x, x => x, _ => "app")[0];
        Assert.True(best.Score >= ProgramSearch.OpenThreshold);
        var weak = ProgramSearch.Search("xpq", Installed, x => x, x => x, _ => "app");
        Assert.True(weak.Count == 0 || weak[0].Score < ProgramSearch.OpenThreshold);
    }
}
