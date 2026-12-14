package com.lucyremota.emisor.voice

import android.util.Base64
import com.lucyremota.emisor.audio.AudioFocusHelper
import com.lucyremota.nucleo.engine.Availability
import com.lucyremota.nucleo.engine.SpeakResult
import com.lucyremota.nucleo.engine.VoiceEngine
import com.lucyremota.nucleo.engine.VoiceOption
import com.lucyremota.nucleo.engine.VoiceParams
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.async
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

/** Las 8 voces de Jarvis (Gemini), que también hablan en español. */
enum class GeminiVoice(val label: String, val description: String) {
    KORE("Kore", "femenina · firme"),
    AOEDE("Aoede", "femenina · suave"),
    LEDA("Leda", "femenina · joven"),
    ZEPHYR("Zephyr", "femenina · clara"),
    CHARON("Charon", "masculina · grave y calma"),
    PUCK("Puck", "masculina · animada"),
    FENRIR("Fenrir", "masculina · entusiasta"),
    ORUS("Orus", "masculina · firme"),
    ;

    val apiName get() = label
}

/** «Escuchar»: la muestra grabada de cada voz (viene en la app, no gasta Internet ni cupo). */
object GeminiVoiceSample {
    private var player: android.media.MediaPlayer? = null

    fun play(context: android.content.Context, voice: GeminiVoice) {
        stop()
        try {
            context.assets.openFd("voces/muestra_${voice.label}.wav").use { fd ->
                player = android.media.MediaPlayer().apply {
                    setAudioAttributes(android.media.AudioAttributes.Builder().setUsage(android.media.AudioAttributes.USAGE_ASSISTANT).setContentType(android.media.AudioAttributes.CONTENT_TYPE_SPEECH).build())
                    setDataSource(fd.fileDescriptor, fd.startOffset, fd.length)
                    setOnCompletionListener { stop() }
                    prepare()
                    start()
                }
            }
        } catch (e: Exception) {
            stop()
        }
    }

    fun stop() {
        player?.let { runCatching { it.release() } }
        player = null
    }
}

/**
 * Voces de Jarvis (Gemini) hablando en español, con la clave de Gemini que ya trae Lucy.
 * Gratis pero con cupo diario chico: las frases se guardan para no volver a pedirlas, y si la red
 * tarda, falla o se acaba el cupo, habla al instante la voz de Lucy ([fallback]) por un rato.
 */
