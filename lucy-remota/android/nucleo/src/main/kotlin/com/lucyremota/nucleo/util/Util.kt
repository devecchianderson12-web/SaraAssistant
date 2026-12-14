package com.lucyremota.nucleo.util

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlin.math.log10
import kotlin.math.sqrt

interface SaraLogger {
    fun d(tag: String, message: String)
    fun w(tag: String, message: String, error: Throwable? = null)

    object None : SaraLogger {
        override fun d(tag: String, message: String) = Unit
        override fun w(tag: String, message: String, error: Throwable?) = Unit
    }
}

/** Nivel de audio normalizado (0..1) que alimenta el indicador visual de voz. */
class AudioLevelMeter {
    private val _level = MutableStateFlow(0f)
    val level: StateFlow<Float> = _level.asStateFlow()

    fun update(value: Float) {
        _level.value = value.coerceIn(0f, 1f)
    }

    fun reset() = update(0f)

    companion object {
        /** RMS de PCM 16 bits little-endian, mapeado a 0..1 en escala logarítmica (-60 dBFS .. 0 dBFS). */
        fun levelOfPcm16(buffer: ByteArray, length: Int): Float {
            val samples = length / 2
            if (samples == 0) return 0f
            var sum = 0.0
            var i = 0
            while (i + 1 < length) {
                val s = ((buffer[i + 1].toInt() shl 8) or (buffer[i].toInt() and 0xFF)).toShort().toInt()
                sum += s.toDouble() * s
                i += 2
            }
            val rms = sqrt(sum / samples)
            if (rms < 1.0) return 0f
            val db = 20 * log10(rms / Short.MAX_VALUE)
            return ((db + 60) / 60).toFloat().coerceIn(0f, 1f)
        }

        /** RMS lineal en unidades de muestra (útil para detección de voz). */
        fun rmsOfPcm16(buffer: ByteArray, length: Int): Double {
            val samples = length / 2
            if (samples == 0) return 0.0
            var sum = 0.0
            var i = 0
            while (i + 1 < length) {
                val s = ((buffer[i + 1].toInt() shl 8) or (buffer[i].toInt() and 0xFF)).toShort().toInt()
                sum += s.toDouble() * s
                i += 2
            }
            return sqrt(sum / samples)
        }
    }
}

/**
 * Palabra de activación de cada versión: «Sara» (Android) o «Lucy» (Windows). Define cómo la escribe
 * el modelo de voz, con qué palabras parecidas compite y las formas con «ey» delante.
 */
