namespace LucyLinux;

/// <summary>La página de Lucy (colores de Lucy, todo en un solo archivo, sin nada de Internet).</summary>
static class Page
{
    public const string Html = """
<!doctype html>
<html lang="es">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Lucy Remota</title>
<link rel="icon" href="/icono.png">
<style>
  :root { --bg:#07040e; --card:#120c22; --line:#2a1f45; --text:#ece8ff; --soft:#a096c8; --pink:#ff2ea6; --violet:#965fff; --ok:#3ddc97; --bad:#ff5a6e; }
  * { box-sizing:border-box; }
  body { margin:0; background:var(--bg); color:var(--text); font:15px/1.45 system-ui, "Segoe UI", Ubuntu, sans-serif; }
  header { display:flex; align-items:center; gap:14px; padding:18px 20px; border-bottom:1px solid var(--line); }
  header img { width:44px; height:44px; border-radius:12px; }
  h1 { margin:0; font-size:20px; letter-spacing:6px; color:var(--pink); }
  header small { color:var(--soft); }
  main { display:grid; grid-template-columns:repeat(auto-fit, minmax(320px, 1fr)); gap:16px; padding:16px; max-width:1200px; margin:auto; }
  section { background:var(--card); border:1px solid var(--line); border-radius:16px; padding:16px 18px; }
  h2 { margin:0 0 10px; font-size:15px; color:var(--violet); text-transform:uppercase; letter-spacing:2px; }
  button { background:var(--pink); color:#fff; border:0; border-radius:10px; padding:9px 14px; font:inherit; cursor:pointer; }
  button.second { background:transparent; border:1px solid var(--line); color:var(--text); }
  input, select { width:100%; background:#0b0716; color:var(--text); border:1px solid var(--line); border-radius:10px; padding:9px 10px; font:inherit; }
  label { display:block; margin:10px 0 4px; color:var(--soft); font-size:13px; }
  .row { display:flex; gap:10px; align-items:center; flex-wrap:wrap; }
  .check { display:flex; gap:8px; align-items:center; margin-top:10px; color:var(--text); }
  .check input { width:auto; }
  .orb { width:86px; height:86px; border-radius:50%; border:3px solid var(--pink); display:grid; place-items:center; transition:.3s; flex:none; }
  .orb.speaking { border-color:#ffb42e; box-shadow:0 0 28px #ffb42e66; }
  .orb.thinking { border-color:var(--violet); box-shadow:0 0 28px #965fff66; }
  .orb.offline { border-color:#6e648c; }
  .orb.awake { box-shadow:0 0 30px #ff2ea666; }
  .dot { width:14px; height:14px; border-radius:50%; background:currentColor; }
  .phone { display:flex; justify-content:space-between; align-items:center; padding:8px 0; border-bottom:1px solid var(--line); }
  .ok { color:var(--ok); } .bad { color:var(--bad); } .soft { color:var(--soft); }
  #qr img { width:220px; height:220px; border-radius:12px; background:#fff; display:block; margin:10px 0; }
  .code { font-size:26px; letter-spacing:6px; font-weight:600; }
  .lines div { padding:4px 0; border-bottom:1px solid #1c1430; }
  .lines b { color:var(--pink); font-weight:600; }
  pre { white-space:pre-wrap; word-break:break-word; color:var(--soft); font-size:12px; max-height:260px; overflow:auto; margin:0; }
  .tools span { display:inline-block; margin:4px 8px 0 0; font-size:13px; }
</style>
</head>
<body>
<header>
  <img src="/icono.png" alt="" onerror="this.style.display='none'">
  <div><h1>L U C Y</h1><small id="ver">Lucy Remota para Linux</small></div>
</header>
<main>
  <section>
    <h2>Escucha continua</h2>
    <div class="row">
      <div id="orb" class="orb offline"><div class="dot" id="orbdot" style="color:#6e648c"></div></div>
      <div>
        <div id="state" style="font-size:17px">Apagada</div>
        <div class="soft" id="hint">Decile «Lucy» y pedile lo que quieras.</div>
        <div class="row" style="margin-top:10px"><button id="listen">Prender</button></div>
      </div>
    </div>
    <div class="lines" id="lines" style="margin-top:12px"></div>
  </section>

  <section>
    <h2>Teléfono</h2>
    <div id="phones" class="soft">Sin teléfonos vinculados.</div>
    <div class="row" style="margin-top:12px"><button id="pair">Vincular un teléfono</button></div>
    <div id="qr" style="display:none">
      <p class="soft">En Lucy del teléfono: <b>Computadora › Vincular</b> y escaneá el código (o escribí el número).</p>
      <img id="qrimg" alt="Código QR">
      <div class="code" id="code"></div>
      <div class="soft" id="left"></div>
      <button class="second" id="cancel" style="margin-top:8px">Cancelar</button>
    </div>
  </section>

  <section>
    <h2>Ajustes</h2>
    <label>Clave de Google (gratis, en aistudio.google.com)</label>
    <input id="key" type="password" autocomplete="off" placeholder="Pegala acá">
    <label>Tu nombre</label><input id="user_name" maxlength="60">
    <label>Nombre de esta computadora</label><input id="pc_name" maxlength="60">
    <label>Forma de hablar</label>
    <select id="personality"><option value="formal">Formal (de usted, como JARVIS)</option><option value="rioplatense">Con «vos», cálida</option></select>
    <label>Voz</label><select id="voice"></select>
    <label class="check"><input type="checkbox" id="only_when_called"> Sólo responde si le decís «Lucy»</label>
    <label class="check"><input type="checkbox" id="allow_power"> Puede apagar, reiniciar y suspender</label>
    <div class="row" style="margin-top:14px"><button id="save">Guardar</button><span id="saved" class="ok"></span></div>
    <div class="tools soft" id="tools" style="margin-top:12px"></div>
  </section>

  <section>
    <h2>Últimas órdenes</h2>
    <div class="lines" id="orders"><span class="soft">Todavía nada.</span></div>
  </section>

  <section style="grid-column:1/-1">
    <h2>Registro</h2>
    <pre id="log"></pre>
  </section>
</main>
<script>
const $ = id => document.getElementById(id);
let first = true, listening = false;
async function post(path, body) {
  const r = await fetch(path, { method:"POST", headers:{ "Content-Type":"application/json", "X-Lucy":"1" }, body:JSON.stringify(body || {}) });
  if (r.ok) show(await r.json());
}
function esc(t) { const d = document.createElement("div"); d.textContent = t ?? ""; return d.innerHTML; }
function show(s) {
  $("ver").textContent = "Lucy Remota para Linux · " + s.version + " · " + s.pc;
  listening = s.listen;
  const names = { listening: s.awake ? "Te escucho…" : "Esperando «Lucy»", thinking: "Pensando…", speaking: "Hablando…", offline: s.listen ? "Conectando…" : "Apagada" };
  $("state").textContent = names[s.state] || s.state;
  $("orb").className = "orb " + s.state + (s.awake ? " awake" : "");
  $("orbdot").style.color = s.state === "offline" ? "#6e648c" : s.state === "speaking" ? "#ffb42e" : s.state === "thinking" ? "#965fff" : "#ff2ea6";
  $("listen").textContent = s.listen ? "Apagar" : "Prender";
  $("hint").textContent = s.has_key ? "Decile «Lucy» y pedile lo que quieras." : "Primero pegá la clave de Google en Ajustes.";
  $("lines").innerHTML = s.lines.slice(-8).map(l => `<div><b>${l.who === "vos" ? "Vos" : l.who === "lucy" ? "Lucy" : "·"}</b> ${esc(l.text)}</div>`).join("");
  $("phones").innerHTML = s.phones.length ? s.phones.map(p =>
    `<div class="phone"><div><span class="${p.connected ? "ok" : "soft"}">●</span> ${esc(p.name)} <span class="soft">${p.connected ? "conectado (" + esc(p.via) + ")" : "sin conexión"}</span></div>
     <button class="second" onclick="if(confirm('¿Desvincular ${esc(p.name)}?')) post('/api/desvincular', {id:'${p.id}'})">Desvincular</button></div>`).join("") : "Sin teléfonos vinculados.";
  if (s.pairing) { $("qr").style.display = "block"; $("qrimg").src = s.pairing.qr; $("code").textContent = s.pairing.code; $("left").textContent = "Vence en " + Math.ceil(s.pairing.seconds / 60) + " min"; }
  else $("qr").style.display = "none";
  $("orders").innerHTML = s.orders.length ? s.orders.map(o => `<div><span class="${o.status === "success" ? "ok" : "bad"}">●</span> ${o.at} ${esc(o.intent)} <span class="soft">${esc(o.message)}</span></div>`).join("") : '<span class="soft">Todavía nada.</span>';
  $("log").textContent = s.log;
  $("tools").innerHTML = Object.entries({ audio:"micrófono y parlantes", volumen:"volumen", musica:"controles de música (playerctl)", ventanas:"ventanas (wmctrl)", avisos:"avisos" })
    .map(([k, v]) => `<span class="${s.tools[k] ? "ok" : "bad"}">${s.tools[k] ? "✓" : "✗"} ${v}</span>`).join("");
  if (first) {
    first = false;
    const st = s.settings;
    $("voice").innerHTML = s.voices.map(v => `<option>${v}</option>`).join("");
    for (const k of ["user_name", "pc_name", "personality", "voice"]) $(k).value = st[k];
    $("only_when_called").checked = st.only_when_called; $("allow_power").checked = st.allow_power;
    $("key").value = s.has_key ? "********" : "";
  }
}
$("listen").onclick = () => post("/api/escucha", { on: !listening });
$("pair").onclick = () => post("/api/vincular");
$("cancel").onclick = () => post("/api/cancelar");
$("save").onclick = async () => {
  await post("/api/ajustes", { google_key:$("key").value, user_name:$("user_name").value, pc_name:$("pc_name").value, personality:$("personality").value,
    voice:$("voice").value, only_when_called:$("only_when_called").checked, allow_power:$("allow_power").checked });
  $("saved").textContent = "Guardado ✓"; setTimeout(() => $("saved").textContent = "", 2500);
};
async function tick() { try { const r = await fetch("/api/estado"); if (r.ok) show(await r.json()); } catch (e) {} }
tick(); setInterval(tick, 1500);
</script>
</body>
</html>
""";
}
