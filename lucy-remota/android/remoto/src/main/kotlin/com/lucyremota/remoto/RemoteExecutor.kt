package com.lucyremota.remoto

import com.lucyremota.nucleo.execution.CommandExecutor
import com.lucyremota.nucleo.execution.Confirmation
import com.lucyremota.nucleo.execution.ExecutionResult
import com.lucyremota.nucleo.model.CommandIntent
import com.lucyremota.nucleo.model.ErrorKind
import com.lucyremota.nucleo.model.VolumeChange
import com.lucyremota.nucleo.model.label
import com.lucyremota.protocolo.CommandStatus
import com.lucyremota.protocolo.PhoneLink
import org.json.JSONObject

/**
 * Ejecutor de Lucy Remota: convierte cada intención en una orden estructurada para Windows, la manda
 * y espera la confirmación de la PC antes de decir que se hizo. Lo que no es de la PC (charla,
 * preguntas, cuentas, recordar cosas) lo resuelve [local] en el teléfono.
 */
class RemoteExecutor(
    private val link: PhoneLink,
    private val local: CommandExecutor,
    private val orders: OrderLog,
    /** Lo último que se escuchó (para el historial de la pantalla). */
    private val lastHeard: () -> String,
    /**
     * Lucy completa (con todo lo de Sara en el teléfono): lo que no es de la PC lo hace el teléfono, y
     * la música, el volumen y las apps van a la PC sólo si hay una conectada (si no, en el teléfono).
     * Lo que nombra la computadora («bloqueá la compu») va siempre a la PC.
     */
    private val phoneFallback: Boolean = false,
    /** Dónde se guarda el servicio de música preferido para la PC (se pregunta una sola vez). */
    private val prefs: com.lucyremota.nucleo.memory.MemoryStore? = null,
    /** Qué hacer con la pantalla de la PC en el teléfono (mirarla con la IA o guardarla). */
    private val screen: ScreenHandler? = null,
    /** Qué suena en el teléfono (para pasar la música a la PC). */
    private val phoneNowPlaying: suspend () -> com.lucyremota.nucleo.execution.NowPlayingInfo? = { null },
    /** Canciones más conocidas de un artista («poneme música de Linkin Park» → 3 opciones). */
    private val songs: com.lucyremota.nucleo.skills.SongCatalog? = null,
    /** Ajuste «Elegir entre 3 canciones». */
    private val songChoices: () -> Boolean = { false },
    /** IA para entender cuál canción eligió cuando las reglas no alcanzan. */
    private val ai: com.lucyremota.nucleo.memory.ConversationalAssistant? = null,
    /** «Mostrame la PC»: abre DualScreen o la pantalla en vivo de Lucy. */
    private val viewer: ScreenViewer? = null,
) : CommandExecutor {

    /** Dónde se ve y se maneja la pantalla de la PC en el teléfono. */
    interface ScreenViewer {
        enum class Opened { OPENED, UNAVAILABLE, NEEDS_TAP }
        /** DualScreen está instalado en el teléfono. */
        fun hasDualScreen(): Boolean
        /** Abre DualScreen conectado a esa PC (nombre de Windows; [alias]: el que tenga en DualScreen). */
        suspend fun openDualScreen(pcName: String, alias: String?): Opened
        /** Abre la pantalla en vivo de Lucy. */
        suspend fun openBuiltIn(): Opened
        /** Para el registro. */
        fun note(msg: String) {}
    }

    /** La pantalla de la PC llegó al teléfono. */
    interface ScreenHandler {
        /** Respuesta para decir en voz alta (la IA mira la imagen). */
        suspend fun describe(image: ByteArray, mime: String, question: String): String
        /** La guarda en la galería; devuelve lo que se dice. */
        suspend fun save(image: ByteArray, mime: String): String
    }

    /** Una orden para Windows: intención + parámetros con su tipo. */
    data class Remote(val intent: String, val params: JSONObject = JSONObject())

    override suspend fun execute(intent: CommandIntent): ExecutionResult {
        if (intent is CommandIntent.Sequence) {
            // «Bajá el volumen y abrí Chrome»: una por una, se dice el resultado de cada una.
            val said = mutableListOf<String>()
            for (step in intent.steps) {
                val r = execute(step)
                if (r.confirmation != null || r.followUp != null) return r.copy(response = (said + r.response).joinToString(" "))
                said += r.response
                if (!r.success) return r.copy(response = said.joinToString(" "))
            }
            return ExecutionResult(true, said.joinToString(" "), informative = true)
        }
        // «Usá Spotify para la música»: es el servicio de la PC (sólo en Lucy completa, sin PC, se busca una app del teléfono).
        if (intent is CommandIntent.Remember && intent.key == com.lucyremota.nucleo.memory.MemoryKeys.MUSIC_APP && prefs != null &&
            (!phoneFallback || link.state.value is com.lucyremota.protocolo.LinkState.Connected)
        ) {
            val service = MusicServices.parse(intent.value)
            if (service != null) {
                prefs.put(MusicServices.KEY, service)
                return ExecutionResult(true, "Listo, en la computadora la música la pongo en ${MusicServices.label(service)}.")
            }
            if (!phoneFallback) {
                return ExecutionResult(false, "No conozco ese servicio de música. Decime, por ejemplo, YouTube Music o Spotify.", ErrorKind.EXECUTION_FAILED)
            }
        }
        // La primera vez que se pide música para la PC: «¿Qué servicio de música preferís?».
        if (intent is CommandIntent.PlayMusic && prefs != null && link.state.value is com.lucyremota.protocolo.LinkState.Connected &&
            MusicServices.parse(intent.app) == null && prefs.get(MusicServices.KEY) == null
        ) {
            return ExecutionResult(true, "", followUp = com.lucyremota.nucleo.execution.FollowUp(
                "¿Qué servicio de música preferís? Spotify, YouTube Music, YouTube, SoundCloud u otro.",
            ) { answer ->
                val service = MusicServices.parse(answer)
                if (service == null) {
                    ExecutionResult(false, "No conozco ese servicio. Decime, por ejemplo, Spotify o YouTube Music.", ErrorKind.EXECUTION_FAILED)
                } else {
                    prefs.put(MusicServices.KEY, service)
                    execute(intent)
                }
            })
        }
        // «Poneme música de Linkin Park»: 3 canciones para elegir; la elegida se pone en la PC.
        val catalog = songs
        if (intent is CommandIntent.PlayMusic && intent.query != null && catalog != null && songChoices()) {
            // «Música de Arjona» seguro es un artista; «poné Arjona» se fija si el nombre es de un artista.
            val q = intent.query!!
            val top = runCatching {
                kotlinx.coroutines.withTimeoutOrNull(6_000) { if (intent.artist) catalog.topSongs(q, 3) else catalog.topSongsIfArtist(q, 3) }
            }.getOrNull().orEmpty()
            if (top.size >= 2) {
                return ExecutionResult(true, "", followUp = com.lucyremota.nucleo.execution.FollowUp(songOptions(intent.query!!, top)) { answer ->
                    chooseSong(answer, top, intent, retry = true)
                })
            }
        }
        if (intent is CommandIntent.Skill && intent.skill == PcInterpreter.PC) {
            when (intent.action) {
                "GET_SCREEN" -> return screenToPhone(intent.args[PcInterpreter.QUESTION], save = intent.args[PcInterpreter.SAVE] != null)
                PcInterpreter.HANDOFF_TO_PC -> return handoffToPc()
                PcInterpreter.SHOW_PC -> return showPc()
                PcInterpreter.HANDOFF_TO_PHONE -> return handoffToPhone()
            }
        }
        if (phoneFallback) {
            val forPc = intent is CommandIntent.Skill && intent.skill == PcInterpreter.PC
            val remote = if (forPc || (intent !is CommandIntent.Skill && link.state.value is com.lucyremota.protocolo.LinkState.Connected)) toRemote(intent) else null
            return if (remote != null) send(remote, confirmed = false) else local.execute(intent)
        }
        val remote = toRemote(intent) ?: return localOrExplain(intent)
        return send(remote, confirmed = false)
    }

    private fun songOptions(asked: String, top: List<com.lucyremota.nucleo.skills.Song>): String {
        val artist = top.firstOrNull()?.artist?.ifBlank { null } ?: asked
        return "De $artist tengo: ${top.mapIndexed { i, s -> "${i + 1}, ${s.title}" }.joinToString("; ")}. ¿Cuál querés?"
    }

    private suspend fun chooseSong(answer: String, top: List<com.lucyremota.nucleo.skills.Song>, asked: CommandIntent.PlayMusic, retry: Boolean): ExecutionResult {
        val index = com.lucyremota.nucleo.skills.SongChoice.resolve(answer, top, ai)
        return when {
            index == com.lucyremota.nucleo.skills.SongChoice.CANCEL -> ExecutionResult(true, "Listo, no pongo nada.")
            index != null -> {
                val song = top[index]
                // Directo a la PC (sin volver a preguntar).
                send(toRemote(CommandIntent.PlayMusic(listOf(song.title, song.artist).filter { it.isNotBlank() }.joinToString(" "), asked.app))!!, confirmed = false)
            }
            retry -> ExecutionResult(true, "", followUp = com.lucyremota.nucleo.execution.FollowUp("No te entendí cuál. Decime el número, del 1 al ${top.size}, o el nombre de la canción.") { again ->
                chooseSong(again, top, asked, retry = false)
            })
            else -> ExecutionResult(false, "No te entendí cuál.", ErrorKind.RECOGNITION_FAILED)
        }
    }

    /** «¿Quisiste decir Steam o Spotify?» → «el segundo», «Spotify», «sí» (si había uno solo). */
    private suspend fun chooseProgram(answer: String, options: List<Pair<String, String>>, retry: Boolean): ExecutionResult {
        val n = com.lucyremota.nucleo.interpreter.TextNormalizer.normalize(answer)
        val yes = options.size == 1 && Regex("^(si|sí|dale|ese|eso|abrilo|abrila|ok|okey|exacto|correcto)\\b").containsMatchIn(n)
        val index = if (yes) 0 else com.lucyremota.nucleo.skills.SongChoice.pick(answer, options.map { com.lucyremota.nucleo.skills.Song(it.first, "") })
        return when {
            index == com.lucyremota.nucleo.skills.SongChoice.CANCEL || Regex("^no\\b").containsMatchIn(n) -> ExecutionResult(true, "Listo, no abro nada.")
            index != null -> {
                val (name, id) = options[index]
                send(Remote("OPEN_APPLICATION", JSONObject().put("name", name.take(80)).put("id", id.take(400))), confirmed = false)
            }
            retry -> ExecutionResult(true, "", followUp = com.lucyremota.nucleo.execution.FollowUp("No te entendí cuál. Decime el nombre o el número.") { again ->
                chooseProgram(again, options, retry = false)
            })
            else -> ExecutionResult(false, "No te entendí cuál.", ErrorKind.RECOGNITION_FAILED)
        }
    }

    /**
     * Lo que no va a la PC. En el teléfono Lucy sólo informa (hora, clima, cuentas, preguntas, charla,
     * recuerdos): no hace acciones en el teléfono (ni música, ni apps, ni mensajes, ni alarmas).
     */
    private suspend fun localOrExplain(intent: CommandIntent): ExecutionResult = when (intent) {
        is CommandIntent.CloseBackgroundApps -> ExecutionResult(true, "En la computadora no cierro todo junto: decime qué programa cierro.", informative = true)
        is CommandIntent.Skill -> when {
            intent.skill in PHONE_INFO_SKILLS -> local.execute(intent)
            intent.skill == "dispositivo" && intent.action == "desbloquear" ->
                ExecutionResult(true, "Por seguridad Windows no deja desbloquearla a distancia: entrá con tu PIN o contraseña.", informative = true)
            else -> ExecutionResult(false, ONLY_PC, ErrorKind.EXECUTION_FAILED, informative = true)
        }
        is CommandIntent.SendMessage -> ExecutionResult(false, ONLY_PC, ErrorKind.EXECUTION_FAILED, informative = true)
        else -> local.execute(intent) // charla, preguntas, memoria, cancelar
    }

    /** Intención del intérprete → orden de Windows (o null si se resuelve en el teléfono). */
    private fun toRemote(intent: CommandIntent): Remote? = when (intent) {
        is CommandIntent.PlayMusic -> Remote("MEDIA_PLAY", JSONObject().apply {
            intent.query?.let { put("query", it.take(120)) }
            (MusicServices.parse(intent.app) ?: prefs?.get(MusicServices.KEY))?.let { put("app", it) }
        })
        CommandIntent.Pause, CommandIntent.StopMusic -> Remote("MEDIA_PAUSE")
        CommandIntent.Resume -> Remote("MEDIA_RESUME")
        CommandIntent.Next -> Remote("MEDIA_NEXT")
        CommandIntent.Previous -> Remote("MEDIA_PREVIOUS")
        CommandIntent.NowPlaying -> Remote("MEDIA_NOW_PLAYING")
        is CommandIntent.AdjustVolume -> when (val c = intent.change) {
            is VolumeChange.Increase -> Remote("SET_VOLUME", JSONObject().put("delta", c.points ?: 10))
            is VolumeChange.Decrease -> Remote("SET_VOLUME", JSONObject().put("delta", -(c.points ?: 10)))
            is VolumeChange.SetTo -> Remote("SET_VOLUME", JSONObject().put("level", c.percent.coerceIn(0, 100)))
            VolumeChange.Max -> Remote("SET_VOLUME", JSONObject().put("level", 100))
            VolumeChange.Mute -> Remote("MUTE_AUDIO", JSONObject().put("muted", true))
            VolumeChange.Unmute -> Remote("MUTE_AUDIO", JSONObject().put("muted", false))
        }
        is CommandIntent.OpenApp -> Remote("OPEN_APPLICATION", JSONObject().put("name", intent.name.take(80)))
        is CommandIntent.Skill -> when {
            intent.skill == PcInterpreter.PC -> Remote(intent.action, typed(intent.args))
            intent.skill == "dispositivo" && intent.action == "bloquear" -> Remote("LOCK_SESSION")
            intent.skill == "dispositivo" && intent.action in setOf("bateria", "info") -> Remote("GET_SYSTEM_INFO")
            intent.skill == "dispositivo" && intent.action == "brillo" -> {
                val pct = intent.args["porcentaje"]?.toIntOrNull()
                when (intent.args["accion"]) {
                    "subir" -> Remote("SET_BRIGHTNESS", JSONObject().put("delta", pct ?: 20))
                    "bajar" -> Remote("SET_BRIGHTNESS", JSONObject().put("delta", -(pct ?: 20)))
                    "fijar" -> pct?.let { Remote("SET_BRIGHTNESS", JSONObject().put("level", it.coerceIn(0, 100))) }
                    else -> null
                }
            }
            else -> null
        }
        else -> null
    }

    /** Los parámetros del intérprete vienen como texto: los números y sí/no van con su tipo. */
    private fun typed(args: Map<String, String>): JSONObject = JSONObject().apply {
        args.forEach { (k, v) ->
            when {
                k == PcInterpreter.QUESTION || k == PcInterpreter.SAVE -> Unit
                v.toIntOrNull() != null && k in NUMERIC -> put(k, v.toInt())
                v == "true" || v == "false" -> put(k, v.toBoolean())
                else -> put(k, v)
            }
        }
    }

    private fun connected() = link.state.value is com.lucyremota.protocolo.LinkState.Connected

    /** Una orden que pide un dato: el estado final con su resultado. */
    private suspend fun ask(intent: String, params: JSONObject = JSONObject()): CommandStatus {
        val heard = lastHeard()
        return link.send(intent, params, expiresMs = 15_000) { st ->
            orders.upsert(SentOrder(st.commandId, System.currentTimeMillis(), heard, intent, st.status, st.message))
        }
    }

    /** «¿Qué hay en mi pantalla?» / «mandame la pantalla»: la PC manda la imagen y el teléfono la mira o la guarda. */
    private suspend fun screenToPhone(question: String?, save: Boolean): ExecutionResult {
        val handler = screen ?: return ExecutionResult(false, "Eso todavía no lo hago.", ErrorKind.EXECUTION_FAILED)
        if (link.catalog.value.isNotEmpty() && link.catalog.value.none { it.name == "GET_SCREEN" }) {
            return ExecutionResult(false, "Para eso actualizá Lucy Remota en la computadora.", ErrorKind.EXECUTION_FAILED, informative = true)
        }
        val st = ask("GET_SCREEN")
        if (st.status == CommandStatus.NOT_CONNECTED) return ExecutionResult(false, "No encuentro la computadora.", ErrorKind.NETWORK, informative = true)
        val data = st.result?.optString("image").orEmpty()
        if (st.status != CommandStatus.SUCCESS || data.isEmpty()) {
            return ExecutionResult(false, st.message.ifBlank { "No pude ver la pantalla de la computadora." }, ErrorKind.EXECUTION_FAILED, informative = true)
        }
        val image = runCatching { java.util.Base64.getDecoder().decode(data) }.getOrNull()
            ?: return ExecutionResult(false, "La imagen llegó rota.", ErrorKind.EXECUTION_FAILED, informative = true)
        val mime = st.result?.optString("mime")?.ifBlank { null } ?: "image/jpeg"
        return if (save) ExecutionResult(true, handler.save(image, mime), informative = true)
        else ExecutionResult(true, handler.describe(image, mime, question ?: "¿Qué hay en la pantalla?"), informative = true)
    }

    /**
     * «Mostrame la PC»: si el teléfono tiene DualScreen y en la PC ya está corriendo, se abre sólo
     * DualScreen del teléfono, conectado a esa PC por su nombre de Windows (en la PC no se abre nada).
     * Si no, la pantalla en vivo de Lucy.
     */
    private suspend fun showPc(): ExecutionResult {
        val v = viewer ?: return ExecutionResult(false, "Eso todavía no lo hago.", ErrorKind.EXECUTION_FAILED)
        if (!connected()) return ExecutionResult(false, "No encuentro la computadora.", ErrorKind.NETWORK, informative = true)
        if (link.catalog.value.isNotEmpty() && link.catalog.value.none { it.name == "SCREEN_FRAME" }) {
            return ExecutionResult(false, "Para eso actualizá Lucy Remota en la computadora.", ErrorKind.EXECUTION_FAILED, informative = true)
        }
        val phoneHas = v.hasDualScreen()
        if (phoneHas) {
            val st = ask("SCREEN_SHARE_START")
            val r = st.result
            val pcRuns = st.status == CommandStatus.SUCCESS && r?.optBoolean("dualscreen") == true
            v.note("DualScreen: teléfono sí, PC ${if (pcRuns) "corriendo" else "no está corriendo"} (${r?.optString("name").orEmpty()})")
            if (pcRuns) {
                when (v.openDualScreen(r!!.optString("name"), r.optString("alias").ifBlank { null })) {
                    ScreenViewer.Opened.OPENED -> return ExecutionResult(true, "Ahí tenés la pantalla de la compu en DualScreen.", informative = true)
                    ScreenViewer.Opened.NEEDS_TAP -> return ExecutionResult(true, "El teléfono no me deja abrirlo solo: tocá el aviso para ver la pantalla.", informative = true)
                    ScreenViewer.Opened.UNAVAILABLE -> Unit
                }
            }
        } else v.note("DualScreen no está en el teléfono: uso la pantalla de Lucy")
        return when (v.openBuiltIn()) {
            ScreenViewer.Opened.OPENED -> ExecutionResult(true, "Ahí tenés la pantalla de la compu. Tocá para hacer clic.", informative = true)
            else -> ExecutionResult(true, "El teléfono no me deja abrirla sola: tocá el aviso para ver la pantalla de la compu.", informative = true)
        }
    }

    /** «Pasá la música a la compu»: lo que suena en el teléfono sigue en la PC. */
    private suspend fun handoffToPc(): ExecutionResult {
        if (!connected()) return ExecutionResult(false, "No encuentro la computadora.", ErrorKind.NETWORK, informative = true)
        val now = phoneNowPlaying()
        val query = listOfNotNull(now?.title, now?.artist).filter { it.isNotBlank() }.joinToString(" ")
        if (now == null || query.isBlank()) return execute(CommandIntent.PlayMusic())
        local.execute(CommandIntent.Pause)
        val r = send(Remote("MEDIA_PLAY", JSONObject().apply {
            put("query", query.take(120))
            prefs?.get(MusicServices.KEY)?.let { put("app", it) }
        }), confirmed = false)
        return if (r.success) ExecutionResult(true, "Listo, sigue en la computadora.") else r
    }

    /** «Pasá la música al celu»: lo que suena en la PC sigue en el teléfono. */
    private suspend fun handoffToPhone(): ExecutionResult {
        if (!connected()) return ExecutionResult(false, "No encuentro la computadora.", ErrorKind.NETWORK, informative = true)
        val st = ask("MEDIA_NOW_PLAYING")
        val title = st.result?.optString("title").orEmpty()
        val artist = st.result?.optString("artist").orEmpty()
        val query = listOf(title, artist).filter { it.isNotBlank() }.joinToString(" ")
        if (query.isBlank()) return ExecutionResult(false, "No está sonando nada en la computadora.", ErrorKind.EXECUTION_FAILED, informative = true)
        link.send("MEDIA_PAUSE", returnWhenReceived = true)
        val r = local.execute(CommandIntent.PlayMusic(query = query))
        return if (r.success) ExecutionResult(true, "Listo, sigue en el teléfono.") else r
    }

    private suspend fun send(remote: Remote, confirmed: Boolean): ExecutionResult {
        // La PC dice qué sabe hacer al conectarse: si no está en su catálogo, se avisa sin mandar.
        val catalog = link.catalog.value
        if (catalog.isNotEmpty() && catalog.none { it.name == remote.intent }) {
            return ExecutionResult(false, "Esa computadora todavía no sabe hacer eso: actualizá Lucy Remota en la PC.", ErrorKind.EXECUTION_FAILED)
        }
        val heard = lastHeard()
        var orderId = ""
        // Las órdenes comunes contestan «Okey» apenas la PC la recibe (no se espera a que termine);
        // las que piden un dato o confirmación esperan la respuesta.
        val sensitive = link.catalog.value.firstOrNull { it.name == remote.intent }?.risk == "sensitive"
        // «Abrí …» espera la respuesta: si no lo encuentra, la PC sugiere parecidos y se pregunta cuál.
        val instant = !confirmed && !sensitive && remote.intent !in INFO_INTENTS && remote.intent != "OPEN_APPLICATION"
        val final = link.send(remote.intent, remote.params, confirmed = confirmed, returnWhenReceived = instant) { st ->
            orderId = st.commandId
            orders.upsert(SentOrder(st.commandId, System.currentTimeMillis(), heard, remote.intent, st.status, st.message))
        }
        if (orderId.isEmpty() || orderId != final.commandId) {
            orders.upsert(SentOrder(final.commandId, System.currentTimeMillis(), heard, remote.intent, final.status, final.message))
        }
        val sug = final.result?.optJSONArray("suggestions")
        if (final.status == CommandStatus.ERROR && remote.intent == "OPEN_APPLICATION" && sug != null && sug.length() > 0) {
            val options = (0 until sug.length()).map { sug.getJSONObject(it).let { o -> o.optString("name") to o.optString("id") } }
            return ExecutionResult(true, "", followUp = com.lucyremota.nucleo.execution.FollowUp(final.message) { answer -> chooseProgram(answer, options, retry = true) })
        }
        // Lo que pide información (qué suena, la hora de la PC…) se dice; lo demás, sólo «Okey».
        val asks = remote.intent in INFO_INTENTS
        return when (final.status) {
            CommandStatus.RECEIVED, CommandStatus.PROCESSING -> ExecutionResult(true, "Okey.")
            CommandStatus.SUCCESS -> ExecutionResult(true, if (asks) final.message.ifBlank { "Okey." } else "Okey.", informative = asks)
            CommandStatus.NEEDS_CONFIRMATION -> ExecutionResult(
                true, "",
                confirmation = Confirmation(final.message.ifBlank { "¿Lo hago?" }, "Listo, no hago nada.") { send(remote, confirmed = true) },
            )
            CommandStatus.NOT_CONNECTED -> ExecutionResult(false, "No encuentro la computadora.", ErrorKind.NETWORK, informative = true)
            // La PC ya la recibió (se reintenta hasta que llega): la está haciendo.
            CommandStatus.NO_ANSWER -> ExecutionResult(true, "Okey.")
            CommandStatus.EXPIRED -> ExecutionResult(false, "La orden llegó tarde a la computadora y no la hice.", ErrorKind.NETWORK, informative = true)
            else -> ExecutionResult(false, final.message.ifBlank { "La computadora no pudo hacerlo." }, ErrorKind.EXECUTION_FAILED, informative = true)
        }
    }

    companion object {
        /** Habilidades del teléfono que sólo informan (Lucy no hace acciones en el teléfono). */
        val PHONE_INFO_SKILLS = setOf("calculadora", "listas", "gustos", "clima", "google", "traductor", "notificaciones", "resumen", "diagnostico", "camara")
        const val ONLY_PC = "Eso no lo hago en el teléfono: yo hago las cosas en la computadora."
        /** Órdenes que piden un dato: su respuesta se dice entera. */
        /** Parámetros numéricos de las órdenes de la PC. */
        private val NUMERIC = setOf("minutes", "level", "delta")
        private val INFO_INTENTS = setOf("MEDIA_NOW_PLAYING", "GET_TIME", "GET_SYSTEM_INFO", "GET_VOLUME", "LIST_APPLICATIONS")

        /** Para el historial: «Volumen al 70 %» en vez de SET_VOLUME. */
        fun describe(intent: CommandIntent) = intent.label()
    }
}
