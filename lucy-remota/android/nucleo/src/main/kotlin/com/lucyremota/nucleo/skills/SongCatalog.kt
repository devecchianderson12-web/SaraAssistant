package com.lucyremota.nucleo.skills

import com.lucyremota.nucleo.apps.AppMatcher
import com.lucyremota.nucleo.interpreter.TextNormalizer
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder

data class Song(val title: String, val artist: String)

/** Las canciones más conocidas de un artista («poneme música de Linkin Park» → 3 opciones). */
interface SongCatalog {
    suspend fun topSongs(artist: String, limit: Int = 3): List<Song>

    /**
     * «Poné Arjona»: si lo pedido es el nombre de un artista, sus canciones más conocidas; si es una
     * canción («poné Despacito») o no se sabe, lista vacía.
     */
    suspend fun topSongsIfArtist(query: String, limit: Int = 3): List<Song> = emptyList()
}

/**
 * Catálogo gratis y sin clave: Deezer (ranking de populares del artista) y, si falla, iTunes.
 * Sin internet devuelve una lista vacía y Sara pone la música como siempre.
 */
open class InternetSongCatalog(private val logger: SaraLogger? = null) : SongCatalog {

    override suspend fun topSongs(artist: String, limit: Int): List<Song> = withContext(Dispatchers.IO) {
        val q = URLEncoder.encode(artist, "UTF-8")
        val deezer = runCatching {
            val id = get("https://api.deezer.com/search/artist?q=$q&limit=1")?.let(::deezerArtistId)
            if (id == null) emptyList() else get("https://api.deezer.com/artist/$id/top?limit=10")?.let { deezerTop(it, limit) }.orEmpty()
        }.onFailure { logger?.w(TAG, "Deezer: ${it.message}") }.getOrNull().orEmpty()
        deezer.ifEmpty {
            runCatching {
                get("https://itunes.apple.com/search?term=$q&entity=song&attribute=artistTerm&limit=25")?.let { itunes(it, artist, limit) }.orEmpty()
            }.onFailure { logger?.w(TAG, "iTunes: ${it.message}") }.getOrNull().orEmpty()
        }
    }

    override suspend fun topSongsIfArtist(query: String, limit: Int): List<Song> = withContext(Dispatchers.IO) {
        runCatching {
            val q = URLEncoder.encode(query, "UTF-8")
            val (id, name) = get("https://api.deezer.com/search/artist?q=$q&limit=1")?.let(::deezerArtist) ?: return@runCatching emptyList()
            if (!isArtistName(query, name)) return@runCatching emptyList()
            get("https://api.deezer.com/artist/$id/top?limit=10")?.let { deezerTop(it, limit) }.orEmpty()
        }.onFailure { logger?.w(TAG, "Deezer: ${it.message}") }.getOrNull().orEmpty()
    }

    protected open fun get(url: String): String? {
        val conn = URL(url).openConnection() as HttpURLConnection
        conn.connectTimeout = 3_000
        conn.readTimeout = 4_000
        conn.setRequestProperty("User-Agent", "SaraAssistant/1.0 (asistente de voz)")
        return try {
            if (conn.responseCode != 200) null else conn.inputStream.bufferedReader().use { it.readText() }
        } finally {
            conn.disconnect()
        }
    }

