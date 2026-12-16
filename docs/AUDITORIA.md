# Auditoría técnica — Sara (Android) y Lucy (Android + Windows)

Fecha: 04/12/2026 · Versiones auditadas: Sara 1.6.5, Lucy Android 1.6.7, Lucy PC 1.5.9, Lucy Local 1.5.2.
Fuentes: el código del repositorio y el registro real de Sara 1.6.3 en el teléfono (Xiaomi, Android 16, 03–04/12).
Etapa 1: sólo lectura y diagnóstico, sin cambios en el código.

## 1. Mapa del proyecto

| Módulo | Qué es | Tamaño |
|---|---|---|
| `core/` | Cerebro compartido: intérprete, ejecutor, orquestador, skills, memoria, IA (Gemini/Claude), planificador | ~5.700 líneas + 156 pruebas |
| `app/` | Sara Android: voz, servicios, accesibilidad, música, notificaciones, interfaz | ~10.700 líneas |
| `lucy-remota/android/nucleo` | Copia de `core` (paquete `com.lucyremota.nucleo`) | idéntica a `core` (verificado) |
| `lucy-remota/android/app` | Lucy Android = Sara + manejo de la PC | ~11.100 líneas |
| `lucy-remota/android/remoto`, `protocolo` | Órdenes para la PC, vinculación por QR y cifrado | ~1.700 líneas |
| `lucy-remota/windows` | Lucy PC (.NET): receptor de órdenes, música, apps, sistema, esfera, actualizador | ~5.900 líneas + 11 pruebas |
| `desktop/` | «Lucy en esta PC» (Kotlin, usa `core`): Lucy completa sin teléfono | ~4.800 líneas |
| `lucy-remota/relay` | Relé en la nube (Cloudflare) para conectar teléfono y PC | — |

Recorrido de una orden (Android):
`Vosk (palabra «Sara»)` → `Orchestrator.runInteraction` → `listen` (SpeechRecognizer de Android + «respuesta rápida» por resultados parciales) → `CommandInterpreter` (reglas) / `SkillParser` / si no entiende → `Plan` (Gemini con herramientas) → `DefaultCommandExecutor` → `SkillRegistry` / `AndroidMediaControl` / etc. → `finish` (historial + voz).

## 2. Hallazgos (ordenados por gravedad)

### C1 — El registro no guarda el resultado de las órdenes (crítico para diagnosticar)
Evidencia: en el registro hay 40 órdenes y **ninguna línea dice qué pasó**. Sólo queda «"texto" -> intención».
No se sabe si la música sonó, si se leyeron las notificaciones ni qué contestó Sara.
El historial (pestaña Historial) sí guarda la respuesta, pero no el detalle técnico: app elegida, tiempo, excepción ni etapa.
Por eso un fallo silencioso no se puede distinguir de un éxito. **Hay que arreglar esto antes que nada.**

### C2 — El micrófono se vuelve a abrir solo después de cada orden (charla continua activada por defecto)
`continuousConversation = true` y `chatFollowUp = true` vienen activados por defecto. Con eso, después de cada orden Sara sigue escuchando unos segundos sin que digas «Sara».
Esto va en contra de lo que pediste: «al terminar, cerrar el micrófono».
Evidencia en el registro:
- «Léeme las notificaciones» (14:40:53) se escuchó sin palabra de activación, en la escucha de seguimiento.
- «emisora» (14:00:20) era ruido de la radio del auto. Igual se mandó a la IA como si fuera un pedido.
- «sí» (14:25:52) se tomó como un pedido nuevo para la IA.
- «ponele Poner música poner algo de bachi» (14:46:00) llegó en la escucha de seguimiento. Probablemente es la frase repetida porque no veías respuesta, pegada por el reconocedor de Android.

Esto también explica parte de los reconocimientos raros: el micrófono queda abierto en momentos en que no le estás hablando a Sara.

### C3 — La IA (planificador) ejecuta acciones repetidas y puede dejar a Sara «Ejecutando» hasta 60 s
Lo que no entienden las reglas va a Gemini con herramientas (`planLoop`): hasta 8 rondas, y cada ronda es un pedido por Internet de 1 a 10 s.
Todo eso corre bajo un único límite de 60 s, sin aviso intermedio.
Evidencia: «Mariposa traicionera de Maná» → la IA pidió **dos veces** la misma búsqueda de música (14:25:27 y 14:25:36) e hizo 3 consultas a Gemini.
- No hay protección contra llamadas duplicadas.
- No hay límite de tiempo por ronda.
- El ruido también entra al planificador («emisora»).

Esta es la causa más probable del «Ejecutando… no pasa nada… tardó demasiado».

### C4 — La música dice «listo» aunque no suene nada (corregido a medias en 1.6.5)
- Hasta 1.6.4, si la app no sabía buscar (BitChord), Sara la abría y devolvía «hecho». No comprobaba que sonara. Evidencia: 8 pedidos seguidos «Buscar … en BitChord» sin resultado.
- En 1.6.5 agregué el cambio a una app que sí busca y la comprobación de que suena.
- **Lo que sigue mal:** si alguna vez le enseñaste «cada vez que te pida música abrí BitChord», esa preferencia guardada se pasa como «app pedida». En ese caso **el arreglo de 1.6.5 no se aplica** (`Execution.kt:253`).
- No se puede elegir el reproductor desde Ajustes. Tampoco se distingue «preferencia explícita» de «aprendida».
- No se registra qué camino se usó: sesión, búsqueda o sólo abrir.

### C5 — Sara se mata a sí misma cuando el sistema saca su tarea de Recientes
`SaraListeningService.onTaskRemoved` → `shutDownCompletely()` → `Process.killProcess` a los 400 ms. No mira si hay una orden en curso.
La limpieza de Xiaomi (registro: «motivo 13 OneKeyClean») y otros cierres de la tarea disparan ese camino. A las 13:55:01 y 14:01:13 Sara se cerró del todo así: la segunda vez, 9 s después de una orden de desconectar.
La lógica de «apagado» además se pisa con el Bluetooth. A las 13:35:43 dice «se apaga del todo» y a los 3 s detecta «Sara» de nuevo: el estado quedó incoherente.
En 1.6.5 agregué una espera de 45 s para el Bluetooth, pero el `killProcess` en medio de una orden sigue.

### C6 — «Respuesta rápida» corta órdenes por la mitad
Si el texto parcial ya parece una orden completa, Sara no espera el final de la frase.
Evidencia: «conéctate al bluetooth y» se ejecutó cortado (13:36:58), sin el «…al auto».
Hay reglas para casos puntuales, pero no una detección general de órdenes que terminan en «y / de / al / en».

### M1 — Lectura de notificaciones: el código es correcto, pero no hay evidencia de que haya funcionado
El código (`NotificationsSkill`) lee las notificaciones activas con el permiso oficial e incluye los mensajes de WhatsApp.
Pediste 3 veces «leeme las notificaciones» y el registro no dice qué respondió (ver C1).
Causas posibles, sin poder confirmarlas todavía:
- el lector de notificaciones desconectado (Xiaomi lo corta al limpiar la memoria);
- Android devolviendo la lista vacía;
- la respuesta hablada pisada por la escucha de seguimiento (C2).

Faltan las frases «¿quién me escribió?», «¿tengo mensajes de WhatsApp?» y «¿qué pasó mientras no estaba?». Tampoco se distinguen las notificaciones nuevas de las ya leídas.

### M2 — Desconectar del auto: el aviso de Xiaomi no se confirmaba
Evidencia (14:01:04): en pantalla estaba «¿desconectar dispositivo? / aceptar». Sara buscaba un botón «Desconectar».
Corregido en 1.6.5. No está probado en el teléfono.