class GeminiVoiceEngine(
    private val key: () -> String?,
    private val selected: () -> GeminiVoice?,
    private val fallback: () -> VoiceEngine,
    private val focus: AudioFocusHelper,
    private val cache: PhraseCache,
    private val logger: SaraLogger,
) : VoiceEngine {
    override val id = "gemini-tts"
    override val displayName = "Voces de Jarvis (Gemini)"
    override val isOnline = false // se encarga ella misma de volver a la voz de Lucy sin Internet

    /** Hasta cuándo no se le pide a Gemini (falló todo). */
    @Volatile private var pausedUntil = 0L
    /** Hasta cuándo no se usa la voz de Gemini común (se acabó su cupo chico): mientras, habla por Gemini Live. */
    @Volatile private var ttsPausedUntil = 0L

    override suspend fun availability(): Availability = Availability.Available

    override suspend fun voices(languageTag: String): List<VoiceOption> =
        GeminiVoice.entries.map { VoiceOption(it.name, it.label, "es", requiresNetwork = true, description = it.description) }

    // «-latam»: las frases que se guardaron con el acento anterior no se reusan.
    private fun cacheKey(v: GeminiVoice, text: String) = cache.key("$id-latam", v.name, 1f, text)

    override suspend fun prepare(text: String, params: VoiceParams) {
        val v = selected() ?: return fallback().prepare(text, params)
        if (cache.get(cacheKey(v, text)) == null && System.currentTimeMillis() >= pausedUntil)
            abandonAfter(TIMEOUT_MS) { synthesize(v, text) }?.let { cache.put(cacheKey(v, text), it) }
        fallback().prepare(text, params)
    }

    override suspend fun speak(text: String, params: VoiceParams): SpeakResult {
        val v = selected() ?: return fallback().speak(text, params)
        val clip = cache.get(cacheKey(v, text))
            ?: if (System.currentTimeMillis() < pausedUntil) null
            else abandonAfter(TIMEOUT_MS) { synthesize(v, text) }.also {
                // Sin respuesta a tiempo (señal floja, en el auto): la voz del teléfono un rato, así no
                // se queda esperando en cada frase.
                if (it == null && System.currentTimeMillis() >= pausedUntil) {
                    pausedUntil = System.currentTimeMillis() + PAUSE_MS
                    logger.w(TAG, "Voces de Jarvis: no llegó a tiempo; 5 minutos con la voz del teléfono")
                }
            }?.also { if (text.length <= MAX_CACHED) cache.put(cacheKey(v, text), it) }
        if (clip == null) return fallback().speak(text, params)
        val token = focus.requestSpeech()
        return try {
            PcmPlayer.play(clip, params.volume)
            SpeakResult.Completed(id)
        } finally {
            focus.abandon(token)
        }
    }

    /**
     * Corre [block] aparte y deja de esperarlo a los [ms]: la conexión de la voz común es bloqueante y
     * un tiempo límite normal la esperaba igual hasta 15 s por frase.
     */
    private suspend fun <T> abandonAfter(ms: Long, block: suspend () -> T?): T? {
        val job = kotlinx.coroutines.CoroutineScope(Dispatchers.IO + kotlinx.coroutines.SupervisorJob()).async { runCatching { block() }.getOrNull() }
        return withTimeoutOrNull(ms) { job.await() } ?: run { job.cancel(); null }
    }

    /**
     * La frase con la voz elegida: primero la voz de Gemini común; si se acabó su cupo (pasa enseguida)
     * o falla, la MISMA voz por Gemini Live. null sólo si fallan las dos (sin Internet).
     */
    private suspend fun synthesize(v: GeminiVoice, text: String): PcmClip? {
        val k = key()?.takeIf { it.isNotBlank() } ?: return null
        if (System.currentTimeMillis() >= ttsPausedUntil) tts(k, v, text)?.let { return it }
        val live = withContext(Dispatchers.IO) { GeminiLiveSpeech.speak(k, v.apiName, text, STYLE, LIVE_TIMEOUT_MS) }
        if (live == null) {
            pausedUntil = System.currentTimeMillis() + PAUSE_MS
            logger.w(TAG, "Voces de Jarvis: tampoco anduvo Gemini Live; 5 minutos con la voz del teléfono")
        }
        return live
    }

    /** La voz de Gemini común (PCM 16 bits mono). null si no se pudo. */
    private suspend fun tts(k: String, v: GeminiVoice, text: String): PcmClip? = withContext(Dispatchers.IO) {
        for (model in MODELS) {
            val body = JSONObject()
                .put("contents", JSONArray().put(JSONObject().put("parts", JSONArray().put(JSONObject().put("text", "$STYLE\n$text")))))
                .put(
                    "generationConfig",
                    JSONObject()
                        .put("responseModalities", JSONArray().put("AUDIO"))
                        .put("speechConfig", JSONObject().put("voiceConfig", JSONObject().put("prebuiltVoiceConfig", JSONObject().put("voiceName", v.apiName)))),
                )
            val c = (URL("https://generativelanguage.googleapis.com/v1beta/models/$model:generateContent").openConnection() as HttpURLConnection).apply {
                requestMethod = "POST"
                doOutput = true
                connectTimeout = 4_000
                readTimeout = 6_000
                setRequestProperty("Content-Type", "application/json")
                setRequestProperty("x-goog-api-key", k)
            }
            try {
                c.outputStream.use { it.write(body.toString().toByteArray()) }
                when (val code = c.responseCode) {
                    200 -> {
                        val part = JSONObject(c.inputStream.bufferedReader().readText())
                            .getJSONArray("candidates").getJSONObject(0).getJSONObject("content").getJSONArray("parts")
                            .let { parts -> (0 until parts.length()).map { parts.getJSONObject(it) }.firstOrNull { it.has("inlineData") } }
                            ?.getJSONObject("inlineData") ?: return@withContext null
                        val rate = Regex("rate=(\\d+)").find(part.optString("mimeType"))?.groupValues?.get(1)?.toIntOrNull() ?: 24_000
                        val pcm = Base64.decode(part.getString("data"), Base64.DEFAULT)
                        return@withContext PcmClip(if (pcm.size % 2 == 1) pcm.copyOf(pcm.size - 1) else pcm, rate)
                    }
                    404 -> continue // ese modelo ya no está: se prueba el siguiente
                    429 -> {
                        // Se acabó el cupo gratis de la voz común: sigue la misma voz por Gemini Live.
                        ttsPausedUntil = System.currentTimeMillis() + 60 * 60_000L
                        logger.w(TAG, "Voces de Jarvis: se acabó el cupo de la voz común; sigo con la misma voz por Gemini Live")
                        return@withContext null
                    }
                    else -> {
                        ttsPausedUntil = System.currentTimeMillis() + 5 * 60_000L
                        logger.w(TAG, "Voces de Jarvis: Gemini respondió $code")
                        return@withContext null
                    }
                }
            } catch (e: Exception) {
                ttsPausedUntil = System.currentTimeMillis() + 60_000L
                logger.w(TAG, "Voces de Jarvis: sin respuesta (${e.javaClass.simpleName})")
                return@withContext null
            } finally {
                c.disconnect()
            }
        }
        null
    }

    private companion object {
        const val TAG = "VozJarvis"
        /** Lo máximo que se espera la voz de Gemini antes de hablar con la del teléfono. */
        const val TIMEOUT_MS = 6_000L
        const val LIVE_TIMEOUT_MS = 5_000L
        const val PAUSE_MS = 5 * 60_000L
        const val MAX_CACHED = 140
        val MODELS = listOf("gemini-2.5-flash-preview-tts", "gemini-2.5-flash-tts", "gemini-2.5-pro-preview-tts")
        // El mismo acento que las muestras de «Escuchar» (y que Lucy en la PC).
        const val STYLE = "Decilo en español de Latinoamérica, con voz natural, cálida y clara, a ritmo normal (sólo el texto, sin agregar nada):"
    }
}
