using System.Text.Json;
using LucyRemota.Core.Link;

namespace LucyRemota;

/// <summary>Ajustes del Receptor («ajustes.json» en la carpeta de datos).</summary>
sealed class AppSettings
{
    /// <summary>Nombre con el que el teléfono ve a esta computadora (vacío: el de Windows).</summary>
    public string PcName { get; set; } = "";
    /// <summary>App de música para «poné música»: vacía = automática (YouTube Music instalada, Spotify…).</summary>
    public string MusicApp { get; set; } = "";
    /// <summary>Conectarse por Internet (relé) cuando el teléfono está en otra red.</summary>
    public bool UseRelay { get; set; } = true;
    public string RelayUrl { get; set; } = RelayClient.DefaultUrl;
    public bool StartMinimized { get; set; }
    public bool SaveHistory { get; set; } = true;
    /// <summary>Aviso en la bandeja cada vez que llega una orden.</summary>
    public bool NotifyOrders { get; set; }
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Instalar sola las versiones nuevas (2 segundos después de encontrarlas), sin preguntar.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>«Lucy en esta PC» (sin teléfono) activada.</summary>
    public bool LocalLucy { get; set; }
    /// <summary>Música «a escondidas»: Lucy maneja tu YouTube Music sin traerlo al frente ni mostrarlo.</summary>
    public bool HiddenMusic { get; set; } = true;
    /// <summary>Avisos de Lucy Remota en esta PC. Apagado = ninguno (ni órdenes, ni llamadas, ni actualizaciones).</summary>
    public bool ShowNotifications { get; set; } = true;
    /// <summary>Ocultar la aplicación: sin ícono en la bandeja, sin barra de tareas ni Alt+Tab. Sigue funcionando.</summary>
    public bool HideApp { get; set; }
    /// <summary>Permiso de archivos: 0 nada, 1 sólo leer, 2 leer y escribir, 3 también papelera (con confirmación en el teléfono).</summary>
    public int FilesLevel { get; set; } = 3;
    /// <summary>Dejar correos listos en el programa de correo (nunca se envían solos).</summary>
    public bool AllowEmail { get; set; } = true;
    /// <summary>Abrir sitios web.</summary>
    public bool AllowWeb { get; set; } = true;
    /// <summary>Visual de la ventana (mapa mental, galaxia…; «esfera» = la esfera ASCII de Lucy).</summary>
    public string Visual { get; set; } = "mapa";
    /// <summary>Abrir, cerrar y listar programas.</summary>
    public bool AllowApps { get; set; } = true;
    /// <summary>Estética de la ventana: «lucy» (Lucy - original) o «jarvis» (Jarvis - moderno).</summary>
    public string Estetica { get; set; } = "jarvis";
    /// <summary>1 = ya se pasó a los colores de Jarvis de fábrica (1.8.6); después se respeta lo que elijas.</summary>
    public int EsteticaV { get; set; }
    /// <summary>Cómo te llama Lucy (opcional).</summary>
    public string UserName { get; set; } = "";
    /// <summary>Voz de la escucha continua: «google» (las 8 voces) o «elevenlabs» (voz personalizada).</summary>
    public string VoiceSource { get; set; } = "google";
    /// <summary>Voz de Google (Charon, Puck, Kore, Fenrir, Aoede, Leda, Orus, Zephyr).</summary>
    public string GoogleVoice { get; set; } = "Kore";
    /// <summary>Con auriculares Lucy escucha mientras habla; sin ellos, se hace la sorda mientras habla (no se oye a sí misma).</summary>
    public bool Headphones { get; set; }
    /// <summary>Escucha continua (como Jarvis): el micrófono siempre abierto mientras el programa está abierto.</summary>
    /// <summary>«Lucy local»: Lucy escucha en la PC sola y NO acepta órdenes del teléfono. Apagado (de fábrica) = como siempre, las órdenes vienen de Lucy de Android.</summary>
    public bool LocalMode { get; set; }
    /// <summary>«Integración completa» al prender la PC: Lucy arranca ocupando toda la pantalla (como un juego).</summary>
    public bool IntegrationAtStartup { get; set; }
    /// <summary>En «Lucy local», Lucy puede manejar el mouse y el teclado (con la pantalla a la vista).</summary>
    public bool AllowControl { get; set; } = true;
    /// <summary>Sólo responde cuando la llaman «Lucy» / «ey Lucy» (después sigue la charla unos segundos sin repetirlo).</summary>
    public bool OnlyWhenCalled { get; set; } = true;
    /// <summary>Cómo habla: «formal» (JARVIS, «señor»; la de fábrica), «formal-senora» o «informal» (la Lucy de toda la vida, con «vos»).</summary>
    public string Personality { get; set; } = "formal";
    /// <summary>Globito flotante de Lucy cuando la ventana está minimizada (reacciona a la voz, como Jarvis).</summary>
    public bool MiniWidget { get; set; } = true;
    /// <summary>Dónde dejaste el globito (-1: esquina de arriba a la derecha).</summary>
    /// <summary>Opacidad del globito (30 a 100 %).</summary>
    public int MiniOpacity { get; set; } = 92;
    public int MiniX { get; set; } = -1;
    public int MiniY { get; set; } = -1;
    /// <summary>Micrófono de la escucha continua (vacío: el de Windows).</summary>
    public string LiveMicrophone { get; set; } = "";
    /// <summary>ID de la voz de ElevenLabs y su nombre (la clave va aparte, cifrada).</summary>
    public string ElevenVoiceId { get; set; } = "";
    public string ElevenVoiceName { get; set; } = "";
    /// <summary>Lo último que pediste escuchar (para «poné música» sin decir qué).</summary>
    public string LastMusicQuery { get; set; } = "";

    public static AppSettings Current { get; private set; } = Load();
    public static event Action? Changed;

    static string FilePath => Paths.File("ajustes.json");

    static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
                // Desde la 1.8.6 los colores de Jarvis son los de fábrica: se pasan una vez (después vale lo que elijas).
                if (loaded.EsteticaV < 1) { loaded.Estetica = "jarvis"; loaded.EsteticaV = 1; }
                return loaded;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write("Ajustes ilegibles, uso los de fábrica: " + e.Message);
        }
        var s = new AppSettings { EsteticaV = 1 };
        // Antes la dirección del relé iba en «relay.txt»: se respeta.
        try
        {
            var legacy = Paths.File("relay.txt");
            if (File.Exists(legacy))
            {
                var r = File.ReadAllText(legacy).Trim();
                if (r.Equals("no", StringComparison.OrdinalIgnoreCase)) s.UseRelay = false;
                else if (r.Length > 0) s.RelayUrl = r;
            }
        }
        catch (IOException) { }
        return s;
    }

    public static void Save(AppSettings s)
    {
        Current = s;
        try { Paths.WriteSafely(FilePath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("No pude guardar los ajustes: " + e.Message); }
        Changed?.Invoke();
    }

    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    /// <summary>Cambia y guarda los ajustes.</summary>
    public static void Update(Action<AppSettings> edit)
    {
        var s = Current.Copy();
        edit(s);
        Save(s);
    }
}
