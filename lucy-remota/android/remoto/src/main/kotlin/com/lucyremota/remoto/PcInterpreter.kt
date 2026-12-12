package com.lucyremota.remoto

import com.lucyremota.nucleo.interpreter.CommandInterpreter
import com.lucyremota.nucleo.interpreter.SpokenForms
import com.lucyremota.nucleo.interpreter.TextNormalizer
import com.lucyremota.nucleo.model.CommandIntent
import com.lucyremota.nucleo.model.InterpretationResult

/**
 * Frases propias de la computadora («sacá una captura», «minimizá todo», «abrí descargas»,
 * «apagá la compu») → intención de Windows. Lo demás («poné música», «subí el volumen», «abrí
 * Chrome», charla) lo entiende el intérprete de Sara ([fallback]).
 *
 * Devuelve `CommandIntent.Skill("pc", INTENCION, parámetros)`: el ejecutor lo manda tal cual.
 */
class PcInterpreter(private val fallback: CommandInterpreter) : CommandInterpreter {

    override suspend fun interpret(text: String): InterpretationResult {
        val spoken = SpokenForms.rewrite(text)
        val n = TextNormalizer.normalize(spoken)
        parse(n, spoken)?.let { (intent, params) ->
            return InterpretationResult(CommandIntent.Skill(PC, intent, params), 0.9f, n, "pc")
        }
        // «Poné música y después bloqueá la computadora»: cada parte por separado, así la de la PC
        // va a la PC (si no, «bloqueá…» terminaba bloqueando el teléfono).
        compound(spoken)?.let { return InterpretationResult(it, 0.85f, n, "pc-sequence") }
        return fallback.interpret(text)
    }

    private suspend fun compound(spoken: String): CommandIntent? {
        val body = spoken.replace(Regex("^\\s*(?:(?:ey|hey|oye)\\s*,?\\s+)?(?:${com.lucyremota.nucleo.model.AssistantIdentity.NAMES})\\s*[,.]?\\s+", RegexOption.IGNORE_CASE), "")
        val parts = body.split(CONNECTOR).map { it.trim(' ', ',', '.') }.filter { it.isNotBlank() }
        if (parts.size < 2) return null
        val pcParts = parts.map { parse(TextNormalizer.normalize(it), it) }
        if (pcParts.all { it == null }) return null
        val steps = parts.mapIndexed { i, part ->
            pcParts[i]?.let { (intent, params) -> CommandIntent.Skill(PC, intent, params) } ?: fallback.interpret(part).intent
        }
        if (steps.any { it is CommandIntent.Unknown || it is CommandIntent.Chat || it is CommandIntent.Plan }) return null
        return CommandIntent.Sequence(steps)
    }

