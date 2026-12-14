package com.lucyremota.emisor.voice

import android.util.Base64
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.concurrent.TimeUnit

/**
 * La misma voz de Jarvis (Kore, Charon…) por Gemini Live, como habla Lucy en la PC. Se usa cuando la
 * voz de Gemini común se queda sin cupo gratis (que es muy chico): Live tiene mucho más cupo.
 */
internal object GeminiLiveSpeech {
    private const val URL = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent"
    private val MODELS = listOf("gemini-3.1-flash-live-preview", "gemini-2.5-flash-native-audio-preview-12-2025", "gemini-2.5-flash-native-audio-preview-09-2025")
    private val client by lazy { OkHttpClient.Builder().connectTimeout(5, TimeUnit.SECONDS).readTimeout(15, TimeUnit.SECONDS).build() }
    /** El modelo que anduvo la última vez (se prueba primero). */
    @Volatile private var good = 0

    /** PCM 16 bits mono a 24 kHz con la frase dicha tal cual, o null. */
    suspend fun speak(key: String, voice: String, text: String, style: String, timeoutMs: Long): PcmClip? = withTimeoutOrNull(timeoutMs) {
        val order = MODELS.indices.sortedBy { if (it == good) -1 else it }
        for (i in order) {
            val pcm = once(key, MODELS[i], voice, text, style)
            if (pcm != null) { good = i; return@withTimeoutOrNull PcmClip(pcm, 24_000) }
        }
        null
    }

    /** Una frase en vivo: los pedazos de audio (PCM 24 kHz) llegan por [chunks] a medida que se generan. */
    class Live(val chunks: kotlinx.coroutines.channels.Channel<ByteArray>, val cancel: () -> Unit)

    /**
     * Pide la frase y devuelve enseguida: el audio empieza a llegar en ~1 s y se puede ir
     * reproduciendo mientras se genera el resto (no hay que esperar la frase entera).
     */
    fun open(key: String, voice: String, text: String, style: String): Live {
        val chunks = kotlinx.coroutines.channels.Channel<ByteArray>(kotlinx.coroutines.channels.Channel.UNLIMITED)
        val model = MODELS[good]
        var got = false
        var odd: Byte? = null
        val setup = JSONObject().put(
            "setup",
            JSONObject()
                .put("model", "models/$model")
                .put(
                    "generationConfig",
                    JSONObject()
                        .put("responseModalities", JSONArray().put("AUDIO"))
                        .put("speechConfig", JSONObject().put("voiceConfig", JSONObject().put("prebuiltVoiceConfig", JSONObject().put("voiceName", voice)))),
                )
                .put("systemInstruction", JSONObject().put("parts", JSONArray().put(JSONObject().put("text",
                    "Leés en voz alta, textualmente, la frase que te pasan entre comillas. No agregás, no sacás ni cambiás nada, y no respondés. $style")))),
        )
        val turn = JSONObject().put(
            "clientContent",
            JSONObject().put("turns", JSONArray().put(JSONObject().put("role", "user").put("parts", JSONArray().put(JSONObject().put("text", "«$text»")))))
                .put("turnComplete", true),
        )
        fun end() {
            // Sin audio: este modelo no anduvo; la próxima se prueba el siguiente.
            if (!got) good = (MODELS.indexOf(model) + 1) % MODELS.size
            chunks.close()
        }
        val ws = client.newWebSocket(Request.Builder().url("$URL?key=$key").build(), object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) { webSocket.send(setup.toString()) }
            override fun onMessage(webSocket: WebSocket, text: String) = handle(webSocket, text)
            override fun onMessage(webSocket: WebSocket, bytes: ByteString) = handle(webSocket, bytes.utf8())
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) = end()
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = end()
            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) = end()

            fun handle(webSocket: WebSocket, raw: String) {
                val m = runCatching { JSONObject(raw) }.getOrNull() ?: return
                if (m.has("setupComplete")) { webSocket.send(turn.toString()); return }
                val c = m.optJSONObject("serverContent") ?: return
                c.optJSONObject("modelTurn")?.optJSONArray("parts")?.let { parts ->
                    for (i in 0 until parts.length()) parts.optJSONObject(i)?.optJSONObject("inlineData")?.optString("data")?.takeIf { it.isNotEmpty() }?.let {
                        var pcm = Base64.decode(it, Base64.DEFAULT)
                        // Muestras de 16 bits enteras: un byte suelto pasa al pedazo siguiente.
                        odd?.let { b -> pcm = byteArrayOf(b) + pcm; odd = null }
                        if (pcm.size % 2 == 1) { odd = pcm.last(); pcm = pcm.copyOf(pcm.size - 1) }
                        if (pcm.isNotEmpty()) { got = true; chunks.trySend(pcm) }
                    }
                }
                if (c.optBoolean("turnComplete")) {
                    end()
                    webSocket.close(1000, null)
                }
            }
        })
        return Live(chunks) { ws.cancel(); chunks.close() }
    }

    private suspend fun once(key: String, model: String, voice: String, text: String, style: String): ByteArray? {
        val result = CompletableDeferred<ByteArray?>()
        val out = ByteArrayOutputStream()
        val setup = JSONObject().put(
            "setup",
            JSONObject()
                .put("model", "models/$model")
                .put(
                    "generationConfig",
                    JSONObject()
                        .put("responseModalities", JSONArray().put("AUDIO"))
                        .put("speechConfig", JSONObject().put("voiceConfig", JSONObject().put("prebuiltVoiceConfig", JSONObject().put("voiceName", voice)))),
                )
                .put("systemInstruction", JSONObject().put("parts", JSONArray().put(JSONObject().put("text",
                    "Leés en voz alta, textualmente, la frase que te pasan entre comillas. No agregás, no sacás ni cambiás nada, y no respondés. $style")))),
        )
        val turn = JSONObject().put(
            "clientContent",
            JSONObject().put("turns", JSONArray().put(JSONObject().put("role", "user").put("parts", JSONArray().put(JSONObject().put("text", "«$text»")))))
                .put("turnComplete", true),
        )
        val ws = client.newWebSocket(Request.Builder().url("$URL?key=$key").build(), object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) { webSocket.send(setup.toString()) }
            override fun onMessage(webSocket: WebSocket, text: String) = handle(webSocket, text)
            override fun onMessage(webSocket: WebSocket, bytes: ByteString) = handle(webSocket, bytes.utf8())
            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) { result.complete(null) }
            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) { result.complete(null) }
            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) { result.complete(null) }

            fun handle(webSocket: WebSocket, raw: String) {
                val m = runCatching { JSONObject(raw) }.getOrNull() ?: return
                if (m.has("setupComplete")) { webSocket.send(turn.toString()); return }
                val c = m.optJSONObject("serverContent") ?: return
                c.optJSONObject("modelTurn")?.optJSONArray("parts")?.let { parts ->
                    for (i in 0 until parts.length()) parts.optJSONObject(i)?.optJSONObject("inlineData")?.optString("data")?.takeIf { it.isNotEmpty() }
                        ?.let { synchronized(out) { out.write(Base64.decode(it, Base64.DEFAULT)) } }
                }
                if (c.optBoolean("turnComplete")) {
                    val pcm = synchronized(out) { out.toByteArray() }
                    result.complete(if (pcm.size < 4_800) null else if (pcm.size % 2 == 1) pcm.copyOf(pcm.size - 1) else pcm)
                    webSocket.close(1000, null)
                }
            }
        })
        return try { result.await() } finally { ws.cancel() }
    }
}