### M3 — «Okey, voy» se dice al terminar, no al recibir la orden
`finish()` dice «Okey, voy» después de ejecutar. Lo que pediste es: «Okey, voy» → hacerlo → silencio.
Con acciones lentas (Bluetooth, IA), Sara se queda muda varios segundos mostrando «Ejecutando».

### M4 — Lucy PC: YouTube Music cierra la ventana abierta y la vuelve a abrir, y dice «listo» sin comprobar
`MediaModule.PlayOn`:
- si YouTube Music ya está abierto, **lo cierra y lo reabre** (en contra de «usar la misma instancia»);
- devuelve «Listo, pongo…» sin comprobar que suene;
- si no hay app de YouTube Music instalada, o se pide otro servicio, abre el **navegador** (`ShellOpen` de una URL);
- Spotify sólo abre la búsqueda (lo dice con honestidad: «Te busqué»).

### M5 — Las pruebas «de punta a punta» del CI no comprueban nada
En el emulador se mandan órdenes con `|| true` y se mira el logcat, pero **ninguna verificación hace fallar la compilación**. Una versión puede publicarse aunque no lea notificaciones ni ponga música.
Las 156 pruebas de Kotlin cubren el intérprete y el ejecutor con dobles de prueba, no Android real.

### M6 — Vincular varias PCs: existe, sin verificar en uso real
Lo que existe:
- lista de PCs guardadas y PC activa (`PcScreen`, `phoneStore.active`);
- «olvidar» una PC;
- identidad por PC (`pcId` + clave pública);
- cifrado con handshake autenticado (`protocolo/Crypto.kt`, pruebas en Windows `CryptoTests`).

No lo probé con dos PCs reales.

## 3. Lo que funciona según el registro
- La palabra «Sara» (Vosk) se detecta bien y abre el micrófono en 10–35 ms.
- El intérprete entiende bien las órdenes comunes: Bluetooth, rutinas («conectate al auto» → rutina), notificaciones, música con título.
- La IA responde (Gemini flash-lite) y en sus búsquedas se quedó con el nombre de la canción: «El muelle de San Blas Maná».
- La conexión al Bluetooth del auto por rutina funcionó (el sistema detectó la conexión a los 2 s).

## 4. Lo que no se pudo verificar en esta auditoría
- **Nada se probó en un teléfono real.** No hay un teléfono conectado a esta sesión, y la conexión con tu PC (Remote Control) figura como «no disponible».
- No se probó Lucy PC en un Windows real (sólo compila y corre su autoprueba en el CI).
- Sin un registro con resultados (C1), las fallas de notificaciones y música no se pueden reproducir con certeza.

## 5. Plan propuesto (por etapas, cambios chicos y con prueba de regresión cada uno)

**Etapa 2 — Estabilidad y trazabilidad** (primero, porque sin esto no se puede verificar el resto)
1. Registro por orden: texto oído → normalizado → intención y parámetros → skill o app elegida → resultado → tiempo → excepción y etapa.
2. Estados de la operación: recibida / interpretada / en ejecución / esperando / completada / fallida / cancelada / expirada. Límite de tiempo por skill y por ronda de IA. Aviso hablado si tarda más de 4 s.
3. Planificador: no repetir la misma herramienta con los mismos datos, como máximo 4 rondas, 12 s por ronda y 30 s en total. El ruido de 1–2 palabras sin sentido no va a la IA.
4. No matar el proceso con una orden en curso. Un solo lugar decide «apagado», con estado coherente.
5. «Okey, voy» al recibir una orden ejecutable, no al terminar.

**Etapa 3 — Reconocimiento**
6. Charla continua **apagada por defecto**: el micrófono se cierra al terminar (respetando lo que pediste). Queda como opción en Ajustes.
7. «Respuesta rápida»: no cortar si la frase termina en «y / de / al / en / con / que». Eliminar las repeticiones pegadas («ponele poner…»).
8. Responder con contexto a «sí / no» y no mandarlo como un pedido nuevo.

**Etapa 4 — Música**
9. Preferencia explícita (Ajustes + voz) por encima de la aprendida. Si la preferida no sabe buscar, avisarlo una vez y usar una que sepa, sin mentir.
10. Registrar el camino usado (sesión / búsqueda / abrir) y confirmar que suena antes de decir «listo».
11. Lucy PC: no cerrar YouTube Music si ya está abierto, verificar la reproducción por la sesión multimedia de Windows y no abrir el navegador si hay app instalada.

**Etapas 5–8** — Notificaciones (frases nuevas, nuevas vs. ya leídas), WhatsApp (sólo pruebas en «Notas»), memoria (explícita vs. aprendida), Lucy PC y vinculación múltiple.

**Etapa 9 — Validación**: que las pruebas del emulador fallen de verdad si una orden no se cumple (quitar los `|| true` y comprobar resultados), y no publicar si fallan.

Cada etapa: punto de restauración en Git, pruebas nuevas para cada error, compilación de Sara y Lucy, y recién ahí la versión.

## 6. Registro de arreglos

### Sara 1.6.6 / Lucy 1.6.8 (05/12) — a partir de los registros del 05/12
| Problema (evidencia) | Causa | Arreglo | Prueba |
|---|---|---|---|
| Lucy: «poner alguna música de» → puso cualquier cosa (no esperó «Linkin Park») | «Respuesta rápida» cortaba frases que terminan en «de / y / al / en…» (C6) | No se corta si la última palabra es de enlace | Compila; probar en el teléfono |
| «new division de linkin park» → otra banda | El «de» entre canción y artista confunde al buscador; además «listo» se decía si seguía sonando la canción anterior | Se busca «new division linkin park»; sólo cuenta como hecho si suena algo **nuevo** | Compila; probar en el teléfono |
| Sara 1.6.5 seguía usando BitChord | La app preferida guardada se trataba como «pedida» y saltaba el arreglo (C4) | Preferida ≠ pedida: si la preferida no sabe buscar, se usa una que sí | `RegistrosTest` |
| La IA puso la misma canción dos veces; hasta 8 rondas | Sin control de repetidos (C3) | Cada acción una sola vez por pedido; como mucho 4 rondas | `RegistrosTest` |
| «emisora», «conéctate» iban a la IA | El ruido de la radio iba al planificador | Una palabra suelta que no es orden no va a la IA | `RegistrosTest` |
| Sara no contesta en el auto | Habla por el canal multimedia; con el estéreo en la radio no se oye (el registro escuchó «emisora») | Con Bluetooth y sin música sonando, la voz sale por el manos libres (canal de llamada). Ajuste para apagarlo | Compila; **probar en el auto** |
| El micrófono se reabría después de cada orden (C2) | «Conversación continua» venía activada | Apagada por defecto: hace la orden y se calla hasta que digas «Sara» | — |
| Se cerraba en plena orden (C5) | Al sacarla de Recientes se mataba el proceso al instante | Espera a que termine la orden | Compila |
| El registro no decía qué pasó (C1) | No se anotaba el resultado | Cada orden anota «Resultado [hecho/falló/expiró/falta permiso, ms]» y la música anota qué camino usó | CI: el emulador **falla** si las órdenes no terminan «hecho» o alguna expira |