    companion object {
        const val PC = "pc"
        private val CONNECTOR = Regex(
            "\\s*(?:,\\s*)?\\b(?:y\\s+(?:despues|después|luego|tambien|también|ademas|además)|y|despues|después|luego|ademas|además)\\b\\s*,?\\s*|\\s*[,;]\\s+",
            RegexOption.IGNORE_CASE,
        )
        private val COMPUTER = "(?:la |el |mi )?(?:compu|computadora|pc|equipo|notebook|laptop|maquina|ordenador)"
        private const val PC_WORD = "(?:la |el |mi )?(?:compu|computadora|pc|equipo|notebook|laptop|maquina|ordenador)"
        private val SHOW_PC_PHRASE = Regex(
            "^(?:(?:ey |hey )?lucy,? )?(?:(?:me )?(?:podes|podrias|puedes) )?(?:mostrarme|ensenarme|dejarme ver|mostrame|mostra|muestrame|mostrar|ensename|dejame ver|quiero ver|ver|abri|abrime|abrir|conectame a|conectate a|controla|controlar|quiero controlar|maneja|manejar|quiero manejar|toma el control de|tomar el control de)" +
                " (?:(?:la |mi )?(?:pantalla|monitor)(?: (?:de|del) $PC_WORD)?|$PC_WORD)" +
                "(?: (?:en|desde|por) (?:el |mi )?(?:celu|celular|telefono))?$",
        )

        private val PAGES = linkedMapOf(
            "bluetooth" to "bluetooth", "wifi" to "wifi", "wi fi" to "wifi", "red" to "network", "internet" to "network",
            "sonido" to "sound", "audio" to "sound", "pantalla" to "display", "monitor" to "display", "notificaciones" to "notifications",
            "impresoras" to "printers", "impresora" to "printers", "bateria" to "battery", "actualizaciones" to "updates",
            "windows update" to "updates", "aplicaciones" to "apps", "programas" to "apps", "personalizacion" to "personalization",
            "fondo de pantalla" to "personalization",
        )
        private val FOLDERS = linkedMapOf(
            "descargas" to "downloads", "documentos" to "documents", "imagenes" to "pictures", "fotos" to "pictures",
            "musica" to "music", "videos" to "videos", "escritorio" to "desktop", "papelera" to "recycle_bin",
        )

        /** (intención, parámetros) o null si no es una frase propia de la PC. */
        fun parse(n: String, original: String): Pair<String, Map<String, String>>? {
            val p = " $n "
            fun has(vararg w: String) = w.any { p.contains(" $it ") }
            fun re(r: String) = Regex(r).containsMatchIn(n)

            // La pantalla al teléfono: «mandame la pantalla», «¿qué hay en mi pantalla?», «leeme el error de la compu».
            val toPhone = has("al celu", "al celular", "al telefono", "a mi celu", "a mi telefono", "aca", "por aca")
            if ((re("^(mandame|pasame|enviame|manda|pasa|envia)\\b") && has("pantalla", "captura", "pantallazo", "screenshot")) ||
                (has("captura", "pantallazo", "screenshot") && toPhone)
            ) return "GET_SCREEN" to mapOf(SAVE to "si")
            // Ver y manejar la PC desde el teléfono: «mostrame la PC», «mostrame la pantalla», «quiero controlar la compu».
            // Tiene que ser la frase entera («abrí Chrome en la compu» no es esto).
            if (n.trim().matches(SHOW_PC_PHRASE)) return SHOW_PC to emptyMap()
            if (has("pantalla", "monitor") && !re("^(apaga|apagame|apagar|prende|bloquea)\\b") &&
                (re("^(que|qué|leeme|lee|leer|mira|mirame|fijate|describi|describime|decime|contame|explicame|ayudame)\\b") || has("que hay", "que dice", "que estoy viendo", "que se ve", "que tengo"))
            ) return "GET_SCREEN" to mapOf(QUESTION to original.trim())
            if (re(COMPUTER) && (has("que estoy viendo", "que hay abierto", "que tengo abierto", "que se ve") || re("^(mira|fijate|leeme)\\b.*(error|mensaje)"))) {
                return "GET_SCREEN" to mapOf(QUESTION to original.trim())
            }

            // Pasar la música entre la PC y el teléfono.
            if (re("^(pasa|pasame|pasala|mueve|move|segui|seguila|continua|lleva|llevate)\\b") && has("musica", "cancion", "tema", "esto", "lo que suena", "pasala", "seguila", "llevala")) {
                if (re(COMPUTER) && !toPhone) return HANDOFF_TO_PC to emptyMap()
                if (toPhone || has("el celu", "el telefono", "en el celu", "en el telefono")) return HANDOFF_TO_PHONE to emptyMap()
            }

            // Capturas, ventanas y pantalla.
            if (has("captura", "capturas", "screenshot", "pantallazo", "captura de pantalla")) return "TAKE_SCREENSHOT" to emptyMap()
            if (re("^(minimiza|minimizame|minimizar|minimizalas|minimizalo)\\b") || has("mostra el escritorio", "mostrame el escritorio", "anda al escritorio", "ir al escritorio", "ver el escritorio")) {
                return "MINIMIZE_WINDOWS" to emptyMap()
            }
            if (re("^(restaura|restaurar|restaurame)\\b") || has("volve a mostrar las ventanas", "mostrame las ventanas", "mostra las ventanas", "abri las ventanas")) {
                return "RESTORE_WINDOWS" to emptyMap()
            }
            if (re("^(apaga|apagame|apagar)\\s+(la |el )?(pantalla|monitor|pantallas)\\b")) return "SCREEN_OFF" to emptyMap()
            if (re("^(bloquea|bloqueame|bloquear|bloqueate)\\b") && (re(COMPUTER) || has("sesion", "pantalla", "windows") || n.matches(Regex("^(bloquea|bloqueate|bloquear)$")))) {
                return "LOCK_SESSION" to emptyMap()
            }

            // Energía (piden confirmación en el teléfono).
            if (re("^(cancela|cancelame|cancelar|frena|para)\\s+(el |la )?(apagado|reinicio|apagada)") || has("no apagues", "no la apagues", "no reinicies")) {
                return "CANCEL_SHUTDOWN" to emptyMap()
            }
            if (re("^(apaga|apagame|apagar)\\s+$COMPUTER")) return "SHUTDOWN" to delay(n)
            if (re("^(reinicia|reiniciame|reiniciar)\\s+$COMPUTER") || re("^(reinicia|reiniciar)$")) return "RESTART" to delay(n)
            if (re("^en .+ (apaga|apagame) $COMPUTER$")) return "SHUTDOWN" to delay(n)
            if (re("^(suspende|suspendeme|suspender)\\s+$COMPUTER") || re("^(pone|poner)\\s+a dormir\\s+$COMPUTER") || has("modo suspension")) return "SLEEP" to emptyMap()

            // Configuración y carpetas.
            val opener = re("^(abri|abrime|abrir|mostrame|mostra|anda a|ir a|entra a|entrar a|llevame a)\\b")
            if (opener || has("abri")) {
                if (has("administrador de tareas", "task manager")) return page("task_manager")
                if (has("panel de control")) return page("control_panel")
                if (has("este equipo", "mi pc", "mi equipo")) return page("this_pc")
                if (has("explorador", "explorador de archivos", "mis archivos", "archivos")) return page("explorer")
                if (has("configuracion", "ajustes", "configuraciones")) {
                    PAGES.entries.firstOrNull { has(it.key) }?.let { return page(it.value) }
                    return page("settings")
                }
                // «Abrí descargas» se entiende solo; «abrí música» podría ser poner música: ahí hace falta «carpeta».
                FOLDERS.entries.firstOrNull { has(it.key) && (has("carpeta") || (it.key in setOf("descargas", "documentos", "papelera", "escritorio") && n.split(' ').size <= 4)) }
                    ?.let { return page(it.value) }
            }

            // Información de la computadora.
            if (has("que hora es", "que hora son", "me decis la hora", "decime la hora", "dime la hora", "hora es")) return "GET_TIME" to emptyMap()
            if (re(COMPUTER) && has("bateria", "carga", "espacio", "disco", "memoria", "estado", "como esta", "como anda")) return "GET_SYSTEM_INFO" to emptyMap()

            // Buscar en Google (sólo si se pide la web; «buscá Despacito» es música).
            Regex("^(?:busca|buscame|buscar|googlea|googleame)\\s+(?:en (?:google|internet|la web)\\s+)?(.+?)(?:\\s+en (?:google|internet|la web))?$").find(n)?.let { m ->
                if (has("google", "internet", "web") || n.startsWith("googlea")) return "WEB_SEARCH" to mapOf("query" to originalTail(original, m.groupValues[1]))
            }

            // Cerrar o mostrar un programa.
            Regex("^(?:cerra|cerrame|cierra|cerrar|cerrale)\\s+(?:el |la |los |las )?(?:programa |aplicacion |app |ventana (?:de )?)?(.+)$").find(n)?.let { m ->
                val name = m.groupValues[1]
                if (name !in setOf("todo", "todas", "las apps", "apps", "aplicaciones", "todas las apps", "todos", "las aplicaciones", "sesion")) {
                    return "CLOSE_APPLICATION" to mapOf("name" to originalTail(original, name))
                }
            }
            Regex("^(?:cambia a|cambiate a|pasa a|anda a|volve a|traeme|trae)\\s+(?:el |la )?(.+)$").find(n)?.let { m ->
                return "FOCUS_APPLICATION" to mapOf("name" to originalTail(original, m.groupValues[1]))
            }
            return null
        }

        private fun page(id: String) = "OPEN_SYSTEM_PAGE" to mapOf("page" to id)

        /** Parámetros que se usan en el teléfono (no viajan a la PC). */
        const val QUESTION = "pregunta"
        const val SAVE = "guardar"
        /** Órdenes que arma el teléfono con varias de la PC. */
        const val HANDOFF_TO_PC = "HANDOFF_TO_PC"
        const val HANDOFF_TO_PHONE = "HANDOFF_TO_PHONE"
        /** «Mostrame la PC»: ver y manejar la pantalla desde el teléfono (DualScreen o dentro de Lucy). */
        const val SHOW_PC = "SHOW_PC"

        /** «… en 20 minutos», «en media hora», «en una hora»: minutos de espera (sin tiempo, la PC usa 30 s). */
        private fun delay(n: String): Map<String, String> {
            val tail = Regex("\\ben (.+)$").findAll(n).lastOrNull()?.groupValues?.get(1) ?: Regex("^en (.+?) (apaga|apagame)").find(n)?.groupValues?.get(1) ?: return emptyMap()
            val seconds = if (Regex("\\bmedia hora\\b").containsMatchIn(tail)) 1800L else com.lucyremota.nucleo.skills.TimeParser.duration(tail) ?: return emptyMap()
            if (seconds < 60) return emptyMap()
            return mapOf("minutes" to ((seconds + 59) / 60).coerceAtMost(1440).toString())
        }

        /** El final del texto original (con mayúsculas y tildes) que corresponde a [normalizedTail]. */
        private fun originalTail(text: String, normalizedTail: String): String {
            val words = normalizedTail.split(' ').size
            return text.trim().trimEnd('.', '?', '!').split(Regex("\\s+")).takeLast(words).joinToString(" ").ifBlank { normalizedTail }
        }
    }
}