    companion object {
        private const val TAG = "Canciones"
        private val EXTRA = Regex("\\s*[(\\[][^)\\]]*[)\\]]|\\s+-\\s+.*$")

        /** «Numb (Live)» / «In the End - Remastered» → «Numb» / «In the End». */
        fun cleanTitle(title: String): String = title.replace(EXTRA, "").trim().ifEmpty { title.trim() }

        fun deezerArtistId(json: String): Long? = deezerArtist(json)?.first

        fun deezerArtist(json: String): Pair<Long, String>? {
            val a = JSONObject(json).optJSONArray("data")?.optJSONObject(0) ?: return null
            val id = a.optLong("id").takeIf { it > 0 } ?: return null
            return id to a.optString("name")
        }

        /** «arjona» nombra a «Ricardo Arjona»; «despacito» no nombra a «Luis Fonsi». */
        fun isArtistName(query: String, artist: String): Boolean {
            val q = TextNormalizer.normalize(query)
            val a = TextNormalizer.normalize(artist)
            if (q.isBlank() || a.isBlank()) return false
            if (q == a || q.replace(" ", "") == a.replace(" ", "")) return true
            return AppMatcher.score(query, artist) >= 0.85
        }

        fun deezerTop(json: String, limit: Int): List<Song> {
            val data = JSONObject(json).optJSONArray("data") ?: return emptyList()
            return (0 until data.length()).mapNotNull { i ->
                val t = data.optJSONObject(i) ?: return@mapNotNull null
                val title = cleanTitle(t.optString("title"))
                val artist = t.optJSONObject("artist")?.optString("name").orEmpty()
                if (title.isBlank()) null else Song(title, artist)
            }.distinctBy { TextNormalizer.normalize(it.title) }.take(limit)
        }

        fun itunes(json: String, wanted: String, limit: Int): List<Song> {
            val results = JSONObject(json).optJSONArray("results") ?: return emptyList()
            return (0 until results.length()).mapNotNull { i ->
                val t = results.optJSONObject(i) ?: return@mapNotNull null
                val artist = t.optString("artistName")
                // Sólo del artista pedido (iTunes también trae covers y colaboraciones).
                if (AppMatcher.score(wanted, artist) < 0.62) return@mapNotNull null
                val title = cleanTitle(t.optString("trackName"))
                if (title.isBlank()) null else Song(title, artist)
            }.distinctBy { TextNormalizer.normalize(it.title) }.take(limit)
        }
    }
}

/**
 * Entiende cuál de las opciones eligió, la diga como la diga: «la uno», «quiero la opción 2»,
 * «dame la primera», «la del medio», «quiero la de Mujeres», «Mujeres», «esa de taxi», «cualquiera».
 */
object SongChoice {
    /** Respuesta de cancelar («ninguna», «dejá»). */
    const val CANCEL = -1

    private val NUMBERS = listOf(
        setOf("1", "uno", "una", "primera", "primero", "primer", "1ra", "1ro"),
        setOf("2", "dos", "segunda", "segundo", "2da", "2do"),
        setOf("3", "tres", "tercera", "tercero", "tercer", "3ra", "3ro"),
        setOf("4", "cuatro", "cuarta", "cuarto"),
        setOf("5", "cinco", "quinta", "quinto"),
    )
    private val CANCEL_WORDS = setOf("ninguna", "ninguno", "nada", "cancela", "cancelar", "deja", "dejalo", "olvidalo", "chau", "nah")
    private val LAST = setOf("ultima", "ultimo")
    private val ANY = setOf("cualquiera", "cualquier", "sorprendeme", "elegi", "elegila", "decidi", "vos")
    /** Palabras de relleno al pedir («quiero la de …», «poneme esa que se llama …»). */
    private val FILLER = setOf(
        "quiero", "quisiera", "queria", "dame", "dale", "pone", "poneme", "ponela", "pon", "ponme", "pasame", "elijo", "prefiero", "me", "gusta",
        "la", "el", "lo", "las", "los", "de", "del", "que", "a", "y", "esa", "ese", "esta", "este", "opcion", "numero", "nro", "cancion",
        "tema", "temita", "se", "llama", "dice", "por", "favor", "porfa", "si", "bueno", "mmm", "eh", "este", "mejor", "va", "andá", "anda",
        "sara", "lucy", "ey", "hey", "oye", "una", "un", "con", "en", "dijiste", "nombraste", "decias",
    )