### Sara 1.6.7 / Lucy 1.6.9 / Lucy en esta PC 1.5.4 (05/12) — pedido del usuario
| Pedido / problema | Antes | Ahora | Prueba |
|---|---|---|---|
| Usar siempre el reproductor elegido (BitChord) | Si BitChord no buscaba, Sara se pasaba sola a otra app | Nunca cambia de app sola: busca la canción **dentro** de la app elegida (Accesibilidad: lupa → escribe → toca el resultado). Si no puede, lo dice | Compila; **probar en el teléfono** |
| «Vamos a usar YT Music como buscador de música a partir de ahora» | No se entendía con «como» | Se guarda como app de música (sólo si el usuario lo pide) | `MemoryTest` |
| Nombre mal entendido («bichos» por «BitChord») | «No encontré ninguna app» | Compara con las apps instaladas como un buscador; si es seguro lo usa, si se parece pregunta «¿Te referís a BitChord?». También al abrir apps | `MemoryTest` |
| «Son las 13 y …» | La 1 de la tarde se decía «Es la 13» | «Es la 1» | `RegistrosTest` |
| Nuevo: «poneme música de Linkin Park» | Ponía cualquier tema | Ofrece sus 3 canciones más conocidas (Deezer, o iTunes si falla; gratis, sin clave) y pone la elegida: «la uno», «opción 2», «la primera», «la última» o el nombre. Se apaga en Ajustes («Elegir entre 3 canciones») | `MusicaTest` (con respuestas de ejemplo; Deezer/iTunes no se pudieron consultar desde el servidor de pruebas) |

### Lucy 1.6.10 + Lucy PC (05/12) — Lucy hace las cosas sólo en la PC
| Problema | Causa | Arreglo | Prueba |
|---|---|---|---|
| Lucy abría YT Music en el teléfono | Modo «Lucy completa»: sin PC conectada hacía todo en el teléfono, y la IA podía usar habilidades del teléfono | En el teléfono Lucy sólo informa (hora, clima, preguntas, cuentas, notificaciones, charla). Música, apps, volumen, mensajes, alarmas: sólo en la PC (o avisa «Eso no lo hago en el teléfono») | `RemotoTest` |
| «Poneme alguna música de Arjona»: sin opciones y otro artista | Lucy mandaba el pedido directo a la PC, sin pasar por las 3 opciones | Las 3 opciones se ofrecen en Lucy y la elegida va a la PC | `RemotoTest` |
| La PC cerraba YouTube Music y lo volvía a abrir | Estaba hecho así a propósito (en PCs lentas buscar adentro dejaba la ventana en negro) | Si está abierta, busca en esa misma ventana (buscador → escribe → toca el resultado con la accesibilidad de Windows). Sólo si eso falla la abre en la canción | Compila en la CI; **probar en la PC** |

### Sara 1.6.8 / Lucy 1.7.0 / Lucy en esta PC 1.5.5 (05/12)
| Problema | Causa | Arreglo | Prueba |
|---|---|---|---|
| «Lucy, poné Arjona» no ofrecía las 3 canciones | Sólo se ofrecían con «música de X» | Si lo pedido es el nombre de un artista (se comprueba en Deezer) se ofrecen las 3; si es una canción, va directo | `MusicaTest`, `RemotoTest` |

### Sara 1.6.9 / Lucy 1.7.1 / Lucy en esta PC 1.5.6 (05/12)
| Problema | Causa | Arreglo | Prueba |
|---|---|---|---|
| «Quiero la de (canción)» → «no entendí» | El título se comparaba con toda la frase («quiero…») | Se saca el relleno y el artista y se compara palabra por palabra (tolera errores). Entiende número, ordinal, «la del medio», «la última», «cualquiera», el nombre o parte del nombre. Si igual no entiende, le pregunta a la IA | `MusicaTest` |

### Sara 1.6.10 / Lucy 1.7.2 / Lucy en esta PC 1.5.7 (05/12)
| Problema (evidencia) | Causa | Arreglo | Prueba |
|---|---|---|---|
| «No me escucha» (registro: decenas de «Candidato rechazado en la verificación») | El segundo filtro de «Sara» descarta llamados reales con ruido (auto) | Si un llamado se rechaza y hay otro en 6 s, se acepta (la persona insiste). El registro anota qué oyó el filtro, para ajustarlo con datos | Compila; **probar en el auto** |
| (ajuste) La regla de insistir activaba a Lucy PC con canciones (prueba con audio real de la CI) | Frases cortas de canciones («su city», «las luces») contaban como llamado | Sólo cuenta si fue una o dos palabras **y** suena parecido al nombre («luz» por «luci», «cara» por «sara») | `InsistirTest` (con lo que oyó el detector en la CI) + `WakeWordAudioTest` |

### Sara 1.7.0 / Lucy 1.7.5 / Lucy en esta PC 1.5.8 (08/12) — «tengo que gritar para que me escuche»
| Problema | Causa | Arreglo | Prueba |
|---|---|---|---|
| Hay que gritar para que se active | El detector sólo procesaba la voz si superaba 1,7 veces el ruido de fondo (con ruido, una voz normal no llegaba) y se dormía a los 1,5 s | Umbral 1,3 veces, mínimo más bajo, se duerme a los 3 s | `StateAndPolicyTest` |
| El potenciador ×8 no ayudaba | Era fijo: subía también el ruido y saturaba la voz normal (se deformaba y se entendía peor) | Ahora es automático: sube la voz baja hasta el máximo elegido y deja la fuerte como está | `StateAndPolicyTest` |
| No se sabe por qué tarda | — | El registro anota «Listo para escuchar en N ms» | — |

### Lucy PC 1.6.0 (09/12) — «que ponga la música a escondidas»
| Pedido | Cómo | Prueba |
|---|---|---|
| Poner música sin que se vea, en el mismo YouTube Music (no otro reproductor: sonarían dos) | Con YouTube Music detrás de otras ventanas o minimizado, Lucy intenta buscar sin activarlo (accesibilidad de Windows). En las pruebas, Chrome toma el teclado al escribir y la búsqueda no siempre se confirma: entonces se hace al frente (2–3 s) y se deja todo como estaba (YouTube Music atrás o minimizado, tu ventana al frente). **Pendiente: que no aparezca ni esos segundos.** Cerrado: lo abre en la canción y lo minimiza enseguida. Si YouTube Music está al frente, se hace a la vista como siempre. Se apaga en Ajustes › Música | Autoprueba en Windows con Bloc de notas al frente: app de prueba y YouTube Music real, detrás y minimizada |

### Lucy PC 1.6.1 (10/12) — «que no se vea NADA al poner música»
| Pedido | Cómo | Prueba |
|---|---|---|
| Poner la canción en tu YouTube Music sin que se vea ni un instante (como el botón «siguiente») | Extensión «Lucy Remota · música invisible» para Chrome/Edge (va dentro del .exe; se instala una vez desde Ajustes › Música). Lucy le pide por 127.0.0.1 «poné este video» y la extensión le cambia la dirección a la pestaña/app de YouTube Music por dentro: la ventana no se activa ni se muestra. Si YouTube Music está cerrado, lo abre en una ventana minimizada; si el navegador está cerrado, lo arranca sin ventanas. Sólo acepta la extensión de Lucy (se comprueba el origen). Sin la extensión, queda el modo anterior | `ExtensionBridgeTests`; prueba de la extensión real en Chromium con YouTube Music simulado (pestaña detrás → cambia sin activarse; cerrado → ventana minimizada); autoprueba en Windows con extensión simulada |

### Lucy PC 1.6.6 (12/12) — con el registro del usuario

