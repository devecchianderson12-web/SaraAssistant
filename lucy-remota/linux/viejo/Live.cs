using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Protocol;

namespace LucyLinux;

/// <summary>
/// Escucha continua (como en Windows): el micrófono va a Gemini Live y Lucy contesta con su voz y
/// usa las mismas herramientas que el teléfono. Sólo responde si la llaman («Lucy»); después sigue
/// la charla 30 s sin repetir el nombre. El audio va por PipeWire/PulseAudio (parecord y pacat).
/// </summary>
sealed partial class Live(CommandRegistry registry)
{
    static readonly string[] Models = ["gemini-3.1-flash-live-preview", "gemini-2.5-flash-native-audio-preview-12-2025", "gemini-2.5-flash-native-audio-preview-09-2025", "gemini-live-2.5-flash-preview"];
    const string Url = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    const int MicRate = 16_000, SpeakerRate = 24_000, FollowUpMs = 30_000, MaxCalls = 8;
    static readonly string[] Excluded = ["GET_SCREEN", "NOTIFY", "SCREEN_SHARE_START", "SCREEN_FRAME", "REMOTE_INPUT", "SEARCH_APPLICATIONS"];
    public static readonly string[] Voices = ["Kore", "Aoede", "Leda", "Zephyr", "Puck", "Charon", "Fenrir", "Orus"];

    CancellationTokenSource? cts;
    Task? loop;
    int modelIndex;
    long awakeUntil;
    volatile bool dismissed;
    volatile string heardNow = "";

    public string State { get; private set; } = "offline";
    public bool Running => loop is { IsCompleted: false };
    public readonly List<(DateTime at, string who, string text)> Lines = [];
    public bool InConversation => Environment.TickCount64 < Interlocked.Read(ref awakeUntil);
    bool Awake => !Settings.Current.OnlyWhenCalled || InConversation;

    public void Start()
    {
        if (Running) return;
        cts = new CancellationTokenSource();
        var t = cts.Token;
        loop = Task.Run(() => RunAsync(t));
    }

    public async Task StopAsync()
    {
        cts?.Cancel();
        try { if (loop != null) await loop.WaitAsync(TimeSpan.FromSeconds(4)); } catch (Exception) { }
        cts = null;
        State = "offline";
    }

    void Say(string who, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (Lines) { Lines.Add((DateTime.Now, who, text.Trim())); if (Lines.Count > 60) Lines.RemoveAt(0); }
    }

    void KeepAwake(bool fresh = false)
    {
        if (fresh) dismissed = false;
        else if (dismissed) return;
        Interlocked.Exchange(ref awakeUntil, Environment.TickCount64 + FollowUpMs);
    }

    void Dismiss() { dismissed = true; Interlocked.Exchange(ref awakeUntil, 0); }

