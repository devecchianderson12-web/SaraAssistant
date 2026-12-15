using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LucyRemota.Core.Link;
using LucyRemota.Core.Security;

namespace LucyLinux;

/// <summary>Carpeta de datos: ~/.local/share/lucy-remota (sólo la lee tu usuario).</summary>
static class Paths
{
    public static string Data { get; private set; } = Pick();

    static string Pick()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = string.IsNullOrEmpty(xdg) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share") : xdg;
        var dir = Path.Combine(root, "lucy-remota");
        Directory.CreateDirectory(dir);
        Private(dir, folder: true);
        return dir;
    }

    /// <summary>Para la autoprueba: datos en una carpeta aparte.</summary>
    public static void Use(string dir) { Directory.CreateDirectory(dir); Data = dir; }

    public static string File(string name) => Path.Combine(Data, name);

    /// <summary>Escribe en un temporal y después reemplaza (si se corta la luz no queda roto). Sólo tu usuario lo puede leer.</summary>
    public static void WriteSafely(string path, string text)
    {
        var tmp = path + ".tmp";
        System.IO.File.WriteAllText(tmp, text);
        Private(tmp);
        System.IO.File.Move(tmp, path, overwrite: true);
    }

    public static void Private(string path, bool folder = false)
    {
        try
        {
            System.IO.File.SetUnixFileMode(path, folder
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception) { }
    }
}

static class Log
{
    static readonly object gate = new();
    public static event Action<string>? Written;

    public static void Write(string text)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}";
        lock (gate)
        {
            try
            {
                var file = Paths.File("registro.txt");
                if (System.IO.File.Exists(file) && new FileInfo(file).Length > 2_000_000) System.IO.File.Move(file, file + ".anterior", overwrite: true);
                System.IO.File.AppendAllText(file, line + "\n");
            }
            catch (Exception) { }
        }
        Console.WriteLine(line);
        Written?.Invoke(line);
    }

    public static string Tail(int lines)
    {
        try { return string.Join("\n", System.IO.File.ReadLines(Paths.File("registro.txt")).TakeLast(lines)); }
        catch (Exception) { return ""; }
    }
}

/// <summary>Ajustes (los de la página de ajustes).</summary>
sealed class Settings
{
    public string UserName { get; set; } = "";
    public string PcName { get; set; } = "";
    /// <summary>«rioplatense» (con vos) o «formal» (de usted, como JARVIS).</summary>
    public string Personality { get; set; } = "formal";
    public string GoogleVoice { get; set; } = "Kore";
    /// <summary>Escucha continua (Gemini Live) prendida.</summary>
    public bool Listen { get; set; } = true;
    /// <summary>Sólo responde si la llaman («Lucy»); después sigue la charla 30 s.</summary>
    public bool OnlyWhenCalled { get; set; } = true;
    public bool UseRelay { get; set; } = true;
    public string RelayUrl { get; set; } = RelayClient.DefaultUrl;
    /// <summary>Permite apagar, reiniciar y suspender (siempre pregunta antes).</summary>
    public bool AllowPower { get; set; } = true;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static readonly object gate = new();
    public static Settings Current { get; private set; } = Load();
    public static event Action? Changed;

    static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(Paths.File("ajustes.json"))) ?? new(); }
        catch (Exception) { return new(); }
    }

    public static void Reload() => Current = Load();

    public static void Update(Action<Settings> change)
    {
        lock (gate)
        {
            var copy = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(Current))!;
            change(copy);
            Paths.WriteSafely(Paths.File("ajustes.json"), JsonSerializer.Serialize(copy, Json));
            Current = copy;
        }
        Changed?.Invoke();
    }
}

/// <summary>Claves (la de Google): en un archivo que sólo tu usuario puede leer.</summary>
static class Secrets
{
    public const string Google = "google";
    static readonly object gate = new();

    static JsonObject Read()
    {
        try { return JsonNode.Parse(System.IO.File.ReadAllText(Paths.File("claves.json"))) as JsonObject ?? new(); }
        catch (Exception) { return new(); }
    }

    public static string Get(string name)
    {
        var env = Environment.GetEnvironmentVariable("LUCY_" + name.ToUpperInvariant() + "_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        lock (gate) return Read()[name]?.GetValue<string>() ?? "";
    }

    public static void Set(string name, string value)
    {
        lock (gate)
        {
            var o = Read();
            if (string.IsNullOrWhiteSpace(value)) o.Remove(name); else o[name] = value.Trim();
            Paths.WriteSafely(Paths.File("claves.json"), o.ToJsonString());
        }
    }
}

/// <summary>Identidad de la PC y teléfonos vinculados (archivos que sólo tu usuario puede leer).</summary>
sealed class PcStore : IPcStore
{
    readonly object gate = new();
    readonly List<PairedDevice> devices;