- Dos YouTube Music: en la PC nueva la app estaba registrada como «YouTube Music (1)» (Chrome agrega el número si se instaló dos veces, con otro id). Lucy buscaba una ventana con ese nombre exacto, no la encontraba y abría otra. Ahora se ignora el «(n)». Prueba nueva: «YouTube Music (1)».
- Actualizar quedaba «No responde»: durante la descarga (230 MB) se redibujaba la ventana en cada pedacito. Ahora sólo cuando cambia el porcentaje.
- «Actualización fallida: 404»: la versión nueva todavía se estaba subiendo. Ahora sólo se ofrecen las que terminaron de subirse.

### Lucy PC 1.6.5 (12/12) — se puede bajar en las páginas

- Error de la interfaz nueva: las páginas largas (Configuración) no tenían barra ni bajaban con la rueda del mouse. Arreglado: barra visible y la rueda baja la página esté donde esté el puntero.
- «Ver registro» también en el menú del ícono de la bandeja.
- Prueba nueva en la máquina de pruebas: «scroll de la página».

### Lucy PC 1.6.4 (12/12) — se actualiza sola

- Busca versiones nuevas cada media hora (antes cada 6 horas), aunque esté en segundo plano.
- «Instalarlas sola» (prendido de fábrica): apenas encuentra una, a los 2 segundos la baja, la instala y se vuelve a abrir como estaba (en segundo plano si estaba en la bandeja u oculta), sin preguntar nada. Después avisa «Se actualizó sola» (si las notificaciones están prendidas).
- Si falla, no muestra ventanas: queda el botón «Actualizar» y reintenta en la búsqueda siguiente.

### Lucy PC 1.6.3 (11/12) — interfaz nueva, privacidad y nunca dos YouTube Music

- Interfaz nueva con el diseño de DualScreen (barra lateral: Inicio, Teléfonos, Historial, Lucy en esta PC, Actualizaciones, Configuración; tarjetas que se despliegan; interruptores), con los colores y el anillo de Lucy. Los ajustes se guardan solos.
- Privacidad y acceso: «Mostrar notificaciones en esta PC» (apagado = ningún aviso: todos pasan por un solo lugar) y «Ocultar aplicación» (sin ícono, sin barra de tareas ni Alt+Tab; sigue funcionando; vuelve a verse abriendo el .exe otra vez o con Ctrl+Alt+Shift+L).
- Causa de los dos YouTube Music encontrada en la máquina de pruebas: recién abierto, la ventana todavía no se llama «YouTube Music» y la siguiente orden abría otra. Ahora Lucy recuerda la ventana que abrió y la usa.
- Antes: en una PC nueva, con YouTube Music abierto como pestaña de Chrome/Edge (no como app), Lucy no lo encontraba y abría otro: sonaban dos, uno encima del otro.
- Ahora: si no hay app abierta, Lucy busca la pestaña de YouTube Music en las ventanas de Chrome/Edge, pasa a esa pestaña, busca y pone la canción, y vuelve a la pestaña que estabas viendo. Con el navegador detrás o minimizado, todo pasa con la ventana invisible. Si no puede tocar la canción, lleva esa misma pestaña a la canción (nunca abre otra).
- La ventana de tu YouTube Music se busca también por el programa (no sólo por el título) y en apps de la Tienda o de escritorio; el registro anota cuál encontró.
- Seguro: si Lucy no puede cerrar la ventana vieja, ya no abre otra (antes podían quedar dos sonando).
- Se reconoce también la barra de direcciones de Chrome en español («Barra de direcciones…»).
- Prueba nueva en la máquina de pruebas: «pestaña de YouTube Music».

### Lucy PC 1.6.2 (10/12) — «instalar y usar, sin que se vea nada»
| Pedido | Cómo | Prueba |
|---|---|---|
| Sin extensiones ni pasos manuales (un usuario básico no puede) | Se quitó la extensión. Mientras Lucy busca y toca la canción en tu YouTube Music, la ventana queda 100 % transparente (como hacen los programas de transparencia de Windows); después vuelve a donde estaba (detrás o minimizada), tu ventana vuelve al frente y recién ahí se le devuelve la opacidad. Cerrada: apenas aparece se vuelve transparente y se minimiza. Si Lucy se cerrara de golpe, al arrancar devuelve la opacidad a cualquier ventana de Chrome que hubiera quedado invisible | Autoprueba en Windows con YouTube Music real y el Bloc de notas al frente: detrás, minimizada y cerrada, mirando cada 10 ms si se ve |

### Lucy PC 1.6.7 / Lucy Android 1.7.6 (12/12) — «Lucy, mostrame la PC»

- Frases: «mostrame la PC / la pantalla / la compu», «quiero ver/controlar la compu». Tiene que ser la frase entera («abrí Chrome en la compu» sigue siendo abrir Chrome; «mostrame el escritorio» sigue minimizando).
- Si el teléfono tiene **DualScreen**: Lucy le pide a la PC que lo abra (si está instalado ahí) y abre DualScreen en el teléfono con el enlace `dualscreen://view?name=<PC>` (DualScreen 0.4.3+), que conecta en modo espejo.
- Si no: pantalla en vivo **dentro de Lucy** por el mismo enlace cifrado: cuadros JPEG (`SCREEN_FRAME`) y toques (`REMOTE_INPUT`: tocar = clic, dos toques = doble clic, mantener = clic derecho, arrastrar, dos dedos = rueda, ⌨ = escribir). La calidad baja sola si la red es lenta.
- Los cuadros y toques no van al historial ni quedan guardados en memoria (intenciones «quietas»).
- No probado: el uso real con el teléfono y la fluidez por el relé de Cloudflare.
- **Buscador de programas** (pedido del usuario: cada PC tiene programas distintos):
  - La PC arma un índice con el menú Inicio y la tienda, el registro (App Paths y programas instalados) y los portables (.exe en Escritorio, Descargas, Documentos, Archivos de programa y otros discos). Lo arma en segundo plano y lo guarda en disco (`programas.json`), así que al abrir Lucy ya está listo.
  - Orden como el buscador de Windows/Google: igual > empieza con > una palabra empieza con > iniciales («vsc» → Visual Studio Code) > contiene > parecido (errores de dictado, «fotoshop») > letras en orden. Los del menú Inicio y los que más abrís suben.
  - `SEARCH_APPLICATIONS` (quieta, sin historial). Lucy PC: cuadro «Buscar y abrir programas» en Inicio, filtra mientras escribís; Enter abre el primero.
  - Celular: mientras dictás «abrí …» aparecen los que coinciden («En la PC: …») en la esfera y en la pantalla; en «Computadoras», buscador escrito que abre con un toque.
  - Si no lo encuentra: «No encontré X. ¿Quisiste decir A, B o C?» y se contesta «el segundo», el nombre o «sí».
  - Pruebas: `ProgramSearchTests` (orden letra por letra); en la máquina de pruebas «notep» → Notepad.

### Lucy PC 1.6.8 / Lucy Android 1.7.7 (12/12) — «mostrame la PC» sólo en el teléfono

- Pedido del usuario: no abrir nada en la PC. Lucy ya no abre DualScreen en la computadora.
- Si el teléfono tiene DualScreen y en la PC DualScreen ya está corriendo: se abre sólo DualScreen del teléfono, conectado a la PC por su **nombre de Windows** (y, si lo renombraron en DualScreen, también por ese nombre). Requiere DualScreen 0.4.4 en el teléfono.
- Si DualScreen no está corriendo en la PC (o no está en el teléfono): pantalla en vivo dentro de Lucy, sin tocar nada.

### Lucy PC 1.6.9 / Lucy Android 1.7.8 (12/12) — pantalla fluida y que se abra de verdad