    public static bool Called(string text)
    {
        var plain = new string(text.Normalize(NormalizationForm.FormD).Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
        return WakeWord().IsMatch(plain);
    }

    [GeneratedRegex(@"\bl+u+(c|s|ss|z)+(y|i|ie|ee|ia)\b")]
    private static partial Regex WakeWord();

    // ------------------------------------------------------------------ conexión

    sealed class GoAway : Exception;
    sealed class KeyRejected : Exception;

    async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var key = Secrets.Get(Secrets.Google);
            if (key.Length == 0)
            {
                State = "offline";
                Say("sistema", "Para escucharte necesito la clave de Google (gratis): pegala en los ajustes de Lucy.");
                return;
            }
            var started = Stopwatch.StartNew();
            try { await SessionAsync(key, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (GoAway) { Log.Write("Escucha continua: Google renovó la conexión; sigo escuchando"); failures = 0; continue; }
            catch (KeyRejected)
            {
                State = "offline";
                Say("sistema", "Google rechazó la clave. Cambiala en los ajustes de Lucy.");
                Log.Write("Escucha continua: Google rechazó la clave");
                return;
            }
            catch (Exception e)
            {
                Log.Write($"Escucha continua: se cortó ({e.GetType().Name}: {e.Message})");
                State = "offline";
                if (started.Elapsed > TimeSpan.FromSeconds(30)) failures = 0;
                failures++;
                var wait = Math.Min(1 << Math.Min(failures, 4), 15);
                Say("sistema", $"Perdí la conexión. Pruebo de nuevo en {wait} s…");
                try { await Task.Delay(TimeSpan.FromSeconds(wait), ct); } catch (OperationCanceledException) { break; }
            }
        }
        State = "offline";
    }

    static bool IsKeyError(string s) => s.Contains("API key", StringComparison.OrdinalIgnoreCase) || s.Contains("PERMISSION_DENIED", StringComparison.Ordinal);

    async Task SessionAsync(string key, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using (var c = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            c.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(new Uri($"{Url}?key={Uri.EscapeDataString(key)}"), c.Token);
        }
        var gate = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject o)
        {
            var bytes = Encoding.UTF8.GetBytes(o.ToJsonString());
            await gate.WaitAsync(ct);
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
            finally { gate.Release(); }
        }
        var model = Models[Math.Clamp(modelIndex, 0, Models.Length - 1)];
        await Send(Setup(model));
        var first = await ReceiveAsync(ws, ct);
        if (first?["setupComplete"] == null)
        {
            var why = ws.CloseStatusDescription ?? first?.ToJsonString() ?? "";
            if (IsKeyError(why)) throw new KeyRejected();
            if (why.Contains("not found", StringComparison.OrdinalIgnoreCase) || why.Contains("not supported", StringComparison.OrdinalIgnoreCase))
                modelIndex = (modelIndex + 1) % Models.Length;
            throw new WebSocketException("Google no aceptó la sesión: " + why);
        }
        Log.Write($"Escucha continua: conectada ({model}, voz {Voice})");

        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var audio = new Audio();
        audio.Open();
        State = "listening";
        var turn = new Turn(this);

        var mic = Task.Run(async () =>
        {
            await foreach (var chunk in audio.Mic.Reader.ReadAllAsync(session.Token))
            {
                // Sin auriculares: mientras habla no se escucha a sí misma.
                var data = audio.Speaking ? new byte[chunk.Length] : chunk;
                await Send(new JsonObject { ["realtimeInput"] = new JsonObject { ["audio"] = new JsonObject { ["data"] = Convert.ToBase64String(data), ["mimeType"] = $"audio/pcm;rate={MicRate}" } } });
            }
        }, session.Token);
        var watch = Task.Run(async () =>
        {
            while (!session.Token.IsCancellationRequested)
            {
                await Task.Delay(100, session.Token);
                if (audio.Speaking) { KeepAwake(); State = "speaking"; }
                else if (State == "speaking") State = "listening";
            }
        }, session.Token);
        try
        {
            while (!session.Token.IsCancellationRequested)
            {
                var m = await ReceiveAsync(ws, session.Token);
                if (m == null)
                {
                    var why = ws.CloseStatusDescription ?? "";
                    if (IsKeyError(why)) throw new KeyRejected();
                    throw new WebSocketException("Google cerró la conexión: " + why);
                }
                await HandleAsync(m, turn, audio, Send, session.Token);
                if (mic.IsFaulted) throw new InvalidOperationException("micrófono: " + mic.Exception!.GetBaseException().Message);
            }
        }
        finally
        {
            session.Cancel();
            try { ws.Abort(); } catch (Exception) { }
        }
    }

