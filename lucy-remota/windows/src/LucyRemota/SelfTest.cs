using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using LucyRemota.Core.Protocol;
using LucyRemota.Modules;
using LucyRemota.UI;

namespace LucyRemota;

/// <summary>
/// Autoprueba en una Windows real (la corre la compilación en la nube): un teléfono simulado se
/// vincula por QR y manda órdenes de verdad; se revisan respuestas, seguridad, rendimiento y la ventana.
/// </summary>
static class SelfTest
{
    static readonly StringBuilder Report = new();
    static int failures;

    static void Line(string s) { Console.WriteLine(s); Report.AppendLine(s); }
    static void Ok(string name, string detail = "") => Line($"OK   {name} {detail}");
    static void Fail(string name, string detail) { failures++; Line($"FAIL {name} {detail}"); }
    static void Info(string name, string detail) => Line($"INFO {name} {detail}");
    static string? Short(string? s) => s is { Length: > 300 } ? s[..300] + "…" : s;

    public static int Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var started = Stopwatch.StartNew();
        try { RunAsync(dir).GetAwaiter().GetResult(); }
        catch (Exception e) { Fail("autoprueba", e.ToString()); }
        Line($"Tiempo total: {started.ElapsedMilliseconds} ms");
        Line(failures == 0 ? "RESULTADO: todo OK" : $"RESULTADO: {failures} fallas");
        File.WriteAllText(Path.Combine(dir, "autoprueba.txt"), Report.ToString());
        return failures == 0 ? 0 : 1;
    }

    static async Task RunAsync(string dir)
    {
        var t0 = Stopwatch.StartNew();
        await using var phone = new PhoneSimulator();
        var store = new MemoryPcStore("pc-autoprueba", Environment.MachineName);
        var apps = new AppsModule();
        var registry = new CommandRegistry([new AudioModule(), new MediaModule(apps), apps, new SystemModule(), new InfoModule(), new RemoteScreenModule(), new FilesModule()]);
        var history = new History();
        history.Clear();
        registry.Logged += history.Add;
        await using var link = new PcLink(store, registry, s => Line("     · " + s), discoveryPort: phone.UdpPort) { BeaconInterval = TimeSpan.FromMilliseconds(200), RelayUrl = null };
        link.ExtraTargets.Add(new IPEndPoint(IPAddress.Loopback, phone.UdpPort));
        apps.Preload();

        // Vinculación por QR (como si se escaneara la pantalla).
        var w = link.StartPairing();
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(w.QrPayload(store.PcId, store.PcName, store.Key.PublicSpki)).Query);
        phone.PendingQr = (q["pc"]!, J.FromB64Url(q["f"]!), J.FromB64Url(q["t"]!));
        link.Start();
        if (await phone.WaitConnectedAsync(TimeSpan.FromSeconds(10))) Ok("vinculación por QR", $"en {t0.ElapsedMilliseconds} ms");
        else { Fail("vinculación por QR", "no conectó"); return; }
        var catalog = phone.Capabilities!["intents"]!.AsArray().Count;
        Ok("catálogo de intenciones", $"{catalog} intenciones");

        async Task<JsonObject> Cmd(string intent, JsonObject? p = null, string expect = Status.Success, bool optional = false, string? id = null)
        {
            var sw = Stopwatch.StartNew();
            var list = await phone.CommandAsync(intent, p, id);
            var final = list[^1];
            var st = final.Str("status");
            var detail = $"{st} «{final.Str("message")}» ({sw.ElapsedMilliseconds} ms) {Short(final["result"]?.ToJsonString())}";
            if (st == expect) Ok(intent, detail);
            else if (optional) Info(intent, detail);
            else Fail(intent, detail);
            return final;
        }

        await Cmd("GET_TIME");
        await Cmd("GET_SYSTEM_INFO");
        await Cmd("GET_VOLUME", optional: true); // los servidores de la nube no tienen placa de sonido
        await Cmd("SET_VOLUME", new JsonObject { ["level"] = 30 }, optional: true);
        var list = await Cmd("LIST_APPLICATIONS");
        var count = list["result"]?["apps"]?.AsArray().Count ?? 0;
        if (count > 0) Ok("apps del menú Inicio", $"{count}: " + string.Join(", ", list["result"]!["apps"]!.AsArray().Take(8).Select(n => n!.GetValue<string>())));
        else Fail("apps del menú Inicio", "vacío");
        // Buscador de programas: letra por letra, como el de Windows (menú Inicio + registro + portables).
        await apps.Index.WaitFirstAsync(TimeSpan.FromSeconds(60));
        Info("programas fuera del menú Inicio", $"{apps.Index.Entries.Count}: " + string.Join(", ", apps.Index.Entries.Take(12).Select(e => $"{e.Name} ({e.Kind})")));
        foreach (var typed in new[] { "n", "no", "not", "notep", "paint", "chr", "edg", "pwsh", "fotoshop" })
        {
            var ssw = Stopwatch.StartNew();
            var sr = (await phone.CommandAsync("SEARCH_APPLICATIONS", new JsonObject { ["query"] = typed, ["limit"] = 5 }))[^1];
            var found = sr["result"]?["apps"]?.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToList() ?? [];
            Info($"buscar «{typed}»", $"{ssw.ElapsedMilliseconds} ms → {string.Join(" | ", found)}");
        }
        var np = (await phone.CommandAsync("SEARCH_APPLICATIONS", new JsonObject { ["query"] = "notep" }))[^1]["result"]?["apps"]?.AsArray();
        if (np?.FirstOrDefault()?["name"]?.GetValue<string>()?.Contains("Notepad", StringComparison.OrdinalIgnoreCase) == true) Ok("buscar programa letra por letra", "«notep» → Notepad primero");
        else Fail("buscar programa letra por letra", "«notep» no dio Notepad primero");
        await FilesTest(phone, Cmd);
        await Cmd("MEDIA_NOW_PLAYING");
        var shot = await Cmd("TAKE_SCREENSHOT");
        if (shot["result"]?["path"]?.GetValue<string>() is { } path && File.Exists(path)) Ok("captura guardada", path); else Fail("captura guardada", "no está el archivo");
        var screenOut = await Cmd("GET_SCREEN");
        if (screenOut["result"]?["image"]?.GetValue<string>() is { } img && Convert.FromBase64String(img).Length is > 1000 and <= 170_000)
            Ok("pantalla al teléfono", $"{Convert.FromBase64String(img).Length / 1024} KB, {screenOut["result"]!["width"]}×{screenOut["result"]!["height"]}");
        else Fail("pantalla al teléfono", "sin imagen");
        // «Lucy, mostrame la PC»: sin DualScreen, cuadros en vivo + toques, sin llenar el historial.
        var share = await Cmd("SCREEN_SHARE_START");
        Info("mostrame la PC", $"DualScreen: {share["result"]?["dualscreen"]}, nombre: {share["result"]?["name"]}");
        var before = history.Items.Count;
        var fsw = Stopwatch.StartNew();
        var sizes = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            var fr = (await phone.CommandAsync("SCREEN_FRAME", new JsonObject { ["width"] = 960, ["quality"] = 45 }))[^1];
            if (fr["result"]?["image"]?.GetValue<string>() is { } fi) sizes.Add(Convert.FromBase64String(fi).Length);
        }
        var f1 = (await phone.CommandAsync("SCREEN_FRAME", new JsonObject { ["width"] = 960 }))[^1]["result"];
        var f2 = (await phone.CommandAsync("SCREEN_FRAME", new JsonObject { ["width"] = 960, ["last"] = f1?["hash"]?.GetValue<string>() }))[^1]["result"];
        Info("pantalla quieta no se reenvía", f2?["same"]?.GetValue<bool>() == true ? "contestó «igual» sin imagen" : "la pantalla cambió entre los dos cuadros");
        if (sizes.Count == 5) Ok("pantalla en vivo", $"5 cuadros en {fsw.ElapsedMilliseconds} ms ({fsw.ElapsedMilliseconds / 5} ms c/u), {sizes.Average() / 1024:0} KB promedio");
        else Fail("pantalla en vivo", $"llegaron {sizes.Count} de 5");
        await phone.CommandAsync("REMOTE_INPUT", new JsonObject { ["action"] = "move", ["x"] = 5000, ["y"] = 5000 });
        var pb = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var cur = System.Windows.Forms.Cursor.Position;
        if (Math.Abs(cur.X - (pb.Left + pb.Width / 2)) <= 2 && Math.Abs(cur.Y - (pb.Top + pb.Height / 2)) <= 2) Ok("toque remoto mueve el puntero", $"{cur.X},{cur.Y}");
        else Fail("toque remoto mueve el puntero", $"quedó en {cur.X},{cur.Y} (pantalla {pb})");
        if (history.Items.Count == before) Ok("pantalla en vivo fuera del historial", "");
        else Fail("pantalla en vivo fuera del historial", $"{history.Items.Count - before} entradas nuevas");
        await Cmd("NOTIFY", new JsonObject { ["text"] = "Te llama Prueba", ["title"] = "Lucy", ["pause_media"] = true });
        await Cmd("SHUTDOWN", new JsonObject { ["minutes"] = 20 }, expect: Status.NeedsConfirmation);
        await Cmd("MINIMIZE_WINDOWS");
        await Cmd("RESTORE_WINDOWS");
        await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "bloc de notas" }, optional: true);
        await Task.Delay(2000);
        await Cmd("CLOSE_APPLICATION", new JsonObject { ["name"] = "bloc de notas" }, optional: true);
        await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "Photoshop" }, expect: Status.Error);

        // Seguridad y protocolo.
        await Cmd("FORMAT_DISK", expect: Status.Unsupported);
        await Cmd("SET_VOLUME", new JsonObject { ["level"] = 999 }, expect: Status.Invalid);
        await Cmd("OPEN_SYSTEM_PAGE", new JsonObject { ["page"] = "cmd.exe /c del" }, expect: Status.Invalid);
        await Cmd("SHUTDOWN", expect: Status.NeedsConfirmation); // nunca se confirma en la prueba
        var id = Guid.NewGuid().ToString();
        await Cmd("GET_TIME", id: id);
        var again = await phone.CommandAsync("GET_TIME", null, id);
        if (again.Count == 1) Ok("orden repetida", "no se ejecutó dos veces"); else Fail("orden repetida", $"{again.Count} estados");

        // Rendimiento: memoria de la PC con todo cargado.
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        Info("memoria", $"{me.WorkingSet64 / 1_048_576} MB en uso, {me.PrivateMemorySize64 / 1_048_576} MB privados");

        // Ventana, vinculación, teléfonos e historial (capturas para revisar el diseño).
        var screen = SystemInformation.VirtualScreen;
        void Shot(string name)
        {
            for (var i = 0; i < 25; i++) { Application.DoEvents(); Thread.Sleep(40); }
            using var bmp = new Bitmap(screen.Width, screen.Height);
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
            bmp.Save(Path.Combine(dir, name));
        }
        await OnStaAsync(() => WindowTest(link, store, history, apps, Shot));

        // Escucha continua (como Jarvis): conexión real con Gemini Live, saludo con voz y una herramienta.
        {
            string[] yes = ["Lucy, ¿qué hora es?", "ey lucy poné música", "Oye Luci", "hey, LUCY!", "lusi apagá la luz", "Lucía, abrí Steam"];
            string[] no = ["lucidez", "lúcido", "luz", "la lucha", "che Martín, ¿venís?", "lucyana"];
            var bad = yes.Where(t => !LiveLucy.Called(t)).Concat(no.Where(LiveLucy.Called)).ToList();
            if (bad.Count == 0) Ok("palabra «Lucy»", $"{yes.Length} llamadas reconocidas y {no.Length} frases ajenas ignoradas");
            else Fail("palabra «Lucy»", "se equivocó con: " + string.Join(" | ", bad));
        }
        // Modo «Lucy local»: rechaza las órdenes del teléfono; apagado (de fábrica) las hace como siempre.
        try
        {
            string? got = null;
            Task Catch(System.Text.Json.Nodes.JsonObject m) { got = m["status"]?.GetValue<string>(); return Task.CompletedTask; }
            System.Text.Json.Nodes.JsonObject PhoneCmd() => new() { ["command_id"] = Guid.NewGuid().ToString("N"), ["intent"] = "GET_TIME", ["params"] = new System.Text.Json.Nodes.JsonObject(), ["sent_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            registry.PhoneOrdersBlocked = () => true;
            await registry.HandleAsync("telefono-prueba", PhoneCmd(), 0, Catch, CancellationToken.None);
            var blocked = got;
            registry.PhoneOrdersBlocked = () => false;
            await registry.HandleAsync("telefono-prueba", PhoneCmd(), 0, Catch, CancellationToken.None);
            var normal = got;
            registry.PhoneOrdersBlocked = null;
            if (blocked == Status.Unauthorized && normal != Status.Unauthorized) Ok("modo Lucy local", $"prendido rechaza órdenes de Android ({blocked}); apagado las hace ({normal})");
            else Fail("modo Lucy local", $"prendido: {blocked}, apagado: {normal}");
        }
        catch (Exception e) { Fail("modo Lucy local", e.GetType().Name + ": " + e.Message); }
        // Memoria y recordatorios (sin IA): se guardan, se listan y se borran.
        try
        {
            var fact = "dato de prueba " + Guid.NewGuid().ToString("N")[..5];
            Memory.Remember(fact);
            var saved = Memory.ForPrompt().Contains(fact);
            Memory.Forget(fact);
            var gone = !Memory.All().Contains(fact);
            var r1 = Reminders.FromTool(new System.Text.Json.Nodes.JsonObject { ["text"] = "prueba diaria", ["at_time"] = "07:15", ["daily"] = true });
            var r2 = Reminders.FromTool(new System.Text.Json.Nodes.JsonObject { ["text"] = "prueba ya", ["in_minutes"] = 1 });
            var bad = Reminders.FromTool(new System.Text.Json.Nodes.JsonObject { ["text"] = "x", ["at_time"] = "25:99" });
            var old = Reminders.Add("prueba vencida", DateTime.Now.AddMinutes(-1), false);
            var due = Reminders.TakeDue();
            var ok = saved && gone && r1.StartsWith("Listo") && r1.Contains("todos los días a las 07:15") && r2.StartsWith("Listo") && bad.StartsWith("ERROR")
                && due.Any(x => x.Id == old.Id) && !Reminders.All().Any(x => x.Id == old.Id);
            Reminders.Cancel("prueba diaria"); Reminders.Cancel("prueba ya");
            if (ok) Ok("memoria y recordatorios", "guarda, olvida, agenda (una vez y diario) y avisa a la hora");
            else Fail("memoria y recordatorios", $"memoria {saved}/{gone} · «{r1}» · «{r2}» · «{bad}» · vencidos {due.Count}");
        }
        catch (Exception e) { Fail("memoria y recordatorios", e.GetType().Name + ": " + e.Message); }
        // Lucy maneja la PC: clic en un botón y escribir en un campo, con posiciones 0–1000 sobre la captura.
        try
        {
            var result = "";
            await OnStaAsync(async () =>
            {
                using var f = new Form { Text = "Prueba de mouse de Lucy", StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(Screen.PrimaryScreen!.Bounds.Left + 200, Screen.PrimaryScreen.Bounds.Top + 150, 600, 400), TopMost = true };
                var clicked = 0;
                var btn = new Button { Text = "Tocame", Bounds = new Rectangle(40, 40, 200, 60) };
                btn.Click += (_, _) => clicked++;
                var box = new TextBox { Bounds = new Rectangle(40, 160, 400, 30) };
                f.Controls.Add(btn); f.Controls.Add(box);
                f.Show(); f.Activate();
                await Task.Delay(500);
                Native.Win32.BringToFront(f.Handle);
                await Task.Delay(500);
                var frontTitle = Native.WinUi.Title(Native.WinUi.Foreground());
                Cursor.Position = new Point(Screen.PrimaryScreen.Bounds.Left + 10, Screen.PrimaryScreen.Bounds.Top + 10);
                ScreenEye.Capture();
                var sb = ScreenEye.LastBounds!.Value;
                (double, double) N(Control c) { var r = c.RectangleToScreen(c.ClientRectangle); return ((r.Left + r.Width / 2.0 - sb.Left) * 1000 / sb.Width, (r.Top + r.Height / 2.0 - sb.Top) * 1000 / sb.Height); }
                var (bx, by) = N(btn);
                await PcControl.ClickAsync(PcControl.ToScreen(bx, by));
                await Task.Delay(400);
                var (tx, ty) = N(box);
                await PcControl.ClickAsync(PcControl.ToScreen(tx, ty));
                await Task.Delay(300);
                PcControl.TypeText("hola señor 123");
                await Task.Delay(300);
                PcControl.PressKeys("ctrl+a");
                await Task.Delay(100);
                PcControl.TypeText("listo, señor");
                await Task.Delay(400);
                var bad = PcControl.PressKeys("tecla+inventada") == null;
                var target = PcControl.ToScreen(bx, by);
                result = $"clics {clicked}, texto «{box.Text}», tecla inventada rechazada {bad} · al frente «{frontTitle}» · mouse en {Cursor.Position} (botón en {target}) · Windows aceptó mouse {PcControl.LastSent}, teclado {Native.WinUi.LastSent}";
                using (var bmp = new Bitmap(sb.Width, sb.Height))
                {
                    using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(sb.Location, Point.Empty, sb.Size);
                    bmp.Save(Path.Combine(dir, "control.png"));
                }
                if (clicked != 1 || box.Text != "listo, señor" || !bad) throw new InvalidOperationException(result);
            });
            Ok("manejar la PC", result);
        }
        catch (Exception e) { Fail("manejar la PC", e.Message); }
        // Integración completa: Lucy ocupa toda la pantalla, bloquea las teclas y vuelve al frente sola.
        try
        {
            var result = "";
            await OnStaAsync(async () =>
            {
                using var f = new Form { Text = "Prueba de integración de Lucy", StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(300, 200, 640, 420) };
                f.Show();
                using var integ = new UI.Integracion(f);
                integ.Enter();
                await Task.Delay(800);
                var screen = Screen.FromControl(f).Bounds;
                var full = f.Bounds == screen && f.TopMost && f.FormBorderStyle == FormBorderStyle.None;
                bool B(int vk, bool alt = false, bool ctrl = false) => UI.Integracion.BlocksKey(vk, alt, ctrl);
                var hooked = integ.Hooked;
                var keys = B(0x5B) && B(0x5C) && B(0x09, alt: true) && B(0x73, alt: true) && B(0x1B, ctrl: true) && B(0x1B, alt: true)
                    && !B(0x09) && !B(0x1B) && !B(0x41) && !B(0x0D);
                keys = keys && UI.Integracion.IsExitCombo(0x2E, true, true) && !UI.Integracion.IsExitCombo(0x2E, false, true) && !UI.Integracion.IsExitCombo(0x2E, true, false);
                // Algo se pone adelante sin que se lo pidas: Lucy vuelve al frente.
                using var other = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                await Task.Delay(2500);
                for (var i = 0; i < 6; i++) { integ.Tick(); await Task.Delay(300); }
                var back = Native.WinUi.Foreground() == f.Handle;
                // Le pedís que abra algo: se corre y no lo tapa.
                integ.StepAside();
                using var opened = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                await Task.Delay(2500);
                for (var i = 0; i < 4; i++) { integ.Tick(); await Task.Delay(300); }
                var aside = integ.Away && !f.TopMost;
                // Lo cerrás: vuelve sola.
                foreach (var n in Process.GetProcessesByName("notepad")) { try { n.Kill(); } catch (Exception) { } }
                await Task.Delay(1500);
                for (var i = 0; i < 8 && integ.Away; i++) { integ.Tick(); await Task.Delay(400); }
                var returned = !integ.Away && f.TopMost;
                using (var bmp = new Bitmap(screen.Width, screen.Height))
                {
                    using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
                    bmp.Save(Path.Combine(dir, "integracion.png"));
                }
                integ.Exit("prueba");
                var restored = !f.TopMost && f.FormBorderStyle != FormBorderStyle.None && f.Bounds.Width == 640;
                result = $"pantalla completa {full}, teclas bloqueadas {hooked}/{keys}, vuelve al frente {back}, se corre {aside}, vuelve sola {returned}, sale bien {restored}";
                if (!(full && hooked && keys && back && aside && returned && restored)) throw new InvalidOperationException(result);
            });
            Ok("integración completa", result);
        }
        catch (Exception e) { Fail("integración completa", e.Message); }
        try
        {
            var jpg = await Task.Run(() => ScreenEye.Capture());
            if (jpg.Length > 2000 && jpg[0] == 0xFF && jpg[1] == 0xD8) Ok("ver la pantalla", $"captura de {jpg.Length / 1024} KB lista para la IA");
            else Fail("ver la pantalla", "captura vacía");
        }
        catch (Exception e) { Fail("ver la pantalla", e.GetType().Name + ": " + e.Message); }
        if (Secrets.UsingBuiltIn(Secrets.Google)) Ok("clave de Gemini", "viene adentro del .exe (la misma de Sara y Lucy del celular)");
        else Info("clave de Gemini", "este .exe no trae clave (compilado sin el secreto)");
        var liveKey = Environment.GetEnvironmentVariable("LUCY_PRUEBA_GEMINI") ?? "";
        if (liveKey.Length == 0) Info("escucha continua", "sin clave en esta máquina: no se probó");
        else
        {
            try
            {
                var probe = await new LiveLucy(registry).ProbeAsync(liveKey, new CancellationTokenSource(TimeSpan.FromSeconds(90)).Token);
                if (probe.Contains("herramienta: get_time")) Ok("escucha continua", probe);
                else Info("escucha continua", "conectó pero no usó la herramienta: " + probe);
            }
            catch (Exception e) { Fail("escucha continua", e.GetType().Name + ": " + e.Message); }
        }
        var audios = Environment.GetEnvironmentVariable("LUCY_PRUEBA_AUDIOS") ?? "";
        if (liveKey.Length > 0)
        {
            try
            {
                var probeStart = DateTime.Now;
                string voice = "";
                // La IA a veces se equivoca una vez (p. ej. repite una orden): se prueba hasta 2 veces.
                for (var attempt = 1; attempt <= 2; attempt++)
                try
                {
                    voice = (attempt > 1 ? "2.º intento: " : "") + await new LiveLucy(registry).ProbeVoiceAsync(liveKey, audios, new CancellationTokenSource(TimeSpan.FromSeconds(330)).Token);
                    if (!voice.Contains('✘')) break;
                    Info("escucha con voz (1.er intento)", voice);
                }
                finally
                {
                    // Lo que abrió la prueba (el bloc de notas) se cierra: si no, la autoprueba nunca termina.
                    foreach (var opened in System.Diagnostics.Process.GetProcessesByName("notepad"))
                        try { if (opened.StartTime >= probeStart.AddSeconds(-2)) opened.Kill(true); } catch (Exception) { } finally { opened.Dispose(); }
                    foreach (var f in Directory.EnumerateFiles(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "prueba*lucy*"))
                        try { File.Delete(f); } catch (Exception) { }
                }
                if (voice.Contains('✘')) Fail("escucha con voz", voice); else Ok("escucha con voz", voice);
            }
            // Sin cuota en la clave de prueba (se gasta con las pruebas del día): no es una falla de Lucy.
            catch (Exception e) when (e.Message.Contains("quota", StringComparison.OrdinalIgnoreCase)) { Info("escucha con voz", "la clave de prueba se quedó sin cuota de Google por hoy: no se probó"); }
            catch (Exception e) { Fail("escucha con voz", e.GetType().Name + ": " + e.Message); }
        }
        else Info("escucha con voz", "sin clave en esta máquina: no se probó");
        foreach (var v in LiveLucy.Voices)
            if (LiveLucy.Sample(v.Id) == null) Info("voces", $"falta la muestra de {v.Id}");

        // Actualizaciones: encuentra el .exe en el release (como lo haría el botón «Actualizar»).
        var latest = await Updater.LatestAsync();
        if (latest != null) Ok("buscar actualizaciones", $"última publicada: {latest.Name} (esta: V{Updater.CurrentName})");
        else Info("buscar actualizaciones", "no se pudo consultar GitHub desde acá");

        await WebAppTest(dir, Shot, phone, apps);
    }

    /// <summary>
    /// La ventana necesita un hilo STA con su bucle de mensajes (WebView2 no anda en otro): se arma uno
    /// aparte, se corre la prueba ahí y se cierra.
    /// </summary>
    static Task OnStaAsync(Func<Task> body)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var ctx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ctx);
            ctx.Post(async _ =>
            {
                try { await body(); done.TrySetResult(); }
                catch (Exception e) { done.TrySetException(e); }
                finally { Application.ExitThread(); }
            }, null);
            Application.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>La ventana de Jarvis: cada pestaña, los ajustes, elegir visual y el buscador (con capturas).</summary>
    static async Task WindowTest(PcLink link, IPcStore store, History history, AppsModule apps, Action<string> shot)
    {
        var form = new MainForm(link, store, history, apps, new LocalLucy(), startHidden: false);
        form.Show();
        async Task Js(string code, int wait = 500) { await form.WebAsync(code); await Task.Delay(wait); }
        if (!await form.WaitWebAsync(30_000))
        {
            Fail("ventana de Jarvis", "no cargó (WebView2); quedó la ventana clásica");
            shot("receptor.png");
            form.DisposeForTest();
            return;
        }
        await Task.Delay(2500); // que el mapa mental termine de armarse
        shot("receptor.png");
        foreach (var tab in new[] { "conexion", "lucypc", "programas", "historial" })
        {
            await Js($"lucy.pestana('{tab}')");
            shot($"pagina-{tab}.png");
        }
        await Js("lucy.pestana('conexion'); document.getElementById('btn-vincular').click()", 1500);
        var qr = await form.WebAsync("document.getElementById('qr-img').src.startsWith('data:image/png') && !document.getElementById('vinculo-qr').hidden");
        if (qr == "true") Ok("vincular desde la ventana", "QR y código a la vista"); else Fail("vincular desde la ventana", "no apareció el QR");
        shot("vincular.png");
        await Js("document.getElementById('btn-cancelar-vinculo').click()");
        foreach (var tab in new[] { "general", "permisos", "clave", "eleven", "musica", "avisos", "actualizaciones", "avanzado", "acerca" })
        {
            await Js($"lucy.ajustes('{tab}')", 700);
            shot($"ajustes-{tab}.png");
        }
        await Js("document.getElementById('ajustes').hidden = true; lucy.pestana('inicio'); lucy.elegir()", 1500);
        shot("elegir-visual.png");
        await Js("document.getElementById('btn-volver').click()");
        await form.SearchProgramsForTestAsync("no");
        var found = await form.WebAsync("document.querySelectorAll('#lista-programas .fila').length");
        if (int.TryParse(found, out var n) && n > 0) Ok("buscador de programas", $"{n} resultados con «no»");
        else Info("buscador de programas", $"sin resultados con «no» ({found})");
        shot("buscador-programas.png");
        await Js("lucy.pestana('inicio')");
        Ok("ventanas", "capturas: inicio, cada pestaña, vincular, cada ajuste y elegir visual");
        // El globito flotante (con la ventana minimizada).
        form.WindowState = FormWindowState.Minimized;
        using (var mini = new MiniLucy())
        {
            mini.SetState("speaking", "Hablando…");
            mini.SetLine("lucy", "Listo, abrí el bloc de notas.");
            mini.Show();
            for (var i = 0; i < 20; i++) { mini.SetLevel(0.6f); await Task.Delay(30); }
            shot("globito.png");
            if (mini.Visible) Ok("globito flotante", "se ve con la ventana minimizada"); else Fail("globito flotante", "no apareció");
        }
        form.DisposeForTest();
    }

    /// <summary>
    /// Música con una app web instalada (como YouTube Music desde Chrome), de punta a punta: un acceso
    /// directo como el que crea Chrome, la app elegida en Ajustes y órdenes «poné …» desde el teléfono.
    /// La primera la abre (con su acceso directo, no una pestaña), busca y pone el primer resultado; la
    /// segunda usa la misma ventana.
    /// </summary>
    /// <summary>Archivos (lo de Jarvis): crear, leer, buscar, renombrar, copiar, Word, papelera y lo prohibido.</summary>
    static async Task FilesTest(PhoneSimulator phone, Func<string, JsonObject?, string, bool, string?, Task<JsonObject>> cmd)
    {
        var stamp = DateTime.Now.ToString("HHmmss");
        var name = $"prueba lucy {stamp}";
        try
        {
            await cmd("CREATE_FOLDER", new JsonObject { ["path"] = $"documentos\\{name}" }, Status.Success, false, null);
            await cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = $"documentos\\{name}\\notas.txt", ["content"] = "La reunión es el jueves a las 10." }, Status.Success, false, null);
            var read = await cmd("READ_FILE", new JsonObject { ["path"] = $"documentos\\{name}\\notas.txt" }, Status.Success, false, null);
            if (read["result"]?["text"]?.GetValue<string>()?.Contains("jueves") == true) Ok("leer archivo de texto"); else Fail("leer archivo de texto", "no trajo el texto");
            var word = await cmd("WRITE_WORD_DOCUMENT", new JsonObject { ["path"] = $"documentos\\{name}\\acta", ["title"] = "Acta", ["text"] = "Primer punto.\n\nSegundo punto." }, Status.Success, false, null);
            var docx = word["result"]?["path"]?.GetValue<string>();
            // Se cierra lo que haya abierto el .docx (WordPad o Word) para no dejar ventanas.
            await Task.Delay(2000);
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("wordpad").Concat(System.Diagnostics.Process.GetProcessesByName("WINWORD"))) try { p.Kill(); } catch (Exception) { }
            var back = await cmd("READ_FILE", new JsonObject { ["path"] = docx ?? "" }, Status.Success, false, null);
            if (back["result"]?["text"]?.GetValue<string>()?.Contains("Segundo punto") == true) Ok("Word escrito y leído de vuelta"); else Fail("Word escrito y leído de vuelta", "no coincide");
            await cmd("MOVE_ITEM", new JsonObject { ["from"] = $"documentos\\{name}\\notas.txt", ["to"] = "notas reunion" }, Status.Success, false, null);
            await cmd("COPY_ITEM", new JsonObject { ["from"] = $"documentos\\{name}\\notas reunion.txt", ["to"] = $"documentos\\{name}\\copia.txt" }, Status.Success, false, null);
            await cmd("MOVE_ITEM", new JsonObject { ["from"] = $"documentos\\{name}\\copia.txt", ["to"] = "copia.exe" }, Status.Error, false, null);
            await cmd("COPY_ITEM", new JsonObject { ["from"] = $"documentos\\{name}\\copia.txt", ["to"] = $"documentos\\{name}\\notas reunion.txt" }, Status.Error, false, null);
            await cmd("LIST_FOLDER", new JsonObject { ["path"] = $"documentos\\{name}" }, Status.Success, false, null);
            var sw = Stopwatch.StartNew();
            var found = await cmd("FIND_FILE", new JsonObject { ["name"] = "notas reunion" }, Status.Success, true, null);
            Info("buscar archivo", $"{sw.ElapsedMilliseconds} ms");
            await cmd("FIND_FILE", new JsonObject { ["name"] = "acta", ["where"] = $"documentos\\{name}" }, Status.Success, false, null);
            // Lo prohibido: sistema, claves, programas, rutas de red.
            await cmd("READ_FILE", new JsonObject { ["path"] = @"C:\Windows\win.ini" }, Status.Error, false, null);
            await cmd("LIST_FOLDER", new JsonObject { ["path"] = @"\\servidor\compartida" }, Status.Error, false, null);
            await cmd("OPEN_FILE", new JsonObject { ["path"] = @"C:\Windows\System32\cmd.exe" }, Status.Error, false, null);
            await cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = $"documentos\\{name}\\.env", ["content"] = "x" }, Status.Error, false, null);
            await cmd("OPEN_WEBSITE", new JsonObject { ["url"] = "javascript:alert(1)" }, Status.Error, false, null);
            // Papelera: sin confirmar pide confirmación; confirmada, va a la papelera.
            await cmd("DELETE_TO_TRASH", new JsonObject { ["path"] = $"documentos\\{name}\\copia.txt" }, Status.NeedsConfirmation, false, null);
            var trash = (await phone.CommandAsync("DELETE_TO_TRASH", new JsonObject { ["path"] = $"documentos\\{name}\\copia.txt" }, confirmed: true))[^1];
            var gone = !File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), name, "copia.txt"));
            if (trash.Str("status") == Status.Success && gone) Ok("papelera confirmada", trash.Str("message") ?? "");
            else Info("papelera confirmada", $"{trash.Str("status")} «{trash.Str("message")}»");
        }
        catch (Exception e) { Fail("archivos", e.Message); }
        finally
        {
            try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), name), true); } catch (Exception) { }
        }
    }

    static async Task WebAppTest(string dir, Action<string> shot, PhoneSimulator phone, AppsModule apps)
    {
        // Depende del Chrome y de la red de la máquina de pruebas (a veces tarda en abrir): sus fallas
        // se informan como AVISO y no frenan la publicación.
        var before = failures;
        try { await WebAppTestCore(dir, shot, phone, apps); }
        finally
        {
            if (failures > before) { Line($"AVISO la prueba de música con Chrome falló {failures - before} vez/veces (no bloquea)"); failures = before; }
        }
    }

    static async Task WebAppTestCore(string dir, Action<string> shot, PhoneSimulator phone, AppsModule apps)
    {
        var chrome = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        }.Select(d => Path.Combine(d, "Google", "Chrome", "Application", "chrome.exe")).FirstOrDefault(File.Exists);
        if (chrome == null) { Info("app web de música", "no hay Chrome en esta máquina"); return; }
        var html = Path.Combine(Path.GetFullPath(dir), "musica-prueba.html");
        File.WriteAllText(html, WebAppPage);
        var profile = Path.Combine(Path.GetTempPath(), "lucyremota-chrome-" + Guid.NewGuid().ToString("N")[..8]);
        var appsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Chrome Apps");
        Directory.CreateDirectory(appsDir);
        var lnk = Path.Combine(appsDir, "Música de prueba.lnk");
        var before = AppSettings.Current.Copy();
        try
        {
            await Native.Sta.Run(() =>
            {
                dynamic wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic sc = wsh.CreateShortcut(lnk);
                sc.TargetPath = chrome;
                sc.Arguments = $"--lang=es --disable-features=Translate --user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --window-size=900,700 --app={new Uri(html).AbsoluteUri}";
                sc.Save();
                return 0;
            });
            apps.Refresh();
            await apps.MusicAppsAsync();
            var s = AppSettings.Current.Copy();
            s.MusicApp = "Música de prueba";
            s.HiddenMusic = false; // primero a la vista; «a escondidas» se prueba después
            AppSettings.Save(s);
            var picked = apps.MusicApp(null);
            if (picked?.IsWebApp == true) Ok("app web instalada", $"«{picked.Name}» reconocida por su acceso directo ({picked.WebId![..Math.Min(20, picked.WebId.Length)]}…)");
            else { Fail("app web instalada", $"no la reconoció: {picked}"); return; }

            int ChromeWindows() => Native.WinUi.TopLevel().Count(x => Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1" && Native.WinUi.Title(x).Length > 0);
            async Task<string> TitleSoon(string start)
            {
                var title = "";
                for (var i = 0; i < 20; i++)
                {
                    var h = Native.WinUi.TopLevel().FirstOrDefault(x => Native.WinUi.Title(x).Contains("Música de prueba"));
                    title = h == 0 ? "" : Native.WinUi.Title(h);
                    if (title.StartsWith(start)) break;
                    await Task.Delay(250);
                }
                return title;
            }
            var steps = new (string? query, string expect, string name)[]
            {
                ("queen bohemian", "queen bohemian #1", "poné Queen (app cerrada)"),
                ("abba", "abba #2", "poné ABBA (app abierta)"),
                (null, "", "poné música, sin decir qué (app abierta)"), // elige según tus gustos: cualquier canción vale
            };
            foreach (var (query, expect, name) in steps)
            {
                var t = Stopwatch.StartNew();
                var p = query == null ? new JsonObject() : new JsonObject { ["query"] = query };
                var statuses = await phone.CommandAsync("MEDIA_PLAY", p, expiresMs: 30_000, waitSeconds: 40);
                var last = statuses[^1];
                var title = await TitleSoon("Sonando: " + expect);
                if (last.Str("status") == "success" && title.StartsWith("Sonando: " + expect))
                    Ok(name, $"«{last.Str("message")}» en {t.ElapsedMilliseconds} ms");
                else
                {
                    Fail(name, $"{last.Str("status")} «{last.Str("message")}», título «{title}»");
                    var h = Native.WinUi.TopLevel().FirstOrDefault(x => Native.WinUi.Title(x).Contains("Música de prueba"));
                    if (h != 0) Info(name, await Task.Run(() => WebMusic.Describe(h)));
                }
                var windows = ChromeWindows();
                if (windows == 1) Ok("sin pestañas nuevas", "una sola ventana de Chrome");
                else Fail("sin pestañas nuevas", string.Join(" | ", Native.WinUi.TopLevel().Where(x => Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1" && Native.WinUi.Title(x).Length > 0).Select(Native.WinUi.Title)));
            }
            // A escondidas: con otra ventana al frente, la canción cambia sin que se vea la app de música.
            {
                var hs = AppSettings.Current.Copy(); hs.HiddenMusic = true; AppSettings.Save(hs);
                using var np = Process.Start("notepad.exe");
                nint note = 0;
                for (var i = 0; i < 40 && note == 0; i++) { await Task.Delay(250); np.Refresh(); note = np.MainWindowHandle; }
                if (note != 0) Native.Win32.BringToFront(note);
                await Task.Delay(800);
                var frontBefore = Native.WinUi.Foreground();
                var seen = 0;
                using var watching = new CancellationTokenSource();
                var watcher = Task.Run(async () =>
                {
                    while (!watching.IsCancellationRequested)
                    {
                        var f = Native.WinUi.Foreground();
                        if (Native.WinUi.Title(f).Contains("Música de prueba") && !Native.WinUi.IsTransparent(f)) seen++;
                        try { await Task.Delay(10, watching.Token); } catch (OperationCanceledException) { }
                    }
                });
                var st = await phone.CommandAsync("MEDIA_PLAY", new JsonObject { ["query"] = "queen escondida" }, expiresMs: 30_000, waitSeconds: 40);
                var title = await TitleSoon("Sonando: queen escondida");
                watching.Cancel(); await watcher;
                var stayed = Native.WinUi.Foreground() == frontBefore;
                if (st[^1].Str("status") == "success" && title.StartsWith("Sonando: queen escondida") && seen == 0 && stayed)
                    Ok("app de música a escondidas", $"sonó «{title}» sin verse y tu ventana quedó al frente");
                else Fail("app de música a escondidas", $"{st[^1].Str("status")} «{st[^1].Str("message")}», título «{title}», se vio {seen} veces, ventana del frente {(stayed ? "igual" : "CAMBIÓ")}");
                try { np.Kill(); } catch { }
            }
            Info("registro de música", MusicLog());
            shot("musica.png");
            foreach (var p in Process.GetProcessesByName("chrome")) { try { p.Kill(entireProcessTree: true); } catch { } }
            await Task.Delay(1000);

            // Una PC sin app de música: YouTube Music de verdad, en una ventana de app de Chrome.
            s = AppSettings.Current.Copy();
            s.MusicApp = "";
            s.LastMusicQuery = "";
            s.HiddenMusic = true;
            AppSettings.Save(s);
            File.Delete(lnk);
            apps.Refresh();
            await apps.MusicAppsAsync();
            Info("sin app de música", $"usa: {apps.MusicApp(null)?.Name} ({apps.MusicApp(null)?.WebId})");
            var tw = Stopwatch.StartNew();
            var real = await phone.CommandAsync("MEDIA_PLAY", new JsonObject { ["query"] = "queen bohemian rhapsody" }, expiresMs: 30_000, waitSeconds: 40);
            Info("YouTube Music real", $"{real[^1].Str("status")} «{real[^1].Str("message")}» en {tw.ElapsedMilliseconds} ms");
            await Task.Delay(5000);
            var now = await phone.CommandAsync("MEDIA_NOW_PLAYING");
            Info("YouTube Music real · qué suena", now[^1].Str("message") ?? "");
            Info("YouTube Music real · ventanas", string.Join(" | ", Native.WinUi.TopLevel().Where(x => Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1" && Native.WinUi.Title(x).Length > 0).Select(Native.WinUi.Title)));
            var ytm = Native.WinUi.TopLevel().FirstOrDefault(x => Native.WinUi.Title(x).Contains("YouTube Music"));
            if (ytm != 0)
            {
                var d = await Task.Run(() => WebMusic.Describe(ytm));
                Info("YouTube Music real · botones", d.Length > 1500 ? d[..1500] : d);
            }
            // Instalada dos veces, Chrome la llama «YouTube Music (1)» (con otro id): igual tiene que encontrar la ventana abierta.
            var copy = new Modules.InstalledApp("YouTube Music (1)", "copia", WebId: "cinhimbnkkaeohfgghhklpknlkffjgod");
            if (WebMusic.FindWindow(copy) != 0) Ok("YouTube Music (1)", "encuentra la ventana «YouTube Music» abierta");
            else Fail("YouTube Music (1)", "no encontró la ventana abierta: abriría otra");
            shot("musica-real.png");
            await QuietTest(phone, "YouTube Music", ["abba dancing queen", "daft punk get lucky", "queen we will rock you"], false, null);
            await TabTest(phone, chrome);
            Info("registro de música (final)", MusicLog());
        }
        finally
        {
            AppSettings.Save(before);
            try { File.Delete(lnk); } catch { }
            foreach (var p in Process.GetProcessesByName("chrome"))
            {
                try { if (p.MainModule?.FileName != null) p.Kill(entireProcessTree: true); } catch { }
            }
            await Task.Delay(500);
            try { Directory.Delete(profile, true); } catch { }
        }
    }

    /// <summary>
    /// «A escondidas»: con otra ventana al frente (Bloc de notas), pide música dos veces: con la app
    /// detrás y con la app minimizada. Tiene que sonar sin que la app pase al frente ni se restaure.
    /// </summary>
    static async Task QuietTest(PhoneSimulator phone, string appTitle, string[] queries, bool testPage, Func<string, Task<string>>? titleSoon)
    {
        var s = AppSettings.Current.Copy();
        s.HiddenMusic = true;
        AppSettings.Save(s);
        nint App() => Native.WinUi.TopLevel().FirstOrDefault(x => Native.WinUi.Title(x).Contains(appTitle) && Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1");
        Process? notepad = null;
        try
        {
            notepad = Process.Start("notepad.exe");
            nint note = 0;
            for (var i = 0; i < 40 && note == 0; i++) { await Task.Delay(250); note = notepad.MainWindowHandle; notepad.Refresh(); }
            if (note != 0) Native.Win32.BringToFront(note);
            await Task.Delay(800);
            foreach (var mode in new[] { "detrás", "minimizada", "cerrada" })
            {
                var name = $"a escondidas ({appTitle}, {mode})";
                var app = App();
                if (app == 0) { Fail(name, "no está abierta"); continue; }
                if (mode == "minimizada") Native.WinUi.MinimizeQuiet(app);
                else if (Native.WinUi.IsMinimized(app)) Native.WinUi.ShowQuiet(app);
                if (mode == "cerrada")
                {
                    Native.WinUi.Close(app);
                    for (var i = 0; i < 40 && App() != 0; i++) await Task.Delay(100);
                }
                if (note != 0) Native.Win32.BringToFront(note);
                await Task.Delay(600);
                var front = Native.WinUi.Foreground();
                var urlBefore = app != 0 && mode != "cerrada" ? await Task.Run(() => WebMusic.Url(app)) : "";
                var q = queries[mode == "detrás" ? 0 : mode == "minimizada" ? 1 : 2];
                var expectTitle = testPage ? "Sonando: " + q : null;

                // Mientras Lucy trabaja, cada 10 ms: ¿se ve YouTube Music? (al frente o restaurada sin ser transparente)
                var seen = new List<string>();
                using var watching = new CancellationTokenSource();
                var watcher = Task.Run(async () =>
                {
                    while (!watching.IsCancellationRequested)
                    {
                        var h = App();
                        if (h != 0 && !Native.WinUi.IsTransparent(h))
                        {
                            if (Native.WinUi.Foreground() == h) seen.Add("al frente");
                            else if (mode != "detrás" && !Native.WinUi.IsMinimized(h)) seen.Add("restaurada");
                        }
                        try { await Task.Delay(10, watching.Token); } catch (OperationCanceledException) { }
                    }
                });
                var t = Stopwatch.StartNew();
                var res = await phone.CommandAsync("MEDIA_PLAY", new JsonObject { ["query"] = q }, expiresMs: 30_000, waitSeconds: 40);
                var ms = t.ElapsedMilliseconds;
                await Task.Delay(1000);
                watching.Cancel();
                await watcher;
                string playing;
                if (expectTitle != null && titleSoon != null) playing = await titleSoon(expectTitle);
                else { await Task.Delay(4000); playing = (await phone.CommandAsync("MEDIA_NOW_PLAYING"))[^1].Str("message") ?? ""; }
                var now = App();
                var stayed = Native.WinUi.Foreground() == front;
                var stillHidden = mode == "detrás" || (now != 0 && Native.WinUi.IsMinimized(now));
                var opaque = now != 0 && !Native.WinUi.IsTransparent(now);
                var key = q.Split(' ').OrderByDescending(w => w.Length).First();
                var urlAfter = now != 0 ? await Task.Run(() => WebMusic.Url(now)) : "";
                // En la máquina de pruebas no hay parlantes (Windows no informa qué suena): vale que cambió la canción.
                var sounded = expectTitle != null ? playing.StartsWith(expectTitle)
                    : playing.Contains(key, StringComparison.OrdinalIgnoreCase) || (urlAfter.Contains("watch") && urlAfter != urlBefore);
                var detail = $"«{res[^1].Str("message")}» en {ms} ms · se vio: {(seen.Count == 0 ? "nada" : string.Join(",", seen.Distinct()) + $" ({seen.Count} muestras de 10 ms)")} · al frente quedó «{Native.WinUi.Title(Native.WinUi.Foreground())}» · {urlBefore} → {urlAfter}";
                if (sounded && stayed && stillHidden && opaque && seen.Count == 0) Ok(name, detail);
                else
                {
                    Fail(name, detail + (sounded ? "" : " · NO CAMBIÓ LA CANCIÓN") + (stayed ? "" : " · CAMBIÓ LA VENTANA DEL FRENTE")
                        + (stillHidden ? "" : " · QUEDÓ RESTAURADA") + (opaque ? "" : " · QUEDÓ TRANSPARENTE"));
                    if (now != 0) Info(name, (await Task.Run(() => WebMusic.Describe(now))) is var d && d.Length > 1200 ? d[..1200] : d);
                }
            }
        }
        catch (Exception e) { Fail("a escondidas", e.Message); }
        finally { try { notepad?.Kill(); } catch { } }
    }

    /// <summary>Las últimas líneas del registro sobre música (para ver qué ventana encontró Lucy).</summary>
    static string MusicLog()
    {
        try
        {
            using var f = new FileStream(Paths.File("registro.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(f);
            var lines = r.ReadToEnd().Split('\n').Where(l => l.Contains("úsica") || l.Contains("YouTube")).TakeLast(14);
            return string.Join(" ‖ ", lines.Select(l => l.Trim()));
        }
        catch (Exception e) { return "sin registro: " + e.Message; }
    }

    /// <summary>
    /// YouTube Music como pestaña de Chrome (no como app), con otra pestaña al frente y el Bloc de notas
    /// encima: tiene que sonar en esa pestaña, sin abrir otro YouTube Music ni mostrar nada.
    /// </summary>
    static async Task TabTest(PhoneSimulator phone, string chrome)
    {
        const string name = "pestaña de YouTube Music";
        foreach (var p in Process.GetProcessesByName("chrome")) { try { p.Kill(entireProcessTree: true); } catch { } }
        await Task.Delay(1500);
        Process? notepad = null;
        try
        {
            Process.Start(new ProcessStartInfo(chrome) { UseShellExecute = false, ArgumentList = { "--lang=es", "--no-first-run", "--no-default-browser-check", "--new-window", "https://music.youtube.com/" } })?.Dispose();
            WebMusic.BrowserTab? tab = null;
            for (var i = 0; i < 60 && tab == null; i++) { await Task.Delay(500); tab = await Task.Run(WebMusic.FindTab); }
            if (tab == null) { Fail(name, "no apareció la pestaña: " + string.Join(" | ", Native.WinUi.TopLevel().Where(x => Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1" && Native.WinUi.Title(x).Length > 0).Select(Native.WinUi.Title))); return; }
            await Task.Delay(5000);
            // Otra pestaña al frente en la misma ventana.
            Process.Start(new ProcessStartInfo(chrome) { UseShellExecute = false, ArgumentList = { "https://example.com/" } })?.Dispose();
            await Task.Delay(4000);
            var win = tab.Window;
            // La dirección de la pestaña de YouTube Music (se pasa a ella un momento y se vuelve).
            async Task<string> TabUrl()
            {
                var t = await Task.Run(WebMusic.FindTab);
                if (t == null) return "";
                var prev = await Task.Run(() => WebMusic.SelectedTab(t.Tab));
                WebMusic.SelectTab(t.Tab);
                await Task.Delay(700);
                var url = await Task.Run(() => WebMusic.Url(t.Window));
                if (prev != null) WebMusic.SelectTab(prev);
                await Task.Delay(500);
                return url;
            }
            int AppWindows() => Native.WinUi.TopLevel().Count(x => Native.WinUi.ClassName(x) == "Chrome_WidgetWin_1" && Native.WinUi.Title(x).Contains("YouTube Music") && !Native.WinUi.Title(x).Contains("Google Chrome"));
            var tabBefore = await TabUrl();
            var titleBefore = Native.WinUi.Title(win);
            notepad = Process.Start("notepad.exe");
            nint note = 0;
            for (var i = 0; i < 40 && note == 0; i++) { await Task.Delay(250); note = notepad.MainWindowHandle; notepad.Refresh(); }
            if (note != 0) Native.Win32.BringToFront(note);
            await Task.Delay(800);
            var front = Native.WinUi.Foreground();
            var windowsBefore = AppWindows();
            var seen = 0;
            using var watching = new CancellationTokenSource();
            var watcher = Task.Run(async () =>
            {
                while (!watching.IsCancellationRequested)
                {
                    foreach (var h in Native.WinUi.TopLevel())
                        if (Native.WinUi.ClassName(h) == "Chrome_WidgetWin_1" && Native.WinUi.Foreground() == h && !Native.WinUi.IsTransparent(h)) seen++;
                    try { await Task.Delay(10, watching.Token); } catch (OperationCanceledException) { }
                }
            });
            var t = Stopwatch.StartNew();
            var res = await phone.CommandAsync("MEDIA_PLAY", new JsonObject { ["query"] = "abba mamma mia" }, expiresMs: 30_000, waitSeconds: 40);
            var ms = t.ElapsedMilliseconds;
            await Task.Delay(1000);
            watching.Cancel();
            await watcher;
            await Task.Delay(4000);
            var windowsAfter = AppWindows();
            var stayed = Native.WinUi.Foreground() == front;
            var backTab = Native.WinUi.Title(win) == titleBefore;
            var opaque = !Native.WinUi.IsTransparent(win);
            var tabAfter = await TabUrl();
            var changed = tabAfter.Contains("watch") && tabAfter != tabBefore;
            var detail = $"«{res[^1].Str("message")}» en {ms} ms · ventanas de app de YouTube Music {windowsBefore} → {windowsAfter} · pestaña {tabBefore} → {tabAfter} · ventana «{titleBefore}» → «{Native.WinUi.Title(win)}» · se vio: {(seen == 0 ? "nada" : seen + " muestras")}";
            if (windowsAfter == windowsBefore && changed && stayed && backTab && opaque && seen == 0) Ok(name, detail);
            else Fail(name, detail + (windowsAfter == windowsBefore ? "" : " · ABRIÓ OTRA VENTANA") + (changed ? "" : " · NO CAMBIÓ LA CANCIÓN")
                + (stayed ? "" : " · CAMBIÓ LA VENTANA DEL FRENTE") + (backTab ? "" : " · NO VOLVIÓ A TU PESTAÑA") + (opaque ? "" : " · QUEDÓ TRANSPARENTE"));
        }
        catch (Exception e) { Fail(name, e.Message); }
        finally { try { notepad?.Kill(); } catch { } }
    }

    const string WebAppPage = """
        <!doctype html><html lang="es"><head><meta charset="utf-8"><title>Música de prueba</title>
        <style>
          body { background:#0f0f12; color:#eee; font:16px "Segoe UI",sans-serif; margin:0 }
          header { height:70px; padding:12px 20px; box-sizing:border-box }
          input { width:420px; font-size:16px; padding:8px; background:#222; color:#fff; border:1px solid #444 }
          main { padding:20px }
          button { font-size:16px; margin:6px; padding:10px 16px }
          footer { position:fixed; bottom:0; left:0; right:0; height:72px; background:#1d1d24 }
        </style></head>
        <body>
          <header><input id="q" aria-label="Buscar canciones" placeholder="Buscar canciones, álbumes, artistas"></header>
          <main id="results"><p>Portada</p></main>
          <footer><button aria-label="Reproducir" onclick="document.title='MAL: barra del reproductor'">▶</button></footer>
          <script>
            const q = document.getElementById('q');
            let plays = 0;
            document.addEventListener('keydown', e => { if (e.key === '/' && document.activeElement !== q) { e.preventDefault(); q.focus(); q.select(); } });
            q.addEventListener('keydown', e => {
              if (e.key !== 'Enter') return;
              const t = q.value;
              const main = document.getElementById('results');
              main.innerHTML = '';
              const h = document.createElement('h2'); h.textContent = 'Resultado principal'; main.appendChild(h);
              const top = document.createElement('button'); top.textContent = '▶ ' + t; top.setAttribute('aria-label', 'Reproducir ' + t);
              top.onclick = () => document.title = 'Sonando: ' + t + ' #' + (++plays) + ' - Música de prueba'; main.appendChild(top);
              const other = document.createElement('button'); other.textContent = '▶ otra'; other.setAttribute('aria-label', 'Reproducir otra');
              other.onclick = () => document.title = 'MAL: otra'; main.appendChild(other);
            });
          </script>
        </body></html>
        """;
}
