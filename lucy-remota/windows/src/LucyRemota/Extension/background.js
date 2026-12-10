// Lucy Remota · música invisible.
// Lucy (el programa de Windows, en 127.0.0.1) le pide «poné tal canción» y esta extensión la pone en tu
// YouTube Music ya abierto (pestaña o app instalada) cambiándole la dirección por dentro: la ventana no
// se activa, no pasa al frente, no se restaura. Si YouTube Music no está abierto, lo abre en una
// ventana minimizada. Sólo acepta órdenes de Lucy en esta misma PC; no manda nada a Internet.

const PORTS = [47831, 47832, 47833];
let ws = null;
let connecting = false;

function send(msg) {
  try { if (ws && ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(msg)); } catch (e) {}
}

function connect() {
  if (connecting || (ws && ws.readyState <= WebSocket.OPEN)) return;
  connecting = true;
  tryPort(0);
}

function tryPort(i) {
  if (i >= PORTS.length) { connecting = false; return; }
  let opened = false;
  let s;
  try { s = new WebSocket(`ws://127.0.0.1:${PORTS[i]}/lucy`); } catch (e) { tryPort(i + 1); return; }
  s.onopen = () => {
    opened = true;
    connecting = false;
    ws = s;
    send({ type: "hello", version: chrome.runtime.getManifest().version, ua: navigator.userAgent });
  };
  s.onmessage = (e) => { let m; try { m = JSON.parse(e.data); } catch (_) { return; } handle(m); };
  s.onclose = () => {
    if (!opened) { tryPort(i + 1); return; }
    if (ws === s) ws = null;
    setTimeout(connect, 3000);
  };
  s.onerror = () => {};
}

// Las extensiones se «duermen» sin actividad: Lucy manda un ping cada 20 s (eso la mantiene
// despierta) y la alarma la vuelve a conectar si Lucy se reinició.
chrome.alarms.create("lucy", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(connect);
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function handle(m) {
  if (m.type === "ping") { send({ type: "pong" }); return; }
  if (m.type !== "play") return;
  try {
    const r = await play(m);
    send({ id: m.id, ok: true, ...r });
  } catch (e) {
    send({ id: m.id, ok: false, error: String(e && e.message || e) });
  }
}

/** La pestaña de YouTube Music: la que suena, si no la de la app instalada, si no cualquiera. */
async function findTab() {
  const tabs = await chrome.tabs.query({ url: "https://music.youtube.com/*" });
  if (tabs.length === 0) return null;
  const audible = tabs.find((t) => t.audible);
  if (audible) return audible;
  for (const t of tabs) {
    try { const w = await chrome.windows.get(t.windowId); if (w.type === "app") return t; } catch (e) {}
  }
  return tabs[0];
}

async function play(m) {
  if (!/^[A-Za-z0-9_-]{11}$/.test(m.videoId || "")) throw new Error("video inválido");
  const url = `https://music.youtube.com/watch?v=${m.videoId}` + (m.radio === false ? "" : `&list=RDAMVM${m.videoId}`);
  let tab = await findTab();
  let how;
  if (tab) {
    // Cambiar la dirección de la pestaña no la activa ni trae su ventana al frente.
    await chrome.tabs.update(tab.id, { url });
    how = "tab";
  } else {
    const w = await chrome.windows.create({ url, state: "minimized" });
    tab = w.tabs[0];
    how = "window";
  }
  const playing = await ensurePlaying(tab.id);
  return { how, playing };
}

/** Espera a que suene; si quedó en pausa, le da «play» (sin tocar nada visible). */
async function ensurePlaying(tabId) {
  for (let i = 0; i < 30; i++) {
    await sleep(500);
    try {
      const [r] = await chrome.scripting.executeScript({
        target: { tabId },
        world: "MAIN",
        args: [i === 6 || i === 14 || i === 22],
        func: (nudge) => {
          const v = document.querySelector("video");
          if (!v) return "none";
          if (!v.paused && v.currentTime > 0) return "playing";
          if (nudge) {
            const p = document.querySelector("#movie_player");
            try { if (p && p.playVideo) p.playVideo(); } catch (e) {}
            v.play().catch(() => {});
          }
          return "paused";
        },
      });
      if (r && r.result === "playing") return true;
    } catch (e) {}
  }
  return false;
}