data class WakeWordProfile(
    /** Cómo la escribe el modelo (debe existir en su vocabulario). */
    val keyword: String,
    val aliases: Set<String>,
    val competitors: List<String>,
    val prefixedPhrases: List<String>,
    val fused: Set<String> = emptySet(),
) {
    companion object {
        val SARA = WakeWordProfile(
            keyword = "sara",
            aliases = setOf("sara", "sarah", "zara", "zarah"),
            competitors = listOf(
                "sara", "para", "paraba", "parar", "separar", "separa", "cara", "clara", "sala", "casa", "era", "ahora",
                "zapa", "sabe", "saca", "saga", "salta", "santa", "sana", "tara", "vara", "rara", "sarta", "farra",
                "jarra", "barra", "guitarra", "[unk]",
            ),
            prefixedPhrases = listOf("y sara", "e sara", "hay sara", "oye sara", "ey sara", "hey sara"),
            fused = setOf("eysara", "heysara", "esara", "isara", "oyesara"),
        )

        /** «Lucy»: el modelo en español la escribe «luci» (probado con audio en Windows). */
        val LUCY = WakeWordProfile(
            keyword = "luci",
            aliases = setOf("luci", "lucy", "lusi", "luchi"),
            competitors = listOf(
                // Muchas palabras comunes: así «luci» sólo gana si de verdad se dijo (con pocas
                // palabras, cualquier canción o charla terminaba «pareciéndose» a «luci»).
                "luci", "luz", "luces", "lucio", "lucas", "luis", "luisa", "lunes", "luego", "lugar", "lucha", "luna", "lujo",
                "lupe", "lucir", "luce", "lucía", "la", "las", "lo", "los", "le", "les", "el", "un", "una", "unos", "de", "del",
                "a", "al", "en", "con", "por", "para", "sin", "sobre", "entre", "hasta", "desde", "y", "o", "e", "u", "ni",
                "que", "qué", "quien", "como", "cómo", "cuando", "donde", "dónde", "si", "sí", "no", "ya", "muy", "más", "menos",
                "tan", "bien", "mal", "yo", "tu", "tú", "vos", "él", "ella", "nos", "nosotros", "ellos", "me", "te", "se", "mi",
                "mis", "su", "sus", "tus", "es", "son", "era", "fue", "ser", "estar", "está", "estaba", "están", "hay", "ha",
                "he", "hace", "hacer", "hice", "dijo", "dice", "decir", "digo", "voy", "va", "vamos", "van", "ir", "vino",
                "viene", "venir", "ver", "veo", "vemos", "mira", "mirá", "tengo", "tiene", "tenemos", "tener", "puedo", "puede",
                "quiero", "quiere", "casa", "día", "noche", "hoy", "mañana", "tarde", "ahora", "después", "antes", "siempre",
                "nunca", "todo", "toda", "todos", "nada", "algo", "alguien", "amor", "vida", "mundo", "tiempo", "vez", "veces",
                "cosa", "gente", "hombre", "mujer", "chica", "chico", "madre", "padre", "hijo", "hija", "música", "canción",
                "baila", "bailar", "canta", "cantar", "corazón", "sol", "cielo", "mar", "fuego", "calle", "ciudad",
                "hola", "oye", "eso", "este", "esta", "esto", "ese", "esa", "así", "pasa", "paso", "pues", "bueno", "claro",
                "dale", "uno", "dos", "tres", "cuatro", "cinco", "diez", "cien", "mil", "susi", "rosi", "lusa",
                "[unk]",
            ),
            prefixedPhrases = listOf("y luci", "e luci", "hay luci", "oye luci", "ey luci", "hey luci"),
        )
    }
}

/** Ajuste de la palabra de activación: traduce sensibilidad (0..1) en confianza mínima exigida. */
object WakeWordTuning {
    /** Perfil activo (Sara en Android, Lucy en Windows). */
    @Volatile var profile: WakeWordProfile = WakeWordProfile.SARA

    const val DEFAULT_SENSITIVITY = 0.5f

    fun minimumConfidence(sensitivity: Float): Float {
        val s = sensitivity.coerceIn(0f, 1f)
        return 0.95f - 0.5f * s
    }

    /**
     * Decide si un resultado de reconocimiento restringido a la gramática contiene la palabra de activación.
     * Para reducir falsas activaciones rechaza menciones dentro de frases largas ("le dije a Sara que...").
     */
    fun accept(words: List<Pair<String, Float>>, sensitivity: Float, keyword: String = profile.keyword): Float? {
        val index = words.indexOfFirst { it.first == keyword }
        if (index < 0) return null
        val confidence = words[index].second
        if (confidence < minimumConfidence(sensitivity)) return null
        if (words.size > 4 && index > 1) return null
        return confidence
    }

    /** Variantes con las que un reconocedor libre transcribe «Sara». */
    val KEYWORD_ALIASES: Set<String> get() = profile.aliases

    /**
     * Segunda etapa: la ventana de audio (≈2,4 s) se vuelve a transcribir con vocabulario libre y sólo
     * se acepta si aparece «Sara». Elimina falsos positivos de la gramática restringida
     * (por ejemplo «subí el volumen» o «para la próxima»).
     */
    /**
     * Lo que oyó el verificador fue una palabra suelta (o dos), como cuando se llama a alguien, y no
     * charla ni una canción. Sólo así cuenta un segundo llamado seguido como «insiste».
     */
    fun isolatedCall(transcript: String): Boolean {
        val words = transcript.split(' ', '|').filter { it.isNotBlank() && it != "[unk]" }
        // Y además suena parecido al nombre («luz» por «luci», «cara» por «sara»): las canciones
        // dan frases cortas que no se parecen («su city», «las luces»).
        return words.size in 1..2 && words.any { soundsLikeKeyword(it) }
    }

