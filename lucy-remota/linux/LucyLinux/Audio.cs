using System.Diagnostics;
using System.Threading.Channels;
using LucyRemota.Linux;

namespace LucyRemota;

/// <summary>
/// Sonido de Lucy en Linux. Funciona en cualquier distribución: con PulseAudio o PipeWire
/// (Ubuntu, Mint, Debian con escritorio) usa parecord/pacat; si no hay servidor de sonido
/// (antiX, instalaciones mínimas) usa ALSA directo con arecord/aplay.
/// </summary>
sealed partial class LiveLucy
{
    static string SistemaOperativo => Plataforma.NombreSistema;

    /// <summary>Toca un .wav (los avisos y las voces de muestra), sin esperar.</summary>
    public static void PlayWav(byte[] wav)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var (exe, args) = Sonido.HayPulse ? ("paplay", new string[] { }) : ("aplay", new[] { "-q" });
                if (!Sh.Has(exe)) { Log.Write($"No pude tocar el aviso: falta {exe}"); return; }
                var psi = new ProcessStartInfo(exe) { RedirectStandardInput = true, UseShellExecute = false, RedirectStandardError = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                if (exe == "paplay") psi.ArgumentList.Add("/dev/stdin");
                using var p = Process.Start(psi)!;
                await p.StandardInput.BaseStream.WriteAsync(wav);
                p.StandardInput.Close();
                await p.WaitForExitAsync();
            }
            catch (Exception e) { Log.Write("No pude tocar el aviso: " + e.Message); }
        });
    }

    /// <summary>Micrófonos que ve el sistema (para elegir en Ajustes).</summary>
    public static List<string> Microphones() => Sonido.Microfonos();

    sealed class AudioIo(SessionState s) : IDisposable
    {
        public readonly Channel<byte[]> Mic = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest });
        Process? input;
        volatile Process? output;
        readonly Channel<byte[]> toPlay = Channel.CreateUnbounded<byte[]>();
        long queued, lastAudio;
        float outLevel;
        readonly CancellationTokenSource stop = new();

        public float OutputLevel => outLevel;

        /// <summary>Está sonando (o terminó hace menos de 0,2 s: el eco todavía se oye).</summary>
        public bool Speaking => Interlocked.Read(ref queued) > 0 || Stopwatch.GetElapsedTime(Interlocked.Read(ref lastAudio)).TotalMilliseconds < 200;

        public void Open()
        {
            if (s.Owner.TestMic is { } fake)
            {
                _ = Task.Run(async () => { await foreach (var c in fake.ReadAllAsync()) Mic.Writer.TryWrite(c); });
                return;
            }
            input = Sonido.Grabar(MicRate, s.Settings.LiveMicrophone);
            output = Sonido.Reproducir(SpeakerRate);
            if (input == null) { Mic.Writer.TryComplete(new InvalidOperationException("No encontré cómo grabar el micrófono (falta parecord o arecord).")); return; }
            _ = Task.Run(async () =>
            {
                var buf = new byte[MicRate * 2 * 40 / 1000]; // 40 ms
                var stream = input.StandardOutput.BaseStream;
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var n = await stream.ReadAtLeastAsync(buf, buf.Length, false, stop.Token);
                        if (n <= 0) break;
                        Mic.Writer.TryWrite(buf[..n]);
                    }
                    if (!stop.IsCancellationRequested) Mic.Writer.TryComplete(new IOException("El micrófono se cortó."));
                }
                catch (Exception e) when (!stop.IsCancellationRequested) { Mic.Writer.TryComplete(e); }
                catch (Exception) { }
            });
            // Un solo escritor: siempre manda al parlante actual (Clear lo cambia por uno nuevo).
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var chunk in toPlay.Reader.ReadAllAsync(stop.Token))
                    {
                        Interlocked.Add(ref queued, -chunk.Length);
                        if (output is not { } o) continue;
                        try
                        {
                            await o.StandardInput.BaseStream.WriteAsync(chunk, stop.Token);
                            await o.StandardInput.BaseStream.FlushAsync(stop.Token);
                        }
                        catch (Exception) when (!stop.IsCancellationRequested) { }
                        Interlocked.Exchange(ref lastAudio, Stopwatch.GetTimestamp());
                    }
                }
                catch (Exception) { }
            });
        }

        public void Play(byte[] pcm)
        {
            if (s.Owner.TestMic != null) { Interlocked.Add(ref s.Owner.TestPlayed, pcm.Length); Interlocked.Exchange(ref lastAudio, Stopwatch.GetTimestamp()); return; }
            if (output == null) return;
            outLevel = Rms(pcm);
            Interlocked.Add(ref queued, pcm.Length);
            Interlocked.Exchange(ref lastAudio, Stopwatch.GetTimestamp());
            toPlay.Writer.TryWrite(pcm);
        }

        /// <summary>Corta lo que falta decir (la interrumpieron): se descarta la cola y se cambia el parlante por uno nuevo.</summary>
        public void Clear()
        {
            while (toPlay.Reader.TryRead(out _)) { }
            Interlocked.Exchange(ref queued, 0);
            if (output == null) return;
            var old = output;
            output = Sonido.Reproducir(SpeakerRate);
            Sonido.Matar(old);
        }

        public void Dispose()
        {
            stop.Cancel();
            toPlay.Writer.TryComplete();
            Sonido.Matar(input);
            Sonido.Matar(output);
            Mic.Writer.TryComplete();
        }
    }
}

