using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LucyRemota.Linux;

namespace LucyRemota;

/// <summary>
/// Actualizaciones de Lucy para Linux: busca en el release el «LucyRemota-Linux-vX.Y.Z.deb» más nuevo,
/// lo baja y lo instala con el instalador del sistema (pide la contraseña en una ventanita: pkexec).
/// </summary>
static partial class Updater
{
    public sealed record Release(int Version, string Url, string Name)
    {
        public string Label => Name.Replace("LucyRemota-Linux-v", "", StringComparison.OrdinalIgnoreCase).Replace(".deb", "", StringComparison.OrdinalIgnoreCase);
    }

    const string Repo = "devecchianderson12-web/SaraAssistant";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    [GeneratedRegex(@"^LucyRemota-Linux-v(\d+)\.(\d+)\.(\d+)\.deb$", RegexOptions.IgnoreCase)]
    private static partial Regex DebName();

    public static int Code(int major, int minor, int patch) => major * 10_000 + minor * 100 + patch;

    public static string CurrentName { get; } = string.Join('.', (typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0].Split('.').Take(3));

    public static int CurrentVersion
    {
        get
        {
            var p = CurrentName.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).Concat([0, 0, 0]).ToArray();
            return Code(p[0], p[1], p[2]);
        }
    }

    public static async Task<Release?> LatestAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases?per_page=30");
            req.Headers.TryAddWithoutValidation("User-Agent", "LucyRemota");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var res = await Http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            Release? best = null;
            foreach (var r in JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsArray())
            {
                if (r?["draft"]?.GetValue<bool>() == true) continue;
                foreach (var a in r?["assets"]?.AsArray() ?? [])
                {
                    if (a?["state"]?.GetValue<string>() is { } state && state != "uploaded") continue;
                    var name = a?["name"]?.GetValue<string>() ?? "";
                    var m = DebName().Match(name);
                    if (!m.Success) continue;
                    var v = Code(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                    var url = a!["browser_download_url"]?.GetValue<string>();
                    if (url == null || !url.StartsWith("https://github.com/", StringComparison.Ordinal)) continue;
                    if (best == null || v > best.Version) best = new Release(v, url, name);
                }
            }
            return best;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Write("No pude buscar actualizaciones: " + e.Message);
            return null;
        }
    }

    public static async Task<Release?> AvailableAsync(CancellationToken ct = default)
    {
        var latest = await LatestAsync(ct);
        return latest != null && CurrentVersion > 0 && latest.Version > CurrentVersion ? latest : null;
    }

    /// <summary>Baja el .deb y lo instala. null si salió bien (hay que cerrar ésta: el paquete la vuelve a abrir) o el error.</summary>
    public static async Task<string?> InstallAsync(Release release, IProgress<int> progress, bool background = false, CancellationToken ct = default)
    {
        var file = Path.Combine(Paths.Data, release.Name);
        try
        {
            using (var res = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0;
                await using var src = await res.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(file);
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) progress.Report((int)(done * 100 / total));
                }
            }
            // apt instala el paquete y sus dependencias; pkexec pide la contraseña con una ventana.
            string[] cmd = Sh.Has("apt-get") ? ["apt-get", "install", "-y", "--reinstall", file] : ["dpkg", "-i", file];
            (bool ok, string output) r;
            if (Sh.Has("pkexec")) r = await Sh.RunAsync("pkexec", cmd, 600_000);
            else return $"Bajé la versión nueva en {file}. Para instalarla abrí una terminal y escribí: sudo apt install {file}";
            if (!r.ok) return "No se instaló: " + r.output.Trim().Split('\n').LastOrDefault();
            // La versión nueva arranca sola en segundo plano.
            Sh.Start("lucy-remota", "--minimizada");
            return null;
        }
        catch (Exception e)
        {
            Log.Write("Actualización: " + e.Message);
            return "No pude bajar la actualización. Revisá la conexión a Internet.";
        }
    }
}