- «No hizo nada» (Xiaomi): el teléfono bloquea en silencio abrir pantallas desde segundo plano. Ahora Lucy comprueba que la pantalla apareció; si no, deja un aviso para tocar y lo dice. DualScreen se abre pasando por la pantalla de Lucy (ya en primer plano). Cada paso queda en el registro («Pantalla: …»).
- Más frases: «¿podés mostrarme la pantalla?», «me podés mostrar la pantalla de la compu».
- Fluidez: 3 pedidos de cuadros a la vez (la demora del relé no frena la imagen), siempre se muestra el más nuevo; si la pantalla no cambió, la PC contesta «igual» sin imagen. Calidad más alta (55–70).
- Sólo ver de fábrica (tocar no hace clic); botón 🖱 para manejar la PC. Horizontal y pantalla completa.

### Lucy Android 1.7.9 / Sara 1.7.1 (12/12)

- «Mostrame la pantalla» decía «no me deja abrirla sola» con Lucy abierta: se salteaba el intento si Lucy «no parecía» estar en primer plano (con la esfera de voz arriba fallaba esa cuenta). Ahora siempre lo intenta, comprueba en 3 s que apareció y sólo si no, deja el aviso (y lo anota en el registro).
- Compartir registro (Sara y Lucy): sólo las últimas 300 líneas. Al pegarlo en un chat se cortaba el final y se perdía justo lo nuevo.

## Lucy Android 1.8.0
- Pantalla en vivo: los cuadros ya no activan el detector de «conexión muerta» (cortaba y rehacía la conexión cada 2–3 s y la imagen se congelaba). 2 pedidos en paralelo en vez de 3, calidad máx. 62, y el aviso de error sólo aparece si pasan 5 s sin imagen.

## Lucy Android 1.8.1
- Pantalla en vivo: el visor mandaba los pedidos desde el hilo principal de Android, que prohíbe usar la red; el error quedaba oculto y en red local no salía ningún cuadro («La computadora no contestó»). Ahora todo envío a la PC sale por un hilo de red. Si la conexión de verdad se muere, se rehace (margen de 6 s mientras se ve la pantalla).

## Lucy PC 1.7.0 / Lucy Android 1.8.2 / Sara 1.7.2 (13/12) — lo mejor de Jarvis
Revisado a fondo el proyecto Jarvis (github.com/mateusmirandaia/jarvis, licencia MIT). Se trajo lo que Lucy no tenía o hacía peor:
- **Archivos de la PC** (Lucy PC + Lucy Android, «archivos_pc»): buscar (índice de Windows, al instante), ver carpetas, leer txt/md/csv/json/pdf/docx/xlsx/pptx (hasta 25 MB / 20 000 letras), abrir, crear carpetas y textos, mover/renombrar, copiar, escribir documentos de Word, mandar a la papelera (siempre pregunta en el teléfono), preparar correos (nunca los manda) y abrir sitios (sólo http/https).
- **Permisos** (Ajustes de la PC): archivos Nada / Sólo leer / Leer y escribir / + papelera; correos y sitios por separado. Siempre bloqueado: Windows, Archivos de programas, ProgramData, AppData, raíces de discos, la carpeta de Lucy, claves y contraseñas, carpetas de red, programas y scripts. Nunca se pisa ni se borra nada para siempre.
- **IA más segura** (Sara y Lucy): lo que devuelve una herramienta (un archivo, un mensaje) es dato, nunca una orden; como mucho 8 acciones por pedido.
- **Visuales** (Lucy, teléfono y PC): los 9 de Jarvis en español y con los colores de Lucy (fucsia, violeta, dorado) + el anillo de Lucy. De fábrica el **mapa mental**: sus ramas se encienden con lo que Lucy está haciendo. Se elige en Ajustes (y en la PC con «Cambiar visual»). En la PC usa WebView2; si falta, queda la esfera.
- **Voces de Jarvis en español** (Sara y Lucy): Kore, Aoede, Leda, Zephyr, Charon, Puck, Fenrir y Orus (Gemini, con la clave de fábrica) + la voz de Lucy/Sara (Daniela). Cupo gratis chico: las frases se guardan y, si se acaba el cupo o no hay red, habla Daniela sola.
- **Logo de Lucy PC**: cerebro visto desde arriba hecho con letras (`lucy-remota/windows/tools/icono_cerebro.py`).
- Pruebas: autoprueba de Windows con archivos (crear, leer Word/texto, mover, copiar, papelera con confirmación, y que rechace .exe, C:\Windows, red, .env, `javascript:`); página de visuales probada en Chromium (10 visuales sin errores).

## Lucy PC 1.7.1 (13/12) — la ventana de Jarvis
- La ventana entera es la de Jarvis con los colores de Lucy (`lucy-remota/visuales/panel.html`, con WebView2): arriba «L U C Y», el visual, pestañas con bordes redondeados (Inicio, Conexión, Lucy PC, Programas, Historial), el estado, el engranaje y «Cambiar visual».
- Inicio = el HUD de Jarvis: Conversación, Teléfono (conexión y latencia en vivo), Latencia, Sesión, Capas, Órdenes, Tiempo en cada estado, Actividad, leyenda grande, línea de tiempo de 2 minutos y espectro.
- Ajustes (engranaje): General, Permisos, Música, Avisos y privacidad, Actualizaciones, Avanzado y Acerca de. Las actualizaciones pasaron ahí (y un botón «Actualizar» arriba cuando hay una).
- Sin degradados: ni en la página ni en la ventana clásica (fondo y botones lisos).
- Vincular, desvincular, confirmar y avisos se hacen dentro de la misma ventana (sin ventanas de Windows).
- Sin WebView2 queda la ventana clásica de antes.
- Autoprueba: la ventana corre en su propio hilo STA (lo pide WebView2) y saca captura de cada pestaña y cada ajuste.

## Lucy PC 1.8.0 (13/12) — escucha continua y ajustes de Jarvis
- Escucha continua (como Jarvis, con Gemini Live): micrófono siempre abierto, conversación en vivo, se calla si hablás por encima. Las acciones usan las mismas órdenes y permisos que el teléfono; apagar, reiniciar, suspender y papelera piden un clic en la ventana. Máximo 8 acciones por pedido y regla contra órdenes escondidas en archivos o sitios.
- Ajustes como Jarvis: «¿Cómo te llamo?», voz de Google o de ElevenLabs, las 8 voces con «Escuchar» (muestras en español latino), auriculares, Clave de Google (probar y guardar, cifrada con DPAPI), Voz personalizada (ElevenLabs: buscar voces, pegar ID, probar, apagar), permiso «Abrir y cerrar programas» y «Abrir sitios y buscar».
- Estética: «Lucy - original» o «Jarvis - moderno» (las paletas de Jarvis por visual).
- Las muestras y avisos de voz se generan una sola vez en la nube con la clave secreta (tools/voces_es.py) y van adentro del .exe.
- Autoprueba: conexión real con Gemini Live (saludo con voz + herramienta get_time) usando la clave secreta sólo en ese paso.

## Lucy PC 1.8.1 (13/12) — siempre atenta, responde sólo cuando la llaman