    public string PcId { get; }
    public string PcName => Settings.Current.PcName is { Length: > 0 } n ? n.Trim() : Environment.MachineName;
    public IdentityKey Key { get; }

    public PcStore()
    {
        var file = Paths.File("identidad.json");
        try
        {
            var j = JsonNode.Parse(System.IO.File.ReadAllText(file))!.AsObject();
            PcId = j["pc_id"]!.GetValue<string>();
            Key = IdentityKey.FromPkcs8(Convert.FromBase64String(j["key"]!.GetValue<string>()));
            devices = LoadDevices();
            return;
        }
        catch (Exception) { }
        PcId = "pc-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        Key = IdentityKey.Create();
        Paths.WriteSafely(file, new JsonObject { ["pc_id"] = PcId, ["key"] = Convert.ToBase64String(Key.ExportPkcs8()) }.ToJsonString());
        devices = [];
        SaveDevices();
    }

    public IReadOnlyList<PairedDevice> Devices { get { lock (gate) return devices.ToList(); } }

    public void Upsert(PairedDevice device)
    {
        lock (gate) { devices.RemoveAll(d => d.Id == device.Id); devices.Add(device); SaveDevices(); }
    }

    public bool Remove(string deviceId)
    {
        lock (gate)
        {
            var removed = devices.RemoveAll(d => d.Id == deviceId) > 0;
            if (removed) SaveDevices();
            return removed;
        }
    }

    static List<PairedDevice> LoadDevices()
    {
        try
        {
            var arr = JsonNode.Parse(System.IO.File.ReadAllText(Paths.File("telefonos.json")))!.AsArray();
            return arr.Select(n => n!.AsObject()).Select(o => new PairedDevice(
                o["id"]!.GetValue<string>(), o["name"]!.GetValue<string>(), Convert.FromBase64String(o["key"]!.GetValue<string>()),
                DateTimeOffset.Parse(o["paired_at"]!.GetValue<string>()),
                o["last_seen"]?.GetValue<string>() is { } ls ? DateTimeOffset.Parse(ls) : null, o["last_address"]?.GetValue<string>())).ToList();
        }
        catch (Exception) { return []; }
    }

    void SaveDevices()
    {
        var arr = new JsonArray(devices.Select(d => (JsonNode)new JsonObject
        {
            ["id"] = d.Id, ["name"] = d.Name, ["key"] = Convert.ToBase64String(d.PublicKey), ["paired_at"] = d.PairedAt.ToString("O"),
            ["last_seen"] = d.LastSeen?.ToString("O"), ["last_address"] = d.LastAddress,
        }).ToArray());
        Paths.WriteSafely(Paths.File("telefonos.json"), arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>Programas del sistema: siempre con la lista de argumentos (nunca se arma una línea de comandos con texto de afuera).</summary>
static class Sh
{
    static readonly Dictionary<string, bool> found = [];

    /// <summary>¿Está instalado ese programa?</summary>
    public static bool Has(string program)
    {
        lock (found)
        {
            if (found.TryGetValue(program, out var f)) return f;
            var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
            f = path.Split(':').Any(d => d.Length > 0 && System.IO.File.Exists(Path.Combine(d, program)));
            found[program] = f;
            return f;
        }
    }

    /// <summary>Corre un programa y espera (hasta [timeoutMs]): código de salida y lo que escribió.</summary>
    public static async Task<(int code, string output)> RunAsync(string program, IEnumerable<string> args, int timeoutMs = 10_000)
    {
        var psi = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("no pude abrir " + program);
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch (Exception) { } return (-1, "tardó demasiado"); }
        return (p.ExitCode, ((await outTask) + (await errTask)).Trim());
    }

    /// <summary>Abre un programa sin esperar (queda abierto aunque Lucy se cierre).</summary>
    public static bool Start(string program, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(program) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch (Exception e) { Log.Write($"No pude abrir {program}: {e.Message}"); return false; }
    }

    /// <summary>Abre una dirección o archivo con el programa de siempre (xdg-open).</summary>
    public static bool Open(string target) => Start("xdg-open", target);
}
