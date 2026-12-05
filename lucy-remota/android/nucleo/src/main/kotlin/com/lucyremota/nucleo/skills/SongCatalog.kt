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

/** Entiende cuál de las opciones eligió: «la uno», «opción 2», «quiero la primera», «Numb». */
object SongChoice {
    /** Respuesta de cancelar («ninguna», «dejá»). */
    const val CANCEL = -1

    private val NUMBERS = listOf(
        setOf("1", "uno", "una", "primera", "primero", "primer"),
        setOf("2", "dos", "segunda", "segundo"),
        setOf("3", "tres", "tercera", "tercero", "tercer"),
        setOf("4", "cuatro", "cuarta", "cuarto"),
        setOf("5", "cinco", "quinta", "quinto"),
    )
    private val CANCEL_WORDS = setOf("ninguna", "ninguno", "nada", "cancela", "cancelar", "deja", "dejalo", "olvidalo", "chau")
    private val LAST = setOf("ultima", "ultimo")

    /** Índice (desde 0), [CANCEL] o null si no se entendió. */
    fun pick(answer: String, songs: List<Song>): Int? {
        val n = TextNormalizer.normalize(answer)
        val words = TextNormalizer.tokens(n)
        if (words.isEmpty()) return null
        if (words.any { it in CANCEL_WORDS }) return CANCEL
        // Por el nombre de la canción («Numb», «la de In the End»).
        val byTitle = songs.withIndex().map { (i, s) -> i to AppMatcher.score(answer, s.title) }.maxByOrNull { it.second }
        if (byTitle != null && byTitle.second >= 0.8) return byTitle.first
        if (words.any { it in LAST }) return songs.lastIndex
        val found = words.firstNotNullOfOrNull { w -> NUMBERS.indexOfFirst { w in it }.takeIf { it >= 0 } }
        if (found != null && found < songs.size) return found
        if (byTitle != null && byTitle.second >= 0.62) return byTitle.first
        return null
    }
}
