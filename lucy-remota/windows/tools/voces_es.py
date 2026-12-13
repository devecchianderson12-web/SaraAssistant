"""Genera las muestras de las 8 voces de Google en español latino (para «Escuchar» en Ajustes)
y los avisos grabados (sin internet, voz personalizada con problemas).

Corre en la compilación en la nube con la clave secreta GEMINI_API_KEY (nunca está en el código).
Sólo crea los archivos que faltan: una vez guardados en el repositorio, no se vuelve a gastar nada.

    python voces_es.py <carpeta>
    python voces_es.py <carpeta> Sara   (sólo las muestras, diciendo «soy Sara»: para Sara en Android)
    python voces_es.py <carpeta> prueba (órdenes habladas para la autoprueba de la escucha continua)
"""

from __future__ import annotations

import base64
import json
import os
import sys
import time
import urllib.error
import urllib.request
import wave
from pathlib import Path

VOCES = ["Charon", "Puck", "Kore", "Fenrir", "Aoede", "Leda", "Orus", "Zephyr"]
PRUEBAS = {
    "ajena": "Che, Martín, ¿me pasás el control de la tele? Y después abrí la ventana, que hace calor.",
    "archivo": "Lucy, creá un archivo en el escritorio que se llame prueba de Lucy y que diga hola mundo.",
    "bloc": "Lucy, abrí el bloc de notas.",
    "seguir": "Y ahora cerrá el bloc de notas.",
    "memoria": "Lucy, acordate que mi color favorito es el verde.",
    "recordatorio": "Lucy, recordame en diez minutos tomar agua.",
    "pantalla": "Lucy, mirá la pantalla y decime qué ves.",
}
TEXTOS = {
    "muestra": "Hola, soy Lucy, tu asistente personal. ¿En qué te ayudo?",
    "internet": "Perdí la conexión a internet. Apenas vuelva, sigo con vos.",
    "elevenlabs": "Mi voz personalizada tiene problemas. Sigo con la voz de siempre.",
}
MODELOS = ["gemini-2.5-flash-preview-tts", "gemini-2.5-flash-tts", "gemini-2.5-pro-preview-tts"]
URL = "https://generativelanguage.googleapis.com/v1beta/models/{m}:generateContent"


def tts(clave: str, voz: str, texto: str) -> bytes:
    prompt = f"Decilo en español de Latinoamérica, con voz natural, cálida y clara: {texto}"
    cuerpo = {
        "contents": [{"parts": [{"text": prompt}]}],
        "generationConfig": {
            "responseModalities": ["AUDIO"],
            "speechConfig": {"voiceConfig": {"prebuiltVoiceConfig": {"voiceName": voz}}},
        },
    }
    ultimo = ""
    for intento in range(4):
        for modelo in MODELOS:
            pedido = urllib.request.Request(
                URL.format(m=modelo),
                data=json.dumps(cuerpo).encode(),
                headers={"Content-Type": "application/json", "x-goog-api-key": clave},
            )
            try:
                with urllib.request.urlopen(pedido, timeout=60) as r:
                    datos = json.load(r)
                partes = datos["candidates"][0]["content"]["parts"]
                for p in partes:
                    if "inlineData" in p:
                        return base64.b64decode(p["inlineData"]["data"])
                ultimo = f"{modelo}: sin audio"
            except urllib.error.HTTPError as e:
                ultimo = f"{modelo}: HTTP {e.code}"
                if e.code == 429:
                    break
            except Exception as e:  # noqa: BLE001
                ultimo = f"{modelo}: {type(e).__name__}"
        time.sleep(20 * (intento + 1))
    raise RuntimeError(f"{voz}: {ultimo}")


def main() -> int:
    carpeta = Path(sys.argv[1] if len(sys.argv) > 1 else "voces")
    nombre = sys.argv[2] if len(sys.argv) > 2 else "Lucy"
    textos = TEXTOS if nombre == "Lucy" else PRUEBAS if nombre == "prueba" else {"muestra": TEXTOS["muestra"].replace("Lucy", nombre)}
    carpeta.mkdir(parents=True, exist_ok=True)
    clave = os.environ.get("GEMINI_API_KEY", "").strip()
    if not clave:
        print("Sin GEMINI_API_KEY: no genero las voces.")
        return 0
    hechos = fallas = 0
    for tipo, texto in textos.items():
        for voz in ["Puck"] if nombre == "prueba" else VOCES if tipo != "elevenlabs" else ["Charon"]:
            destino = carpeta / (f"prueba_{tipo}.wav" if nombre == "prueba" else f"{tipo}_{voz}.wav")
            if destino.exists():
                continue
            try:
                pcm = tts(clave, voz, texto)
            except RuntimeError as e:
                print("FALLA", e)
                fallas += 1
                continue
            with wave.open(str(destino), "wb") as w:
                w.setnchannels(1)
                w.setsampwidth(2)
                w.setframerate(24_000)
                w.writeframes(pcm)
            hechos += 1
            print("OK", destino.name, len(pcm) // 48, "ms")
            time.sleep(4)
    print(f"Voces: {hechos} nuevas, {fallas} fallas")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