    static async Task<JsonObject?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await ws.ReceiveAsync(buffer, ct); }
            catch (WebSocketException) when (ws.State != WebSocketState.Open) { return null; }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) break;
        }
        try { return JsonNode.Parse(ms.ToArray()) as JsonObject; } catch (JsonException) { return new JsonObject(); }
    }

    static string Voice => Voices.Contains(Settings.Current.GoogleVoice) ? Settings.Current.GoogleVoice : "Kore";

    JsonObject Setup(string model)
    {
        var decls = new JsonArray();
        foreach (var spec in registry.Catalog)
        {
            if (spec.Quiet || Excluded.Contains(spec.Name)) continue;
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var (name, p) in spec.Parameters)
            {
                var desc = p.Description;
                if (p.Min != null || p.Max != null) desc = $"{desc} (de {p.Min} a {p.Max})".Trim();
                var o = new JsonObject { ["type"] = p.Type switch { ParamType.Int => "INTEGER", ParamType.Bool => "BOOLEAN", _ => "STRING" } };
                if (desc.Length > 0) o["description"] = desc;
                if (p.Type == ParamType.Enum && p.Options != null) o["enum"] = new JsonArray(p.Options.Select(x => (JsonNode)x).ToArray());
                props[name] = o;
                if (p.Required) required.Add(name);
            }
            var d = new JsonObject { ["name"] = spec.Name.ToLowerInvariant(), ["description"] = spec.Description };
            if (props.Count > 0)
            {
                var schema = new JsonObject { ["type"] = "OBJECT", ["properties"] = props };
                if (required.Count > 0) schema["required"] = required;
                d["parameters"] = schema;
            }
            decls.Add(d);
        }
        decls.Add(new JsonObject { ["name"] = "end_conversation", ["description"] = "La persona se despide o no necesita nada más («nada Lucy, gracias», «chau», «desaparecé»). Llamala y despedite con una frase cortita." });
        return new JsonObject
        {
            ["setup"] = new JsonObject
            {
                ["model"] = "models/" + model,
                ["generationConfig"] = new JsonObject
                {
                    ["responseModalities"] = new JsonArray("AUDIO"),
                    ["speechConfig"] = new JsonObject { ["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = Voice } } },
                },
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Persona() }) },
                ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = decls }),
                ["realtimeInputConfig"] = new JsonObject { ["automaticActivityDetection"] = new JsonObject { ["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH", ["silenceDurationMs"] = 500 } },
                ["inputAudioTranscription"] = new JsonObject(),
                ["outputAudioTranscription"] = new JsonObject(),
                ["contextWindowCompression"] = new JsonObject { ["slidingWindow"] = new JsonObject() },
            },
        };
    }

    static string Persona()
    {
        var s = Settings.Current;
        var name = s.UserName.Trim();
        var formal = s.Personality.StartsWith("formal", StringComparison.Ordinal);
        var style = formal
            ? "IDIOMA Y ESTILO: español latino neutro, como JARVIS: educada, precisa y serena, con una ironía fina de vez en cuando. Tratás de USTED a la persona y la llamás «señor» con naturalidad, no en cada frase."
            : "IDIOMA: español de Latinoamérica (rioplatense, con «vos»), siempre. Hablá natural, cálida y con un poco de humor.";
        var wake = s.OnlyWhenCalled
            ? "MICRÓFONO SIEMPRE ABIERTO: la persona te llama con «Lucy» y después sigue charlando SIN repetir tu nombre. Respondé normalmente: la computadora ya filtra lo que no es para vos."
            : "";
        return $"""
            Sos Lucy, {(name.Length > 0 ? "la asistente personal de " + name : "una asistente personal")}, y estás en su computadora con Linux.
            {style}
            {wake}
            Respuestas CORTAS: una frase casi siempre, dos como mucho.
            Tenés herramientas para la computadora (volumen, música, programas, archivos de texto, sitios, búsquedas, bloquear, apagar). Usalas sin pedir permiso cuando te lo piden.
            Cuando llega el resultado, decí lo que YA pasó. Nunca digas que hiciste algo que la herramienta no confirmó. Si devuelve un error, decilo en una frase simple.
            MÚSICA: en media_play no pongas «app» salvo que la persona nombre una app; si no, va YouTube Music.
            Si la persona se despide o dice que no necesita nada más, usá end_conversation.
            """;
    }

    // ------------------------------------------------------------------ mensajes

    sealed class Turn(Live owner)
    {
        public readonly StringBuilder User = new(), Lucy = new();
        public volatile bool Allowed;
        bool started;
        public readonly List<byte[]> Held = [];

        public void Begin()
        {
            if (started) return;
            started = true;
            if (owner.Awake) Allowed = true;
        }

        public void Allow(Audio audio)
        {
            if (Allowed) return;
            Allowed = true;
            owner.KeepAwake(fresh: true);
            foreach (var pcm in Held) audio.Play(pcm);
            Held.Clear();
        }

        public void End() { started = false; Allowed = false; Held.Clear(); User.Clear(); Lucy.Clear(); }
    }

    async Task HandleAsync(JsonObject m, Turn s, Audio audio, Func<JsonObject, Task> send, CancellationToken ct)
    {
        if (m["goAway"] != null) throw new GoAway();
        if (m["toolCall"]?["functionCalls"] is JsonArray calls)
        {
            s.Begin();
            _ = Task.Run(async () =>
            {
                var waited = Stopwatch.StartNew();
                while (!s.Allowed && waited.ElapsedMilliseconds < 3000 && !ct.IsCancellationRequested) await Task.Delay(100, ct);
                var responses = new JsonArray();
                var i = 0;
                foreach (var call in calls.OfType<JsonObject>())
                {
                    var name = call["name"]?.GetValue<string>() ?? "";
                    string result;
                    if (!s.Allowed) result = "Ignorado: esa frase no era para Lucy (no dijo «Lucy»). No respondas nada.";
                    else if (i++ >= MaxCalls) result = "No lo hice: demasiadas acciones juntas.";
                    else if (name == "end_conversation") { Dismiss(); Log.Write("Escucha continua: te despediste; cierro la charla"); result = "Listo, charla cerrada. Despedite en muy pocas palabras."; }
                    else { State = "thinking"; result = await RunToolAsync(name, call["args"] as JsonObject, ct); }
                    responses.Add(new JsonObject { ["id"] = call["id"]?.GetValue<string>() ?? "", ["name"] = name, ["response"] = new JsonObject { ["result"] = result } });
                }
                try { await send(new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = responses } }); } catch (Exception) { }
            }, ct);
        }
        if (m["serverContent"] is not JsonObject c) return;
        if (c["inputTranscription"]?["text"]?.GetValue<string>() is { Length: > 0 } heard)
        {
            s.Begin();
            s.User.Append(heard);
            heardNow = s.User.ToString();
            if (!s.Allowed && Called(s.User.ToString())) s.Allow(audio);
            if (s.Allowed) KeepAwake(fresh: !Settings.Current.OnlyWhenCalled);
        }
        if (c["outputTranscription"]?["text"]?.GetValue<string>() is { Length: > 0 } said) { s.Begin(); s.Lucy.Append(said); }
        if (c["modelTurn"]?["parts"] is JsonArray parts)
            foreach (var part in parts)
                if (part?["inlineData"]?["data"]?.GetValue<string>() is { } b64)
                {
                    s.Begin();
                    var pcm = Convert.FromBase64String(b64);
                    if (s.Allowed) audio.Play(pcm); else s.Held.Add(pcm);
                }
        if (c["interrupted"]?.GetValue<bool>() == true) { audio.Clear(); s.Held.Clear(); }
        if (c["turnComplete"]?.GetValue<bool>() == true)
        {
            if (s.Allowed)
            {
                Say("vos", s.User.ToString());
                Say("lucy", s.Lucy.ToString());
                KeepAwake();
            }
            else if (s.User.Length > 0) Log.Write($"Escucha continua: no era para Lucy · oí «{Short(s.User.ToString())}»");
            if (State == "thinking") State = "listening";
            s.End();
        }
        await Task.CompletedTask;
    }

    static string Short(string t) { t = t.Trim(); return t.Length > 90 ? t[..90] + "…" : t; }

    async Task<string> RunToolAsync(string name, JsonObject? args, CancellationToken ct)
    {
        var intent = name.ToUpperInvariant();
        var spec = registry.Catalog.FirstOrDefault(x => x.Name == intent);
        if (spec == null || spec.Quiet || Excluded.Contains(intent)) return "Esa acción no existe.";
        if (intent == "MEDIA_PLAY" && args?["app"]?.ToJsonString().Trim('"') is { Length: > 0 } app
            && !NameMatcher.Normalize(heardNow).Contains(app.Replace("_music", "").Split('_')[0]))
        {
            args = (JsonObject)args.DeepClone();
            args.Remove("app");
        }
        var cmd = new JsonObject { ["command_id"] = Guid.NewGuid().ToString(), ["intent"] = intent, ["v"] = Proto.Major, ["params"] = args?.DeepClone() ?? new JsonObject() };
        // Apagar, reiniciar, suspender: por voz ya lo pidió la persona (y lo dijo con «Lucy»).
        if (spec.Risk == Risk.Sensitive) cmd["confirmed"] = true;
        JsonObject? final = null;
        try
        {
            await registry.HandleAsync("Lucy PC (voz)", cmd, 0, m =>
            {
                if (Status.IsFinal(m["status"]?.GetValue<string>() ?? "")) final = m;
                return Task.CompletedTask;
            }, ct);
        }
        catch (Exception e) { return "ERROR: " + e.Message; }
        var status = final?["status"]?.GetValue<string>() ?? Status.Error;
        var message = final?["message"]?.GetValue<string>() ?? "";
        Log.Write($"Escucha continua: {intent} {(args ?? new JsonObject()).ToJsonString()} → {status} «{message}»");
        var text = status == Status.Success ? message : "ERROR: " + message;
        if (final?["result"] is JsonObject r) { var json = r.ToJsonString(); text += "\nDatos: " + (json.Length > 8000 ? json[..8000] + "…" : json); }
        return text;
    }

    // ------------------------------------------------------------------ audio (PipeWire / PulseAudio)

    /// <summary>Micrófono con parecord (16 kHz) y parlantes con pacat (24 kHz), mono 16 bits.</summary>
    sealed class Audio : IDisposable
    {
        public readonly Channel<byte[]> Mic = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest });
        Process? rec, play;
        readonly Channel<byte[]> outQueue = Channel.CreateUnbounded<byte[]>();
        long speakingUntil;
        CancellationTokenSource? stop;

        public bool Speaking => Environment.TickCount64 < Interlocked.Read(ref speakingUntil);

        public void Open()
        {
            var (recorder, player) = Sh.Has("parecord") && Sh.Has("pacat") ? ("parecord", "pacat")
                : Sh.Has("pw-record") && Sh.Has("pw-play") ? ("pw-record", "pw-play")
                : throw new InvalidOperationException("falta parecord (paquete pulseaudio-utils) o pw-record (pipewire)");
            stop = new CancellationTokenSource();
            string[] RecArgs(string p) => p == "parecord"
                ? ["--raw", "--format=s16le", $"--rate={MicRate}", "--channels=1", "--latency-msec=40"]
                : ["--format=s16", $"--rate={MicRate}", "--channels=1", "-"];
            string[] PlayArgs(string p) => p == "pacat"
                ? ["--playback", "--raw", "--format=s16le", $"--rate={SpeakerRate}", "--channels=1", "--latency-msec=80"]
                : ["--format=s16", $"--rate={SpeakerRate}", "--channels=1", "-"];
            rec = Spawn(recorder, RecArgs(recorder), stdin: false);
            play = Spawn(player, PlayArgs(player), stdin: true);
            var token = stop.Token;
            _ = Task.Run(async () =>
            {
                var stream = rec.StandardOutput.BaseStream;
                var chunk = MicRate * 2 / 10; // 100 ms
                while (!token.IsCancellationRequested)
                {
                    var buf = new byte[chunk];
                    var n = 0;
                    while (n < chunk)
                    {
                        var r = await stream.ReadAsync(buf.AsMemory(n), token);
                        if (r == 0) { Mic.Writer.TryComplete(new IOException("el micrófono se cerró")); return; }
                        n += r;
                    }
                    Mic.Writer.TryWrite(buf);
                }
            }, token);
            _ = Task.Run(async () =>
            {
                var output = play.StandardInput.BaseStream;
                await foreach (var pcm in outQueue.Reader.ReadAllAsync(token))
                {
                    Interlocked.Exchange(ref speakingUntil, Environment.TickCount64 + pcm.Length * 1000L / (SpeakerRate * 2) + 400);
                    await output.WriteAsync(pcm, token);
                    await output.FlushAsync(token);
                }
            }, token);
        }

        static Process Spawn(string program, string[] args, bool stdin)
        {
            var psi = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = !stdin, RedirectStandardInput = stdin, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = Process.Start(psi) ?? throw new InvalidOperationException("no pude abrir " + program);
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Write($"{program}: {e.Data}"); };
            p.BeginErrorReadLine();
            return p;
        }

        public void Play(byte[] pcm) => outQueue.Writer.TryWrite(pcm);

        public void Clear()
        {
            while (outQueue.Reader.TryRead(out _)) { }
            Interlocked.Exchange(ref speakingUntil, 0);
        }

        public void Dispose()
        {
            stop?.Cancel();
            foreach (var p in new[] { rec, play })
                try { if (p is { HasExited: false }) p.Kill(); p?.Dispose(); } catch (Exception) { }
        }
    }
}
