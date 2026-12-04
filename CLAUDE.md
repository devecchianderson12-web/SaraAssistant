# Reglas del proyecto (Sara y Lucy)

- Responder siempre en español, corto y claro. Sólo soluciones gratuitas. Decir con honestidad lo que no se puede o no se probó.
- **Mejoras para las dos:** toda mejora (no un arreglo de un error puntual) va en **Sara y en Lucy**.
  - Sara (`app/` + `core/`) es la asistente en Android.
  - Lucy Remota (`lucy-remota/android`) es la misma asistente, que además manda órdenes a la computadora (`lucy-remota/windows`). Lo propio de la PC va en Lucy y en el receptor de Windows.
  - Al cambiar `core/`, copiarlo a `lucy-remota/android/nucleo` (paquete `com.lucyremota.nucleo`). Al cambiar `app/`, pasar el mismo cambio a `lucy-remota/android/app` (paquete `com.lucyremota.emisor`), con «Lucy» en vez de «Sara» en los textos.
  - Los arreglos de errores también van en las dos cuando el código es el mismo.
- **Versiones:** X.Y.Z por app, el último número llega hasta 10 (1.5.10 → 1.6.0). Sólo se sube la versión de la app que cambió: `app/VERSION` (Sara), `lucy-remota/android/VERSION` (Lucy Android), `lucy-remota/windows/VERSION` (Lucy PC).
- **Pruebas con WhatsApp:** únicamente en el chat «Notas» (el archivado). Prohibido tocar cualquier otro chat.
- Nunca subir claves (la de Gemini va como secreto de GitHub `GEMINI_API_KEY`).