/// <summary>Grabar y reproducir PCM 16 bits mono con las herramientas del sistema.</summary>
static class Sonido
{
    static bool? pulse;

    /// <summary>Hay PulseAudio o PipeWire (con su capa de Pulse) andando.</summary>
    public static bool HayPulse => pulse ??= Sh.Has("pactl") && Sh.Has("parecord") && Sh.Run("pactl", "info").ok;

    public static Process? Grabar(int rate, string? device)
    {
        if (HayPulse)
        {
            var args = new List<string> { "--raw", "--format=s16le", $"--rate={rate}", "--channels=1", "--latency-msec=40" };
            if (!string.IsNullOrEmpty(device) && FuenteDe(device) is { } src) args.Add("--device=" + src);
            return Lanzar("parecord", args, salida: true);
        }
        if (Sh.Has("arecord"))
        {
            var args = new List<string> { "-q", "-t", "raw", "-f", "S16_LE", "-r", rate.ToString(), "-c", "1", "-B", "80000" };
            if (!string.IsNullOrEmpty(device) && TarjetaAlsa(device) is { } hw) { args.Add("-D"); args.Add(hw); }
            return Lanzar("arecord", args, salida: true);
        }
        return null;
    }

    public static Process? Reproducir(int rate)
    {
        if (HayPulse && Sh.Has("pacat"))
            return Lanzar("pacat", ["--playback", "--raw", "--format=s16le", $"--rate={rate}", "--channels=1", "--latency-msec=120"], salida: false);
        if (Sh.Has("aplay"))
            return Lanzar("aplay", ["-q", "-t", "raw", "-f", "S16_LE", "-r", rate.ToString(), "-c", "1", "-B", "150000"], salida: false);
        Log.Write("Sonido: no encontré pacat ni aplay (instalá alsa-utils).");
        return null;
    }

    static Process? Lanzar(string exe, IEnumerable<string> args, bool salida)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = salida, RedirectStandardInput = !salida, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = Process.Start(psi);
            if (p != null) _ = p.StandardError.ReadToEndAsync().ContinueWith(t => { if (t.Result.Trim().Length > 0) Log.Write($"Sonido ({exe}): {t.Result.Trim()}"); });
            return p;
        }
        catch (Exception e) { Log.Write($"Sonido: no pude abrir {exe}: {e.Message}"); return null; }
    }

    public static void Matar(Process? p)
    {
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        try { p.Dispose(); } catch (Exception) { }
    }

    /// <summary>Micrófonos con su nombre visible (Pulse: descripción de la fuente; ALSA: la tarjeta).</summary>
    public static List<string> Microfonos()
    {
        var list = new List<string>();
        try
        {
            if (HayPulse)
            {
                foreach (var (_, desc) in Fuentes()) list.Add(desc);
            }
            else if (Sh.Has("arecord"))
            {
                foreach (var line in Sh.Run("arecord", "-l").output.Split('\n'))
                    if (System.Text.RegularExpressions.Regex.Match(line, @"^card (\d+): [^\[]*\[([^\]]+)\], device (\d+): [^\[]*\[([^\]]+)\]") is { Success: true } m)
                        list.Add($"{m.Groups[2].Value} - {m.Groups[4].Value} (hw:{m.Groups[1].Value},{m.Groups[3].Value})");
            }
        }
        catch (Exception e) { Log.Write("Micrófonos: " + e.Message); }
        return list;
    }

    /// <summary>Fuentes de Pulse que no son el «monitor» de un parlante: (nombre, descripción).</summary>
    static List<(string name, string desc)> Fuentes()
    {
        var list = new List<(string, string)>();
        string? name = null;
        foreach (var raw in Sh.Run("pactl", "list", "sources").output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Name:") || line.StartsWith("Nombre:")) name = line[(line.IndexOf(':') + 1)..].Trim();
            else if ((line.StartsWith("Description:") || line.StartsWith("Descripción:")) && name != null)
            {
                if (!name.EndsWith(".monitor")) list.Add((name, line[(line.IndexOf(':') + 1)..].Trim()));
                name = null;
            }
        }
        return list;
    }

    static string? FuenteDe(string desc) => Fuentes().FirstOrDefault(f => f.desc == desc).name;

    static string? TarjetaAlsa(string label) =>
        System.Text.RegularExpressions.Regex.Match(label, @"\((hw:\d+,\d+)\)$") is { Success: true } m ? "plug" + m.Groups[1].Value : null;
}
