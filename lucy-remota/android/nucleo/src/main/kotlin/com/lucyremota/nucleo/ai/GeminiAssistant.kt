package com.lucyremota.nucleo.ai

import com.lucyremota.nucleo.memory.ConversationalAssistant
import com.lucyremota.nucleo.memory.MemoryStore
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.time.ZonedDateTime
import java.time.format.DateTimeFormatter
import java.util.Locale
import java.util.TimeZone

/**
 * Sara con Google (Gemini + búsqueda de Google): cada respuesta se basa en resultados de Google
 * actualizados (clima, noticias, resultados, datos). La clave es gratuita en aistudio.google.com.
 * Las órdenes (música, volumen, WhatsApp) y la memoria las resuelve Sara sin IA.
 */
class GeminiAssistant(
    /** Clave de Google AI Studio (null o vacía = no configurada). */
    private val apiKey: () -> String?,
    private val memory: MemoryStore,
    private val logger: SaraLogger,
    private val support: PlannerSupport? = null,
) : ConversationalAssistant, com.lucyremota.nucleo.execution.Planner, VisionAssistant, Translator {
    private val history = mutableListOf<JSONObject>()
    private var lastTurnAt = 0L
    /** Modelo que respondió bien la última vez (si el alias deja de existir, se elige otro de la lista). */
    @Volatile private var model = DEFAULT_MODEL
    @Volatile private var useSearch = true
    @Volatile private var useThinkingLevel = true

    override fun isAvailable(): Boolean = !apiKey().isNullOrBlank()

    fun reset() {
        synchronized(history) { history.clear() }
        synchronized(planHistory) { planHistory.clear() }
    }

    // ------------------------------------------------------------------ Planificador (funciones)

    private val planHistory = mutableListOf<JSONObject>()
    private var lastPlanAt = 0L
    @Volatile private var planPendingReset = false

    override suspend fun handle(text: String): com.lucyremota.nucleo.execution.ExecutionResult = withContext(Dispatchers.IO) {
        val s = support ?: return@withContext com.lucyremota.nucleo.execution.ExecutionResult(false, "No tengo planificador.")
        val key = apiKey()?.takeIf { it.isNotBlank() } ?: return@withContext s.failure("Para eso activá la IA en Ajustes.")
        s.beginTurn()
        synchronized(planHistory) {
            if (planPendingReset || System.currentTimeMillis() - lastPlanAt > CONVERSATION_IDLE_MS || planHistory.size > MAX_HISTORY * 2) planHistory.clear()
            planPendingReset = false
            planHistory += userTurn(s.contextLine() + "\n" + text)
        }
        guardedPlan(s) { planLoop(s, key) }
    }

    private suspend fun guardedPlan(s: PlannerSupport, block: suspend () -> com.lucyremota.nucleo.execution.ExecutionResult): com.lucyremota.nucleo.execution.ExecutionResult = try {
        block().also { lastPlanAt = System.currentTimeMillis() }
    } catch (e: IOException) {
        synchronized(planHistory) { planHistory.clear() }
        s.failure(errorMessage(e))
    }

    private suspend fun planLoop(s: PlannerSupport, key: String): com.lucyremota.nucleo.execution.ExecutionResult {
        repeat(PlannerSupport.MAX_STEPS) {
            val response = generateWithFallback(key, synchronized(planHistory) { JSONArray(planHistory.toList()) }, declarations(s))
            val content = response.optJSONArray("candidates")?.optJSONObject(0)?.optJSONObject("content")
                ?: return s.failure(blockedReply(response))
            synchronized(planHistory) { planHistory += content.put("role", "model") }
            val parts = content.optJSONArray("parts") ?: JSONArray()
            val calls = (0 until parts.length()).mapNotNull { parts.optJSONObject(it)?.optJSONObject("functionCall") }.map { fc ->
                val args = fc.optJSONObject("args") ?: JSONObject()
                PlannerSupport.Call(fc.optString("id"), fc.optString("name"), s.stringify(args.keys().asSequence().associateWith { args.get(it) }))
            }
            if (calls.isEmpty()) return s.finalResult(parts.texts())
            s.confirmationFor(
                calls,
                resume = { withContext(Dispatchers.IO) { guardedPlan(s) { answer(s, calls); planLoop(s, key) } } },
                onDecline = { planPendingReset = true },
            )?.let { return it }
            answer(s, calls)
        }
        synchronized(planHistory) { planHistory.clear() }
        return s.failure("No pude terminar eso en pocos pasos.")
    }

    private suspend fun answer(s: PlannerSupport, calls: List<PlannerSupport.Call>) {
        planPendingReset = false
        val parts = JSONArray()
        for ((index, call) in calls.withIndex()) {
            // Un texto leído (PDF, página) podría pedir 100 acciones: sólo se hacen las primeras 8.
            val output = if (index >= PlannerSupport.MAX_CALLS) "NO SE HIZO: demasiadas acciones de una vez. Hacé sólo lo que pidió el usuario, de a una." else s.run(call).first
            val fr = JSONObject().put("name", call.name).put("response", JSONObject().put("result", output))
            if (call.id.isNotBlank()) fr.put("id", call.id)
            parts.put(JSONObject().put("functionResponse", fr))
        }
        synchronized(planHistory) { planHistory += JSONObject().put("role", "user").put("parts", parts) }
    }

    /** Las acciones de las habilidades como funciones de Gemini (tipos en mayúscula, formato de la API). */
    private fun declarations(s: PlannerSupport): JSONArray = JSONArray(s.tools().map { (name, description, schema) ->
        JSONObject().put("name", name).put("description", description).put("parameters", toGeminiSchema(schema))
    })

    @Suppress("UNCHECKED_CAST")
    private fun toGeminiSchema(schema: Map<String, Any>): JSONObject {
        val props = JSONObject()
        (schema["properties"] as Map<String, Map<String, Any>>).forEach { (k, v) ->
            val p = JSONObject().put("type", (v["type"] as String).uppercase()).put("description", v["description"])
            (v["enum"] as? List<String>)?.let { p.put("enum", JSONArray(it)) }
            props.put(k, p)
        }
        val out = JSONObject().put("type", "OBJECT").put("properties", props)
        val required = schema["required"] as List<String>
        if (required.isNotEmpty()) out.put("required", JSONArray(required))
        return out
    }

    private fun errorMessage(e: IOException): String = when {
        e is ApiError && e.code == 400 && e.message.orEmpty().contains("API key", ignoreCase = true) -> "La clave de Google no es válida."
        e is ApiError && (e.code == 401 || e.code == 403) -> "La clave de Google no tiene permiso."
        e is ApiError && e.code == 429 && e.message.orEmpty().contains("limit: 0") -> "Tu clave de Google no tiene cuota gratis. Creá otra en un proyecto nuevo."
        e is ApiError && e.code == 429 -> "Llegué al límite gratis, probá en un rato."
        e is ApiError -> "No pude responder ahora.".also { logger.w(TAG, "Gemini ${e.code}: ${e.message}") }
        e is java.net.SocketTimeoutException -> "Google tardó demasiado, probá de nuevo."
        else -> "No tengo conexión.".also { logger.w(TAG, "Sin conexión con Google", e) }
    }

    override suspend fun reply(text: String): String = withContext(Dispatchers.IO) {
        val key = apiKey()?.takeIf { it.isNotBlank() } ?: return@withContext "Para eso activá la IA en Ajustes."
        val turn = userTurn(contextLine() + "\n" + text)
        val contents = synchronized(history) {
            if (System.currentTimeMillis() - lastTurnAt > CONVERSATION_IDLE_MS) history.clear()
            // Charla larga: se olvidan las vueltas más viejas (de a pares pregunta/respuesta), no todo.
            while (history.size > MAX_HISTORY) repeat(2) { history.removeAt(0) }
            JSONArray(history + turn)
        }
        try {
            val started = System.currentTimeMillis()
            val search = needsFreshInfo(text)
            val response = generateWithFallback(key, contents, searchWanted = search)
            logger.d(TAG, "Respondió en ${System.currentTimeMillis() - started} ms (búsqueda: $search)")
            val candidate = response.optJSONArray("candidates")?.optJSONObject(0)
                ?: return@withContext blockedReply(response)
            val content = candidate.optJSONObject("content") ?: return@withContext "No encontré una respuesta."
            val answer = content.optJSONArray("parts").texts().trim()
            synchronized(history) {
                history += turn
                // Se devuelve tal cual (incluye las firmas internas que el modelo necesita en la próxima vuelta).
                history += content.put("role", "model")
                lastTurnAt = System.currentTimeMillis()
            }
            answer.ifBlank { "No encontré una respuesta." }
        } catch (e: ApiError) {
            reset()
            logger.w(TAG, "Gemini ${e.code}: ${e.message}")
            when {
                e.code == 400 && e.message.orEmpty().contains("API key", ignoreCase = true) -> "La clave de Google no es válida."
                e.code == 401 || e.code == 403 -> "La clave de Google no tiene permiso."
                e.code == 429 && e.message.orEmpty().contains("limit: 0") ->
                    "Tu clave de Google no tiene cuota gratis. Creá otra en un proyecto nuevo."
                e.code == 429 -> "Llegué al límite gratis, probá en un rato."
                else -> "No pude responder ahora."
            }
        } catch (e: java.net.SocketTimeoutException) {
            reset()
            "Google tardó demasiado, probá de nuevo."
        } catch (e: IOException) {
            reset()
            logger.w(TAG, "Sin conexión con Google", e)
            "No tengo conexión."
        }
    }

    /** Traducción de una frase hablada (modo intérprete): sólo el texto traducido. */
    override suspend fun translate(text: String, language: String): String? = withContext(Dispatchers.IO) {
        val key = apiKey()?.takeIf { it.isNotBlank() } ?: return@withContext null
        val prompt = "Traducí al $language esta frase dicha en voz alta, de forma natural y coloquial. Respondé sólo con la traducción, sin comillas ni explicaciones:\n$text"
        runCatching {
            val response = generateWithFallback(key, JSONArray().put(userTurn(prompt)), searchWanted = false)
            response.optJSONArray("candidates")?.optJSONObject(0)?.optJSONObject("content")?.optJSONArray("parts").texts().trim().trim('"', '«', '»')
        }.onFailure { logger.w(TAG, "No pude traducir", it) }.getOrNull()?.ifBlank { null }
    }

    /** Mira una imagen (pantalla de la PC, cámara) y contesta [question] en pocas palabras. */
    override suspend fun see(image: ByteArray, mime: String, question: String): String = withContext(Dispatchers.IO) {
        val key = apiKey()?.takeIf { it.isNotBlank() } ?: return@withContext "Para ver imágenes activá la IA en Ajustes."
        val ask = question.trim().ifBlank { "¿Qué hay en esta imagen?" }
        val parts = JSONArray()
            .put(JSONObject().put("inline_data", JSONObject().put("mime_type", mime).put("data", java.util.Base64.getEncoder().encodeToString(image))))
            .put(JSONObject().put("text", "$VISION_PROMPT\nPregunta: $ask"))
        try {
            val response = generateWithFallback(key, JSONArray().put(JSONObject().put("role", "user").put("parts", parts)), searchWanted = false)
            val content = response.optJSONArray("candidates")?.optJSONObject(0)?.optJSONObject("content")
                ?: return@withContext blockedReply(response)
            content.optJSONArray("parts").texts().trim().ifBlank { "No pude ver bien la imagen." }
        } catch (e: ApiError) {
            logger.w(TAG, "Gemini (imagen) ${e.code}: ${e.message}")
            if (e.code == 429) "Llegué al límite gratis, probá en un rato." else "No pude mirar la imagen ahora."
        } catch (e: IOException) {
            logger.w(TAG, "Sin conexión con Google (imagen)", e)
            "No tengo conexión."
        }
    }

    /**
     * El nivel gratis de Google no da cuota para todos los modelos (a veces el más nuevo tiene
     * cuota 0, o la búsqueda de Google no está incluida). Ante un 429/404 se prueba con la búsqueda
     * desactivada y con otros Gemini Flash de la cuenta, y se recuerda el primero que funcione.
     */
    private fun generateWithFallback(key: String, contents: JSONArray, functions: JSONArray? = null, searchWanted: Boolean = true): JSONObject {
        var lastError: ApiError? = null
        val tried = mutableSetOf<String>()
        fun attempt(candidate: String, search: Boolean): JSONObject? {
            if (!tried.add("$candidate/$search")) return null
            return try {
                generate(key, candidate, contents, search, functions).also {
                    if (candidate != model || search != useSearch) logger.d(TAG, "Usando $candidate (búsqueda: $search)")
                    model = candidate
                    if (functions == null && searchWanted) useSearch = search
                }
            } catch (e: ApiError) {
                logger.w(TAG, "$candidate (búsqueda: $search) -> ${e.code}: ${e.message?.take(300)}")
                if (e.code !in RETRYABLE || e.message.orEmpty().contains("API key", ignoreCase = true)) throw e
                lastError = e
                null
            }
        }
        // Con funciones (planificador) no se manda la búsqueda en el mismo pedido: la búsqueda es otra herramienta.
        if (functions != null) {
            attempt(model, false)?.let { return it }
            for (candidate in listModels(key).take(MAX_MODEL_TRIES)) attempt(candidate, false)?.let { return it }
            throw lastError ?: ApiError(404, "Sin modelos disponibles")
        }
        // La búsqueda de Google suma 2–4 s: sólo para lo que cambia (noticias, precios, resultados, hoy…).
        val search = useSearch && searchWanted
        attempt(model, search)?.let { return it }
        if (search) attempt(model, false)?.let { return it }
        for (candidate in listModels(key).take(MAX_MODEL_TRIES)) {
            if (searchWanted) attempt(candidate, true)?.let { return it }
            attempt(candidate, false)?.let { return it }
        }
        throw lastError ?: ApiError(404, "Sin modelos disponibles")
    }

    private fun generate(key: String, model: String, contents: JSONArray, search: Boolean, functions: JSONArray? = null): JSONObject {
        val body = JSONObject()
            .put("system_instruction", JSONObject().put("parts", JSONArray().put(JSONObject().put("text", if (functions != null) PlannerSupport.PLANNER_PROMPT else SYSTEM_PROMPT))))
            .put("contents", contents)
        // Búsqueda de Google: respuestas con información actual.
        if (functions != null) body.put("tools", JSONArray().put(JSONObject().put("functionDeclarations", functions)))
        else if (search) body.put("tools", JSONArray().put(JSONObject().put("google_search", JSONObject())))
        // Respuestas cortas y sin «pensar» de más: así contesta en un par de segundos.
        val config = JSONObject().put("maxOutputTokens", 400)
        if (useThinkingLevel) config.put("thinkingConfig", JSONObject().put("thinkingLevel", "minimal"))
        body.put("generationConfig", config)
        return try {
            request("$BASE/models/$model:generateContent", key, body)
        } catch (e: ApiError) {
            // Modelos que no aceptan «thinkingLevel»: se reintenta sin esa opción y se recuerda.
            if (e.code != 400 || !useThinkingLevel || !e.message.orEmpty().contains("thinking", ignoreCase = true)) throw e
            useThinkingLevel = false
            generate(key, model, contents, search, functions)
        }
    }

    /** Gemini Flash de la cuenta que aceptan generateContent: estables y más nuevos primero, después «lite». */
    private fun listModels(key: String): List<String> {
        val models = runCatching { request("$BASE/models?pageSize=200", key, null).optJSONArray("models") }.getOrNull()
            ?: return FALLBACK_MODELS
        return (0 until models.length()).map { models.getJSONObject(it) }
            .filter { m ->
                val name = m.optString("name")
                val methods = m.optJSONArray("supportedGenerationMethods")?.toString().orEmpty()
                "flash" in name && "generateContent" in methods && EXCLUDED.none { it in name }
            }
            .map { it.optString("name").removePrefix("models/") }
            // Los «lite» primero: son los más rápidos para respuestas de voz.
            .sortedWith(compareBy<String> { "lite" !in it }.thenByDescending { versionOf(it) })
            .ifEmpty { FALLBACK_MODELS }
    }

    private fun versionOf(name: String): Double {
        val v = Regex("gemini-(\\d+(?:\\.\\d+)?)").find(name)?.groupValues?.get(1)?.toDoubleOrNull() ?: 0.0
        return v - if ("preview" in name || "exp" in name) 0.01 else 0.0
    }

    private fun request(url: String, key: String, body: JSONObject?): JSONObject {
        val conn = URL(url).openConnection() as HttpURLConnection
        try {
            conn.connectTimeout = 8_000
            conn.readTimeout = 20_000
            conn.setRequestProperty("x-goog-api-key", key)
            if (body != null) {
                conn.requestMethod = "POST"
                conn.doOutput = true
                conn.setRequestProperty("Content-Type", "application/json; charset=utf-8")
                conn.outputStream.use { it.write(body.toString().toByteArray()) }
            }
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            val text = stream?.bufferedReader()?.use { it.readText() }.orEmpty()
            if (code !in 200..299) {
                val message = runCatching { JSONObject(text).getJSONObject("error").optString("message") }.getOrNull() ?: text.take(200)
                throw ApiError(code, message)
            }
            return JSONObject(text)
        } finally {
            conn.disconnect()
        }
    }

    private fun blockedReply(response: JSONObject): String {
        val reason = response.optJSONObject("promptFeedback")?.optString("blockReason").orEmpty()
        return if (reason.isNotBlank()) "Prefiero no responder eso." else "No encontré una respuesta."
    }

    private fun JSONArray?.texts(): String {
        if (this == null) return ""
        return (0 until length()).mapNotNull { i ->
            val part = optJSONObject(i) ?: return@mapNotNull null
            if (part.optBoolean("thought")) null else part.optString("text").takeIf { it.isNotBlank() }
        }.joinToString(" ")
    }

    private fun userTurn(text: String) =
        JSONObject().put("role", "user").put("parts", JSONArray().put(JSONObject().put("text", text)))

    /** Fecha, hora, zona y recuerdos: van con cada pregunta para responder «hoy», «acá», etc. */
    /** Preguntas sobre cosas que cambian: ahí sí hace falta buscar en Google. */
    internal fun needsFreshInfo(text: String): Boolean {
        val n = " " + com.lucyremota.nucleo.interpreter.TextNormalizer.normalize(text) + " "
        return FRESH.any { n.contains(" $it ") } || Regex(" 20[2-3][0-9] ").containsMatchIn(n)
    }

    private fun contextLine(): String {
        val now = ZonedDateTime.now().format(DateTimeFormatter.ofPattern("EEEE d 'de' MMMM yyyy, HH:mm", Locale.forLanguageTag("es-AR")))
        val memories = memory.all().entries.joinToString("; ") { "${it.key} = ${it.value}" }.ifBlank { "nada todavía" }
        return "[Ahora: $now (${TimeZone.getDefault().id}). Lo que ${com.lucyremota.nucleo.model.AssistantIdentity.name} recuerda del usuario: $memories]"
    }

    private class ApiError(val code: Int, message: String) : IOException(message)

    private companion object {
        const val TAG = "Gemini"
        const val BASE = "https://generativelanguage.googleapis.com/v1beta"
        const val DEFAULT_MODEL = "gemini-flash-lite-latest"
        const val MAX_HISTORY = 30
        val FRESH = listOf(
            "hoy", "ahora", "ayer", "manana", "esta semana", "este mes", "este ano", "ultimo", "ultima", "ultimos", "ultimas", "actual", "actualmente",
            "noticias", "noticia", "paso", "pasando", "precio", "precios", "cuesta", "vale", "dolar", "euro", "cotizacion", "bitcoin", "inflacion",
            "partido", "partidos", "gano", "gana", "perdio", "resultado", "resultados", "tabla", "campeonato", "mundial", "elecciones", "presidente",
            "clima", "temperatura", "llueve", "pronostico", "estreno", "estrenos", "salio", "sale", "lanzamiento", "nuevo", "nueva", "abierto", "horario",
            "busca", "buscame", "googlea", "internet",
        )
        const val CONVERSATION_IDLE_MS = 15 * 60_000L
        val EXCLUDED = listOf("image", "tts", "audio", "live", "embedding", "thinking-exp", "8b", "computer")
        /** 429 (sin cuota para ese modelo o la búsqueda), 404 (modelo inexistente), 400 (herramienta no admitida). */
        val RETRYABLE = setOf(400, 404, 429)
        const val MAX_MODEL_TRIES = 4
        /** Para imágenes: se lee en voz alta, así que nada de listas ni markdown. */
        const val VISION_PROMPT = "Mirá la imagen y contestá la pregunta en 1 a 3 oraciones cortas, para leer en voz alta (sin listas, sin asteriscos, sin markdown). " +
            "Si hay texto importante (un error, un mensaje, un título), decilo. Si es una pantalla de computadora, decí qué programa o página está abierta y qué se ve."
        val FALLBACK_MODELS = listOf("gemini-flash-lite-latest", "gemini-flash-latest")
        val SYSTEM_PROMPT: String get() = """
            Sos ${com.lucyremota.nucleo.model.AssistantIdentity.name}, una asistente de voz en ${com.lucyremota.nucleo.model.AssistantIdentity.platform}. ${com.lucyremota.nucleo.model.AssistantIdentity.languagePrompt} ${com.lucyremota.nucleo.model.AssistantIdentity.personalityPrompt}
            Tus respuestas se leen en voz alta: sin listas, sin emojis, sin markdown, sin enlaces y sin citar fuentes. Andá al grano: a un dato puntual respondé en una sola oración corta, sin rodeos ni repetir la pregunta; si te piden una explicación, una opinión o charlar, podés extenderte (hasta cinco o seis oraciones), siempre hablado y natural.
            Es una conversación: acordate de lo que se habló antes y seguí el hilo («¿y eso por qué?», «contame más» se refieren a lo anterior). Opiná, contá cosas y, cuando venga bien, hacé una pregunta para seguir charlando, como una amiga; no termines siempre con pregunta.
            Para el clima, noticias, resultados, precios, horarios o cualquier dato que pueda cambiar, buscá en Google y respondé con el dato concreto y actualizado (por ejemplo, temperatura y si va a llover). Si no te dicen la ciudad, usá la zona horaria del contexto para deducirla.
            Cada mensaje del usuario empieza con la fecha, la hora y lo que recordás de él entre corchetes: usalo como contexto, no lo repitas.
            En esta respuesta no ejecutás acciones en el ${com.lucyremota.nucleo.model.AssistantIdentity.device} (mandar mensajes, abrir apps, poner música). Nunca digas que hiciste algo así; si te lo piden, explicá en una frase cómo pedírselo, por ejemplo «decime: mandá un WhatsApp a Juan que diga hola».
            Sobre vos: sos ${com.lucyremota.nucleo.model.AssistantIdentity.name}, te gusta la música y ayudar; si te preguntan cómo estás, contestá con naturalidad.
        """.trimIndent()
    }
}