    /** Suena parecido al nombre (misma clave fonética, con a lo sumo una letra distinta de cada cuatro). */
    fun soundsLikeKeyword(word: String): Boolean {
        val a = com.lucyremota.nucleo.apps.AppMatcher.phonetic(com.lucyremota.nucleo.apps.AppMatcher.normalize(word).replace(" ", ""))
        val b = com.lucyremota.nucleo.apps.AppMatcher.phonetic(profile.keyword)
        if (a.isEmpty() || b.isEmpty()) return false
        var prev = IntArray(b.length + 1) { it }
        for (i in 1..a.length) {
            val cur = IntArray(b.length + 1)
            cur[0] = i
            for (j in 1..b.length) cur[j] = minOf(cur[j - 1] + 1, prev[j] + 1, prev[j - 1] + if (a[i - 1] == b[j - 1]) 0 else 1)
            prev = cur
        }
        return 1.0 - prev[b.length].toDouble() / maxOf(a.length, b.length) >= 0.7
    }

    fun verifiedByTranscript(transcript: String): Boolean =
        transcript.lowercase().split(' ').any { it in KEYWORD_ALIASES }

    /**
     * Cómo transcribe el modelo el «ey» de «Ey Sara» (o «hey», «oye»): con estas palabras justo antes
     * de «Sara» cuenta como activación. Una «Sara» suelta (o «para», «cara») ya no alcanza.
     */
    val WAKE_PREFIXES = setOf("ey", "hey", "ei", "hei", "e", "y", "he", "eh", "hay", "ay", "oye", "oi", "ahí", "ahi")

    /** Variantes donde el modelo junta las dos palabras. */
    private val FUSED: Set<String> get() = profile.fused

    /** «Ey Sara»: un prefijo de llamada inmediatamente antes de «Sara». */
    fun verifiedWithPrefix(transcript: String): Boolean {
        val tokens = transcript.lowercase().split(' ').filter { it.isNotBlank() }
        return tokens.indices.any { i ->
            (tokens[i] in KEYWORD_ALIASES && i > 0 && tokens[i - 1] in WAKE_PREFIXES) || tokens[i] in FUSED
        }
    }

    /** Frases para la gramática restringida de la primera etapa (las palabras deben existir en el modelo). */
    val PREFIXED_PHRASES: List<String> get() = profile.prefixedPhrases

    /**
     * Con música de fondo la transcripción libre falla seguido; entonces se usa además una gramática
     * con palabras parecidas que compiten con «Sara»: sólo gana si realmente se pronunció.
     */
    val COMPETITOR_GRAMMAR: List<String> get() = profile.competitors

    /** Cantidad de resultados parciales seguidos con «sara» para pasar a verificación. */
    fun requiredPartialHits(sensitivity: Float): Int = when {
        sensitivity >= 0.4f -> 1
        sensitivity >= 0.2f -> 2
        else -> 3
    }

    /**
     * Ganancia digital para voz baja o lejana: lleva el pico de la ventana a ~[target] sin pasar
     * de [maxGain] (para no inflar el ruido de una habitación en silencio).
     */
    fun gainFor(peak: Int, target: Int = 12_000, maxGain: Float = 12f): Float =
        if (peak <= 0) 1f else (target.toFloat() / peak).coerceIn(1f, maxGain)

    /** Aplica [gain] a PCM de 16 bits little-endian, recortando sin desbordar. */
    fun applyGain(pcm: ByteArray, length: Int, gain: Float): ByteArray {
        val out = pcm.copyOf(length)
        if (gain == 1f) return out
        var i = 0
        while (i + 1 < length) {
            val sample = (out[i].toInt() and 0xFF) or (out[i + 1].toInt() shl 8)
            val scaled = (sample * gain).toInt().coerceIn(-32768, 32767)
            out[i] = scaled.toByte()
            out[i + 1] = (scaled shr 8).toByte()
            i += 2
        }
        return out
    }

