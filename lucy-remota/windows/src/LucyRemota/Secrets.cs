using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace LucyRemota;

/// <summary>
/// Claves que pegás en Ajustes (la de Google y la de ElevenLabs): quedan sólo en esta PC, cifradas
/// para tu usuario de Windows (DPAPI). Nunca van al repositorio ni al teléfono.
/// </summary>
static class Secrets
{
    public const string Google = "google";
    public const string ElevenLabs = "elevenlabs";

    static string FileFor(string name) => Paths.File($"clave-{name}.bin");

    /// <summary>
    /// La clave de Gemini que trae Lucy (la misma de Sara y Lucy en el celular): se mete al compilar
    /// desde el secreto de GitHub GEMINI_API_KEY, nunca está en el código. La que pegues en Ajustes tiene prioridad.
    /// </summary>
    static readonly string BuiltInGoogle = typeof(Secrets).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "GeminiKey")?.Value?.Trim() ?? "";

    /// <summary>¿Usa la clave que trae Lucy (no pegaste una propia)?</summary>
    public static bool UsingBuiltIn(string name) => name == Google && Own(name).Length == 0 && BuiltInGoogle.Length > 0;

    public static string Get(string name)
    {
        var own = Own(name);
        return own.Length == 0 && name == Google ? BuiltInGoogle : own;
    }

    static string Own(string name)
    {
        try
        {
            var path = FileFor(name);
            if (!File.Exists(path)) return "";
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException)
        {
            Log.Write($"Clave «{name}» ilegible: " + e.Message);
            return "";
        }
    }

    public static void Set(string name, string value)
    {
        var path = FileFor(name);
        if (string.IsNullOrWhiteSpace(value)) { try { File.Delete(path); } catch (IOException) { } return; }
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
    }

    /// <summary>Lo que se muestra de una clave guardada: sólo el final («…a1B2»).</summary>
    public static string Hint(string name)
    {
        if (UsingBuiltIn(name)) return "la que trae Lucy (no hace falta pegar nada)";
        var k = Get(name);
        return k.Length < 8 ? "" : "…" + k[^4..];
    }
}
