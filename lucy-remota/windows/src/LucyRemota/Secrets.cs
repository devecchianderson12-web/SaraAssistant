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

    public static string Get(string name)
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
        var k = Get(name);
        return k.Length < 8 ? "" : "…" + k[^4..];
    }
}