- La escucha continua viene prendida: con el programa abierto Lucy escucha todo el tiempo (Gemini Live, como Jarvis).
- Nuevo ajuste «Sólo cuando me llaman «Lucy»» (prendido): responde y ejecuta acciones sólo si el turno dice «Lucy» / «ey Lucy»; después sigue la charla 8 s sin repetir el nombre. Lo que no es para ella no suena y sus herramientas no se ejecutan (se le responde «no era para vos»). La instrucción del modelo también le pide silencio ante charlas ajenas.
- Botón «Hablarle ahora (sin decir «Lucy»)». Estado en la ventana: «Atenta: decile «Lucy»» / «En charla con vos».
- Si «Lucy en esta PC» (la de antes) estaba prendida, se apaga al arrancar la escucha para no responder dos veces.
- Autoprueba: reconocimiento de la palabra «Lucy» (5 llamadas, 6 frases ajenas como «Lucía» o «luz») y, con la clave, la reacción del modelo a una charla ajena.
- La clave de Gemini viene adentro del .exe (secreto GEMINI_API_KEY al compilar, como Sara y Lucy del celular); la que se pegue en Ajustes tiene prioridad.
- Sin probar: micrófono real (la máquina de pruebas no tiene).
- Barras de desplazamiento: finas y del color de la estética (sin flechas ni fondo blanco); la fila de solapas de Ajustes ya no muestra barra y se corre con la rueda del mouse.

## Sara 1.7.3 y Lucy Android 1.8.3 (13/12) — voces de Jarvis como en la PC

- Las 8 voces de Jarvis ahora hablan con acento latino (el mismo de Lucy en la PC); las frases guardadas con el acento anterior no se reusan.
- «Escuchar»: al tocar una voz suena su muestra grabada (viene en la app: no gasta Internet ni cupo). Lucy dice «soy Lucy» y Sara «soy Sara» (muestras generadas en la nube con el secreto GEMINI_API_KEY).
- Descripciones iguales a las de la PC.

## Lucy PC 1.8.2 (13/12) — la escucha continua no ejecutaba las órdenes

- Causa: la orden de Gemini (abrir Steam, crear archivo) llega muchas veces ANTES que el texto de lo que dijiste; el filtro de «Lucy» todavía no lo había visto y la rechazaba (y le decía al modelo «quedate en silencio»). Ahora espera hasta 3 s a que llegue el texto antes de decidir; el rechazo es neutro.
- «Lucía» también cuenta como «Lucy» (Google a veces lo escribe así).
- Instrucción con ejemplos (abrir programa, crear archivo en el escritorio, volumen, búsqueda).
- El registro anota cada orden de la escucha (intención, datos, resultado) y lo que oyó cuando no era para Lucy.
- Autoprueba con VOZ: audios grabados («Che Martín…», «Lucy, creá un archivo en el escritorio…», «Lucy, abrí el bloc de notas») pasados como micrófono por el mismo camino que en tu PC.

## Lucy PC 1.8.3 (13/12) — charla seguida, sin la Lucy vieja y con globito

- La Lucy vieja seguía apareciendo (con su voz): si se estaba bajando/actualizando cuando la escucha la apagaba, se abría igual; y la que quedaba abierta de otra vez no se cerraba. Ahora no arranca con la escucha prendida, no se abre si la apagaron mientras se bajaba, y se cierra cualquier Lucy.exe que haya quedado (y su inicio con Windows viejo).
- Charla seguida como Jarvis: después de «Lucy» sigue escuchando y respondiendo sin repetir el nombre hasta 30 s de silencio (cada vez que le hablás se renueva). La instrucción ya no le dice «ante la duda, silencio» (por eso callaba a la segunda frase).
- Globito flotante al minimizar (o en la bandeja): esfera que reacciona a tu voz y a la de Lucy, estado y última frase; se arrastra, doble clic abre la ventana; se apaga en Lucy PC.
- Autoprueba con voz: suma «Y ahora cerrá el bloc de notas» sin decir «Lucy» (tiene que hacerlo) y captura del globito.

## Sara 1.7.4, Lucy Android 1.8.4 y Lucy PC 1.8.4 (13/12) — personalidad JARVIS de fábrica

- Nueva personalidad de fábrica, como JARVIS: trata de usted y dice «señor» (o «señora», a elección): «Listo, señor», «Enseguida, señor», «¿Algo más, señor?». La frase al hacer una orden pasa a «Enseguida, señor.».
- «Informal (la Lucy/Sara de toda la vida)»: con «vos», cercana (la de antes). En el celular también queda «Con humor».
- Quien tenía la de fábrica anterior («amiga») pasa a JARVIS; se vuelve a la informal en Ajustes › Personalidad (celular) o Ajustes › General › Cómo te habla (PC).
- Las instrucciones de la IA ya no fijan el voseo: el idioma y el trato salen de la personalidad.

## Lucy PC 1.8.5 — Lucy autónoma (pantalla, memoria, recordatorios)
- Herramientas propias de la escucha continua: `look_at_screen` (manda una captura a Gemini Live y la describe), `remember` / `forget` (memoria.json, se le pasa a la IA al conectar), `set_reminder` (en X minutos, a una hora, o todos los días), `list_reminders`, `cancel_reminder`.
- Los recordatorios vencen solos: Lucy los dice en voz alta aunque no la hayas llamado, con globo en la bandeja y línea en el panel.
- Globito: ahora sólo aparece cuando Lucy va a responder o está hablando (y la ventana no está al frente); se va a los 4 s. Nuevo ajuste «Opacidad del globito» (30–100 %).
- Autoprueba: memoria y recordatorios (sin IA), captura de pantalla, y con voz: «acordate…», «recordame…», «mirá la pantalla» y un recordatorio que vence solo.
- **Prioridad Android:** de fábrica Lucy PC vuelve a funcionar como siempre: recibe las órdenes de Lucy de Android y la escucha en la PC está apagada (ajuste nuevo `LocalMode`, falso de fábrica; reemplaza a `Listen`). La pestaña «Lucy PC» pasa a llamarse **«Lucy local»**: al activarla, Lucy escucha en la PC y `CommandRegistry.PhoneOrdersBlocked` rechaza las órdenes del teléfono (`unauthorized`, código `local_mode`). La Lucy vieja (descarga en .zip) no se abre nunca más y su sección queda oculta. Autoprueba «modo Lucy local».