    fun peakOf(pcm: ByteArray, length: Int): Int {
        var peak = 0
        var i = 0
        while (i + 1 < length) {
            val sample = (pcm[i].toInt() and 0xFF) or (pcm[i + 1].toInt() shl 8)
            val abs = kotlin.math.abs(sample.toShort().toInt())
            if (abs > peak) peak = abs
            i += 2
        }
        return peak
    }
}

/**
 * Compuerta de energía para ahorrar batería: en silencio el reconocedor no procesa audio.
 * Cuando vuelve a haber sonido se le entregan los bloques previos para no perder el comienzo.
 */
/**
 * Valores elegidos para que una voz normal (sin gritar) despierte al detector aunque haya ruido
 * (auto): antes hacía falta superar 1,7 veces el ruido de fondo y se dormía a los 1,5 s de silencio.
 */
class EnergyGate(private val idleAfterChunks: Int = 30, private val minRms: Double = 25.0, private val ratio: Double = 1.3) {
    private var noiseFloor = -1.0
    private var quietChunks = 0
    var idle = false
        private set

    /** Devuelve `true` si este bloque debe procesarse; [wokeUp] indica que conviene entregar el pre-roll. */
    fun feed(rms: Double): Decision {
        noiseFloor = when {
            noiseFloor < 0 -> rms
            rms < noiseFloor -> rms
            else -> noiseFloor * 0.995 + rms * 0.005
        }
        // Umbral bajo: una voz suave o lejos del teléfono también tiene que despertar al detector.
        val loud = rms > maxOf(noiseFloor * ratio, minRms)
        if (loud) {
            quietChunks = 0
            if (idle) {
                idle = false
                return Decision(process = true, wokeUp = true)
            }
            return Decision(process = true, wokeUp = false)
        }
        quietChunks++
        if (quietChunks > idleAfterChunks) idle = true
        return Decision(process = !idle, wokeUp = false)
    }

    data class Decision(val process: Boolean, val wokeUp: Boolean)
}

/**
 * Primera etapa del detector, sin esperar a que termine la frase: reacciona a los resultados
 * parciales (unos 100-300 ms después de decir «Sara»), lo que además funciona con música de fondo,
 * donde nunca hay silencio para cerrar una frase.
 */
class WakeWordGate(private val sensitivity: Float) {
    private val requiredHits = WakeWordTuning.requiredPartialHits(sensitivity)
    private var hits = 0
    private var cooldown = 0

    fun onFinal(words: List<Pair<String, Float>>): Boolean {
        hits = 0
        if (cooldown > 0) {
            cooldown--
            return false
        }
        return WakeWordTuning.accept(words, sensitivity) != null
    }

    fun onPartial(tokens: List<String>): Boolean {
        if (cooldown > 0) {
            cooldown--
            hits = 0
            return false
        }
        hits = if (WakeWordTuning.profile.keyword in tokens) hits + 1 else 0
        return hits >= requiredHits
    }

    /** El candidato no pasó la verificación: se ignoran unos bloques para no reverificar lo mismo. */
    fun rejected() {
        hits = 0
        cooldown = COOLDOWN_CHUNKS
    }

    private companion object {
        const val COOLDOWN_CHUNKS = 5
    }
}

/**
 * Potenciador automático del micrófono: sube la voz baja hasta [maxGain] veces pero no la voz que ya
 * está fuerte (un ×8 fijo saturaba y deformaba la voz normal, y el detector la entendía peor).
 * Sigue el pico de los últimos ~2 s.
 */
class AutoGain(private val target: Int = 14_000) {
    private var envelope = 0.0

    /** Ganancia para este bloque según su pico, entre 1 y [maxGain]. */
    fun gainFor(peak: Int, maxGain: Float): Float {
        // Sube en ~0,3 s (el comienzo de «Lucy» sale fuerte, el limitador suave evita que se rompa)
        // y baja en ~2 s.
        envelope = if (peak > envelope) envelope * 0.7 + peak * 0.3 else envelope * 0.95 + peak * 0.05
        if (maxGain <= 1f || envelope <= 0.0) return 1f
        return (target / envelope).toFloat().coerceIn(1f, maxGain)
    }
}