    /** Índice (desde 0), [CANCEL] o null si no se entendió. */
    fun pick(answer: String, songs: List<Song>): Int? {
        val n = TextNormalizer.normalize(answer)
        val words = TextNormalizer.tokens(n)
        if (words.isEmpty() || songs.isEmpty()) return null
        if (words.any { it in CANCEL_WORDS }) return CANCEL
        // Por el nombre de la canción (lo más específico).
        title(words, songs)?.let { return it }
        if (words.any { it in LAST }) return songs.lastIndex
        if (songs.size == 3 && words.contains("medio")) return 1
        val found = words.firstNotNullOfOrNull { w -> NUMBERS.indexOfFirst { w in it }.takeIf { it >= 0 } }
        if (found != null && found < songs.size) return found
        if (words.any { it in ANY }) return 0
        return null
    }

    /** La canción cuyo título más se parece a lo que dijo (sin el relleno ni el nombre del artista). */
    private fun title(words: List<String>, songs: List<Song>): Int? {
        val artistWords = songs.flatMap { TextNormalizer.tokens(TextNormalizer.normalize(it.artist)) }.toSet()
        val said = words.filter { it !in FILLER && it !in artistWords }
        if (said.isEmpty()) return null
        // Un número suelto («la 2») no es un título, salvo que el título sea ese número.
        if (said.size == 1 && NUMBERS.any { said[0] in it } && songs.none { TextNormalizer.normalize(it.title) == said[0] }) return null
        val scores = songs.map { song ->
            val t = TextNormalizer.tokens(TextNormalizer.normalize(song.title)).filter { it !in FILLER }.ifEmpty { TextNormalizer.tokens(TextNormalizer.normalize(song.title)) }
            if (t.isEmpty()) return@map 0.0
            // Cuántas palabras del título dijo (con errores leves), y cuánto de lo dicho es del título.
            fun close(a: String, b: String) = a == b || (a.length >= 4 && b.length >= 4 && AppMatcher.score(a, b) >= 0.7)
            val covered = t.count { tw -> said.any { close(it, tw) } }.toDouble() / t.size
            val precise = said.count { sw -> t.any { close(sw, it) } }.toDouble() / said.size
            maxOf(covered * 0.7 + precise * 0.3, AppMatcher.score(said.joinToString(" "), t.joinToString(" ")))
        }
        val best = scores.indices.maxByOrNull { scores[it] } ?: return null
        val second = scores.filterIndexed { i, _ -> i != best }.maxOrNull() ?: 0.0
        return best.takeIf { scores[it] >= 0.5 && scores[it] - second >= 0.15 }
    }

    /** Pregunta para la IA cuando las reglas no alcanzan (cualquier forma de decirlo). */
    fun aiPrompt(answer: String, songs: List<Song>): String =
        "Le ofrecí al usuario estas canciones: " + songs.mapIndexed { i, s -> "${i + 1}) ${s.title}" }.joinToString("; ") +
            ". Me contestó: «$answer». ¿Cuál eligió? Respondé SÓLO el número de la opción; 0 si no quiere ninguna; ? si no se entiende."

    /** Lo que contestó la IA → índice, [CANCEL] o null. */
    fun parseAi(reply: String, count: Int): Int? {
        val n = Regex("\\b([0-9])\\b").find(reply)?.groupValues?.get(1)?.toIntOrNull() ?: return null
        return when {
            n == 0 -> CANCEL
            n in 1..count -> n - 1
            else -> null
        }
    }

    /** Reglas primero; si no alcanzan y hay IA, le pregunta a la IA. */
    suspend fun resolve(answer: String, songs: List<Song>, ai: com.lucyremota.nucleo.memory.ConversationalAssistant?): Int? {
        pick(answer, songs)?.let { return it }
        if (ai == null || !ai.isAvailable()) return null
        val reply = runCatching { kotlinx.coroutines.withTimeoutOrNull(6_000) { ai.reply(aiPrompt(answer, songs)) } }.getOrNull() ?: return null
        return parseAi(reply, songs.size)
    }
}