## Lucy PC 1.8.6 — Lucy maneja la PC + arreglos de música
- **Mouse y teclado (Lucy local):** herramientas `click` (x/y 0–1000 sobre la última captura, derecho y doble), `type_text`, `press_keys` (atajos; bloqueados shift+supr, win+l, ctrl+alt+supr) y `scroll`. Después de cada acción le manda la pantalla nueva, así sigue paso a paso. Si la persona mueve el mouse, frena («PARÉ»). Pide confirmación antes de mandar, publicar, comprar, pagar o borrar; nunca escribe contraseñas ni tarjetas. Ajuste `AllowControl` (prendido de fábrica) en la pestaña «Lucy local». Autoprueba «manejar la PC» (clic en un botón y escribir en un campo).
- **Música en una pestaña de Chrome:** si Windows no deja escribirle a la ventana, abre la canción en otra pestaña y cierra la vieja (antes fallaba). `BringToFront` reintenta enganchándose al hilo de la ventana del frente.
- **Otra app web de música elegida en Ajustes** (que no sea YouTube Music/Spotify): ahora se abre y se busca adentro (antes se ignoraba y se usaba YouTube Music). La autoprueba de «poné música sin decir qué» acepta cualquier canción (elige según tus gustos).
- **Toda app de música a escondidas:** si no estás mirando la app de música, el cambio de canción pasa sin que se vea (transparente y vuelve a donde estaba, con tu ventana al frente), sólo se hace a la vista si la app de música está al frente. Ahora también en **Spotify** (abre `spotify:search:` y toca «Play …» del primer resultado por accesibilidad; antes abría la búsqueda al frente y no ponía nada), en **otra app web elegida** y en **SoundCloud, Deezer, Apple Music, Amazon Music y Tidal** (ventana de app escondida y minimizada, una sola por servicio). Autoprueba «app de música a escondidas» con el bloc de notas al frente. Spotify no se pudo probar en el servidor (no está instalado ahí).
- **Colores de Jarvis de fábrica** (Lucy PC 1.8.6 y Lucy Android 1.8.5): en la PC la estética «Jarvis - moderno» pasa a ser la de fábrica (se cambia una sola vez en las instalaciones existentes con `EsteticaV`; «Lucy - original» se sigue eligiendo en Ajustes). En Android, la app usa la paleta de Jarvis (petróleo #2FB5A8, celeste #38E1FF, violeta #8B7CFF, ámbar #FFB23F, fondo #05070F) y los visuales (`visuales/lucy.html`) usan la paleta de Jarvis de cada visual (`?estetica=lucy` vuelve a los de Lucy). El ícono de la app no cambió.

## Sara 1.7.5 / Lucy Android 1.8.5 — sólo voces de Jarvis + visuales animados
- **Voces:** quedan sólo las 8 de Jarvis (Kore, Aoede, Leda, Zephyr, Charon, Puck, Fenrir, Orus); se sacaron las de Piper (Daniela, Claude, Sharvard) y «Otras». De fábrica Kore. Causa de «elijo Kore y habla Daniela»: la voz común de Gemini (TTS) tiene un cupo gratis muy chico; al acabarse (429) hablaba Daniela 30 minutos. Ahora sigue la MISMA voz por Gemini Live (`GeminiLiveSpeech`, OkHttp WebSocket, como Lucy PC), que tiene mucho más cupo. Sin Internet, habla la voz del teléfono.
- **Lucy Android:** botón «Verlos animados y elegir» en Ajustes › Activación › «Cómo se ve Lucy»: la grilla de la PC con los 10 visuales animados.

## Sara 1.7.6 / Lucy Android 1.8.6
- «Verlos animados y elegir» se abría vacío en el teléfono (el WebView del diálogo quedaba con alto 0): ahora usa el alto y ancho de la pantalla, y la página tiene un respaldo con el alto de la pantalla.
- Sara tiene los mismos 10 visuales que Lucy (inicio, esfera al llamarla y Ajustes › «Cómo se ve Sara»), con «Sara» en el anillo y en el mapa mental, y la rama «Apps» en vez de «Computadora».
- CI: las órdenes de prueba en el emulador se reintentan si Sara sigue hablando («OCUPADA»).
- Probado: compilación, emulador (la esfera muestra el mapa mental) y la grilla de 10 visuales en un navegador del tamaño de un teléfono. No probado en un teléfono real.

## Sara 1.7.7 / Lucy Android 1.8.7
- Micrófono siempre del teléfono: nunca se abre el canal de llamada (SCO) del Bluetooth; la voz sale por el multimedia (auto o parlante). Se quitaron de Ajustes las opciones de micrófono Bluetooth y «hablar por el manos libres». (Registro: «Voz por el canal de llamada del Bluetooth (KP-C19A)».)
- La voz de Gemini ya no cuelga a Sara: la conexión bloqueante se abandona a los 6 s (antes hasta 15 s por frase y ~46 s en total en el registro); si no llega, 5 minutos con la voz del teléfono.
- Clima: el nombre de la ciudad (Geocoder, sin tiempo límite) como mucho 3 s.
- Palabra de activación en modo «Ey …»: si el verificador oye el nombre solo, sin otras palabras alrededor, vale (el «ey» se perdía: «oyó «sara | »» rechazado).
- Visual de la pantalla de inicio: dentro de Compose el WebView dibujaba (60 cuadros/s, adjunto y visible) pero no se veía; ahora va encima de la pantalla en el lugar del recuadro, transparente (flota, sin cuadrado), como la esfera.
- Probado en el emulador: visual de inicio de Lucy visible, órdenes de Sara, clima entendido (sin internet esa vez). No probado en teléfono real ni en el auto.

## Sara 1.7.8 / Lucy Android 1.8.8
- Voz elegida siempre: Gemini Live en vivo, suena con el primer pedazo de audio (no espera la frase entera); si no, la voz común (frase entera, hasta 15 s). La voz del teléfono sólo para esa frase si no hay forma (sin Internet); se quitó la pausa de 5 minutos. (Registro: el clima salió con la voz del teléfono.)
- Llamado: en el modo «Ey …» vale el nombre que oye el verificador rápido, sin exigir el «ey» (registro de Lucy: de 10:31 a 11:43 ningún llamado aceptado; «luci | », «luci | sí» rechazados). Además se saltea la transcripción libre (1-2,5 s en el Blackview).
- Distancia: potenciador automático de fábrica ×16 (opciones hasta ×16, clave nueva para que todos tomen el valor) y el detector refuerza hasta ×12.
- Probado: pruebas del núcleo, compilación y emulador de Sara y Lucy. No probado en teléfono real ni a 5 m.

## Sara 1.7.9 / Lucy Android 1.8.9
- Bluetooth: al desconectarse se apagan solas aunque la app haya quedado en Recientes (antes sólo si se había quitado sola de Recientes; en el registro, tras «desconectate» siguió prendida). Espera 30 s por si el auto «parpadea».
- Varias consultas juntas: «decime la hora, el clima y bloqueá la pantalla» hace las tres en orden. Antes la frase entera iba a la charla y sólo daba la hora.

## Sara 1.7.10 / Lucy Android 1.8.10
- Clima: «ortiga» se entiende como Artigas, y una segunda pregunta pegada («así que tiempo va a ser mañana») ya no se toma como parte del nombre de la ciudad.

## Lucy PC 1.8.7
- Globito: se ve mientras Lucy espera tu respuesta (30 s después de hablar), no sólo cuando habla. Se va solo al cerrarse la charla, o enseguida si te despedís («nada Lucy, gracias», «chau», «desaparecé»: herramienta nueva `end_conversation`).
- «Mostrá YouTube Music» fallaba aunque estaba abierto (es una ventana de Chrome, no un programa propio): ahora busca la ventana de la app web.
- Música a escondidas con YouTube Music cerrado: decía «listo» y no sonaba (Chrome no arranca el sonido en una ventana que nace minimizada). Ahora la ventana queda transparente hasta que suena y recién ahí se minimiza; si no arranca, queda detrás de tus ventanas (sin minimizar) y lo avisa.

## Lucy PC 1.8.8
- Elegía Spotify sola al pedir música: ahora sólo usa una app si la nombrás; si no, YouTube Music.
- «Cerrá YouTube Music» decía «no está abierto» con la ventana minimizada: ahora encuentra y cierra la ventana de la app web.
- Decía «tuve un inconveniente de conexión» cada ~9 minutos: era Google renovando la conexión (normal). Ahora se reconecta en silencio.

## Lucy Linux 1.0.0 (nueva)
- Instalador `LucyRemota-Linux-v1.0.0.deb` (Ubuntu, Debian, Mint… de 64 bits). Arranca sola al iniciar sesión.
- Misma Lucy: escucha con «Lucy» (clave de Google), volumen, música (YouTube Music / Spotify), abrir/cerrar/mostrar programas, bloquear, apagar/reiniciar/suspender (con confirmación), archivos dentro de tu carpeta, avisos, y se vincula con el teléfono por QR igual que en Windows.
- La ventana es una página en el navegador que sólo se ve desde esta PC (127.0.0.1).
- Probado en CI: se instala con apt, autoprueba con teléfono simulado, se desinstala. No probado: escritorio real con micrófono y parlantes.
- Release: las secciones «Móviles» y «PC» van en la descripción (GitHub no deja renombrar «Assets» ni agregar pestañas).

## Lucy PC 1.8.9
- «Buscá Gladio Mori» fallaba siempre con «Esa carpeta está protegida»: la búsqueda en todos los discos tomaba D:\ (la raíz) como carpeta protegida. Ahora recorre los discos enteros y sólo saltea lo protegido de adentro (Windows, Archivos de programa, claves).
- Sin el índice de Windows (indexación apagada) la búsqueda recorre todos los discos a la vez, más hondo (8 niveles) y con tope de 7 s (el teléfono espera unos 10 s).
- «Abrí Gladio Mori»: si el programa no está en la lista, lo busca a fondo en los discos (hasta 6 s; carpetas y .exe parecidos, «Gladio.Mori v1.0.82» ≈ «Gladius Mori») y lo recuerda para la próxima.
- Abrir una ruta dicha de memoria con el nombre no exacto (D:\Juegos\Gladio Mori) corrige con la carpeta más parecida.
- Lucy ahora usa primero «abrir programa» para juegos, después «buscar archivo»; no inventa rutas ni va al menú Inicio con el mouse.
- Everything: no se agregó. Sólo responde si está abierto todo el tiempo con su índice; el error real era el de la raíz del disco. No probado en una PC real con el juego.

## Lucy PC 1.8.10
- Decir sólo el nombre de un juego alcanza: la lista de Lucy ahora suma los juegos de Steam (todas sus bibliotecas, se abren por Steam), Epic Games (por su lanzador) y GOG, y los portables de otros discos más hondo (4 niveles). Si no está en la lista, sigue la búsqueda a fondo de 1.8.9.
- No probado en una PC real con Steam/Epic/GOG: probado en CI sin esos lanzadores.

## Lucy PC 1.9.2
- Lucy contesta hablando en vez de abrir el navegador: el tiempo, noticias, resultados, precios, recetas, datos… los busca con la búsqueda de Google integrada (como Sara y Lucy del celular, que ya lo hacían) y los dice en la charla. Sólo abre el navegador si se le pide explícitamente («abrí YouTube», «mostrame en Chrome…»). También en Lucy Linux (mismo código).
- Integración completa: Ctrl+Alt+Supr ahora saca siempre (antes, si el Administrador de tareas quedaba detrás de Lucy, no salía). Lo detecta por el teclado, por la pantalla segura de Windows y por cualquier Administrador de tareas nuevo.
- Botón «Salir de integración completa» en Lucy local (el mismo botón de entrar cambia de texto).
- Integración completa: se ven las pestañas, el engranaje de ajustes, la conexión y todo lo demás (antes los escondía); sólo cambia que ocupa toda la pantalla.
- La autoprueba con voz pregunta «¿qué tiempo hace hoy en Buenos Aires?» y verifica que lo diga hablando, sin web_search ni open_website.

## Lucy PC 1.9.1
- Si a la PC le falta WebView2 (algunos Windows 10), Lucy abría la ventana clásica (barra lateral, sin «Integración completa»). Ahora lo instala sola (gratis, de Microsoft, para el usuario, sin pedir administrador; sólo si el instalador está firmado por Microsoft) y cambia a la ventana nueva sin reiniciar. Si no puede, avisa cómo bajarlo.
- No probado en una PC sin WebView2 (las de la compilación ya lo traen).

## Lucy PC 1.9.0
- Nueva «Integración completa» (pestaña Lucy local): Lucy ocupa toda la pantalla como un juego (sin bordes, por encima de la barra de tareas) para usar la PC como compañera por voz. Bloquea la tecla Windows, Alt+Tab, Alt+F4, Alt+Esc, Ctrl+Esc y Ctrl+Shift+Esc; la salida es Ctrl+Alt+Supr (Windows no deja bloquearlo) › Administrador de tareas, que la devuelve a su ventana normal (o cerrar sesión/bloquear/apagar).
- Si algo se pone adelante sin pedirlo, Lucy vuelve al frente. Si le pedís que abra algo (programa, juego, archivo, página, Word, correo), se corre para que lo uses y vuelve sola cuando lo cerrás. Mientras está integrada, la PC no se suspende ni apaga la pantalla. Prende la escucha (necesita la clave de Google).
- Opción «Al prender la PC, entrar directo» (con «Iniciar con Windows»).
- Lo tecleado por Lucy cuando maneja la PC no se bloquea. Si Lucy se cierra o se cuelga y Windows la termina, las teclas vuelven a andar solas (el bloqueo es del proceso).
- Probado en la autoprueba de la compilación (pantalla completa, teclas, volver al frente, correrse y volver). No probado en las notebooks reales.

## Lucy Linux 2.0.0
- Ahora es el MISMO programa que Lucy para Windows: comparte el cerebro (Lucy en vivo, ajustes, memoria, recordatorios, archivos, Word, PDF, gustos de música, preparar el teléfono) y la ventana (visuales/panel.html con la misma estética, mapa mental, pestañas, ajustes, vinculación con QR). Lo de Windows que no corre en Linux está marcado con `#if !LINUX`; lo propio de Linux está en `lucy-remota/linux/LucyLinux`.
- Ventana nativa con WebKitGTK (Photino), globito con GTK, ícono en la bandeja, una sola Lucy abierta a la vez, arranca escondida al iniciar sesión.
- Programas y juegos por su nombre: menú de aplicaciones (.desktop, Flatpak, Snap), Steam, AppImage y portables, más búsqueda a fondo. Sonido con PulseAudio/PipeWire o ALSA. Volumen, brillo, bloquear, apagar (con o sin systemd), pantalla, mouse y teclado (xdotool en X11, ydotool en Wayland).
- «Bloc de notas», «calculadora», «terminal» y «navegador» también encuentran los programas de Linux (gedit, mousepad, xed, kate, galculator, konsole, chromium…). Cerrar un programa funciona también sin wmctrl o en Wayland (le pide al programa que se cierre, como la X).
- Para todo Linux con .deb de 2022 en adelante: la librería de la ventana se compila sobre Ubuntu 22.04 (la de NuGet pedía glibc 2.38 y no arrancaba en Debian 12). El .deb se instala y prueba entero en Debian 12, Debian 13, Ubuntu 22.04 y 24.04 en cada compilación.
- Límites: necesita WebKitGTK 4.1 (no está en Debian 11, Ubuntu 20.04 ni antiX 21/22). En Wayland el mouse y el teclado necesitan ydotool, y algunas cosas (ventanas de otros programas) funcionan sólo en X11. No probado en un escritorio real: probado en contenedores con pantalla virtual.

## Lucy Linux 2.0.1
- Al instalar el .deb se instala TODO lo que Lucy usa, sin pasos aparte (antes varias cosas eran «recomendadas» y antiX no instala recomendados): sonido (PulseAudio/PipeWire y ALSA), mouse y teclado (xdotool; ydotool en Wayland), ventanas (wmctrl), música (playerctl y Chromium/Chrome para la ventana de YouTube Music como en Windows; en Ubuntu, donde Chromium sólo existe como snap, se usa el navegador que ya esté), brillo, papelera, búsqueda instantánea de archivos (locate), avisos, teléfono por cable (adb), bloqueo de pantalla y capturas en Wayland.
- Wayland: ydotool va como recomendado (Debian 13 lo sacó de sus repositorios; donde existe se instala solo). Regla de udev para que la persona frente a la PC pueda usar ydotool (uaccess, no cualquier usuario), y Lucy arranca su servicio sola.
- Sin systemd (antiX, MX con sysvinit): regla de sudo que permite sólo apagar, reiniciar y suspender sin contraseña; si no es válida en ese sistema, se quita al instalar.
- Probado: instalación en contenedores limpios verificando que no falte ninguna herramienta. No probado en un escritorio real.
