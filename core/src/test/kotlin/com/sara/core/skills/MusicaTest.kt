package com.sara.core.skills

import com.sara.core.interpreter.RuleBasedCommandInterpreter
import com.sara.core.model.CommandIntent
import org.junit.Assert.assertEquals
import org.junit.Test

class MusicaTest {
    private fun intentOf(text: String) = RuleBasedCommandInterpreter().interpretNow(text).intent

    @Test
    fun `saca el relleno de lo que hay que buscar`() {
        assertEquals(CommandIntent.PlayMusic("arjona", artist = true), intentOf("pone alguna música de Arjona"))
        assertEquals(CommandIntent.PlayMusic(null, null), intentOf("poné una música"))
        assertEquals(CommandIntent.PlayMusic("bachi", artist = true), intentOf("ponele poner música poner algo de bachi"))
        assertEquals(CommandIntent.PlayMusic("queen", "spotify", artist = true), intentOf("puedes poner algún tema de Queen en Spotify"))
    }

    @Test
    fun `artista o cancion`() {
        assertEquals(CommandIntent.PlayMusic("linkin park", artist = true), intentOf("Ey Sara poneme una música de Linkin Park"))
        assertEquals(CommandIntent.PlayMusic("arjona", artist = true), intentOf("poneme canciones de Arjona"))
        // Una canción puntual no ofrece opciones.
        assertEquals(false, (intentOf("poneme la canción de Titanic") as CommandIntent.PlayMusic).artist)
        assertEquals(false, (intentOf("poné Numb de Linkin Park") as? CommandIntent.PlayMusic)?.artist ?: false)
    }

    @Test
    fun `elige la opcion`() {
        val songs = listOf(Song("In the End", "Linkin Park"), Song("Numb", "Linkin Park"), Song("Faint", "Linkin Park"))
        assertEquals(0, SongChoice.pick("la uno", songs))
        assertEquals(0, SongChoice.pick("la opción 1", songs))
        assertEquals(0, SongChoice.pick("quiero la primera", songs))
        assertEquals(1, SongChoice.pick("la dos", songs))
        assertEquals(1, SongChoice.pick("opción 2", songs))
        assertEquals(2, SongChoice.pick("la tercera", songs))
        assertEquals(2, SongChoice.pick("la última", songs))
        assertEquals(1, SongChoice.pick("numb", songs))
        assertEquals(0, SongChoice.pick("la de in the end", songs))
        assertEquals(SongChoice.CANCEL, SongChoice.pick("ninguna", songs))
        assertEquals(null, SongChoice.pick("la siete", songs))
        assertEquals(null, SongChoice.pick("eh", songs))
    }

    @Test
    fun `lee deezer e itunes`() {
        assertEquals(92L, InternetSongCatalog.deezerArtistId("""{"data":[{"id":92,"name":"Linkin Park"}],"total":1}"""))
        val top = InternetSongCatalog.deezerTop(
            """{"data":[{"title":"In the End","artist":{"name":"Linkin Park"}},{"title":"Numb (Live)","artist":{"name":"Linkin Park"}},""" +
                """{"title":"In the End - Remastered","artist":{"name":"Linkin Park"}},{"title":"Faint","artist":{"name":"Linkin Park"}}]}""",
            3,
        )
        assertEquals(listOf("In the End", "Numb", "Faint"), top.map { it.title })
        val itunes = InternetSongCatalog.itunes(
            """{"results":[{"trackName":"Mujeres","artistName":"Ricardo Arjona"},{"trackName":"Mujeres","artistName":"Ricardo Arjona"},""" +
                """{"trackName":"Otra","artistName":"Un Cover Band"},{"trackName":"Historia de Taxi","artistName":"Ricardo Arjona"}]}""",
            "arjona", 3,
        )
        assertEquals(listOf("Mujeres", "Historia de Taxi"), itunes.map { it.title })
    }

    private class Catalog(private val songs: List<Song>) : SongCatalog {
        override suspend fun topSongs(artist: String, limit: Int) = songs
        override suspend fun topSongsIfArtist(query: String, limit: Int) = if (query == "arjona") songs else emptyList()
    }

    private class RecordingMedia : com.sara.core.execution.MediaControl {
        var query: String? = null
        override suspend fun perform(action: com.sara.core.execution.MediaAction, query: String?, app: String?): com.sara.core.execution.MediaActionResult {
            this.query = query
            return com.sara.core.execution.MediaActionResult.Done(app)
        }
    }

    private object NoVolume : com.sara.core.execution.VolumeControl {
        override fun state() = com.sara.core.execution.VolumeState(1, 0, 15)
        override fun setIndex(index: Int) = true
        override fun setMuted(muted: Boolean) = true
    }

    @Test
    fun `ofrece tres canciones y pone la elegida`() = kotlinx.coroutines.runBlocking {
        val songs = listOf(Song("In the End", "Linkin Park"), Song("Numb", "Linkin Park"), Song("Faint", "Linkin Park"))
        val media = RecordingMedia()
        var enabled = true
        val executor = com.sara.core.execution.DefaultCommandExecutor(media, NoVolume, songs = Catalog(songs), songChoices = { enabled })
        val asked = executor.execute(CommandIntent.PlayMusic("linkin park", artist = true))
        assertEquals("De Linkin Park tengo: 1, In the End; 2, Numb; 3, Faint. ¿Cuál querés?", asked.followUp?.question)
        assertEquals(null, media.query)
        // No entendió: repregunta una vez.
        val again = asked.followUp!!.onAnswer("eh")
        assertEquals("No te entendí cuál. Decime el número, del 1 al 3, o el nombre de la canción.", again.followUp?.question)
        assertEquals(true, again.followUp!!.onAnswer("quiero la primera").success)
        assertEquals("In the End Linkin Park", media.query)

        // Apagado en Ajustes: pone la música directo.
        enabled = false
        val direct = executor.execute(CommandIntent.PlayMusic("arjona", artist = true))
        assertEquals(null, direct.followUp)
        assertEquals("arjona", media.query)
    }

    @Test
    fun `pone arjona tambien ofrece opciones`() = kotlinx.coroutines.runBlocking {
        assertEquals(CommandIntent.PlayMusic("arjona"), intentOf("Lucy, poné Arjona"))
        val songs = listOf(Song("Mujeres", "Ricardo Arjona"), Song("Historia de Taxi", "Ricardo Arjona"), Song("Señora de las cuatro décadas", "Ricardo Arjona"))
        val media = RecordingMedia()
        val executor = com.sara.core.execution.DefaultCommandExecutor(media, NoVolume, songs = Catalog(songs), songChoices = { true })
        val asked = executor.execute(CommandIntent.PlayMusic("arjona"))
        assertEquals("De Ricardo Arjona tengo: 1, Mujeres; 2, Historia de Taxi; 3, Señora de las cuatro décadas. ¿Cuál querés?", asked.followUp?.question)
        // Una canción («poné Despacito») va directo.
        val song = executor.execute(CommandIntent.PlayMusic("despacito"))
        assertEquals(null, song.followUp)
        assertEquals("despacito", media.query)

        assertEquals(true, InternetSongCatalog.isArtistName("arjona", "Ricardo Arjona"))
        assertEquals(true, InternetSongCatalog.isArtistName("linkin park", "Linkin Park"))
        assertEquals(false, InternetSongCatalog.isArtistName("despacito", "Luis Fonsi"))
        assertEquals(false, InternetSongCatalog.isArtistName("numb linkin park", "Linkin Park"))
    }

    @Test
    fun `elige la cancion la diga como la diga`() {
        val songs = listOf(Song("Mujeres", "Ricardo Arjona"), Song("Historia de Taxi", "Ricardo Arjona"), Song("Señora de las cuatro décadas", "Ricardo Arjona"))
        assertEquals(0, SongChoice.pick("quiero la de Mujeres", songs))
        assertEquals(0, SongChoice.pick("Mujeres", songs))
        assertEquals(1, SongChoice.pick("quiero la de historia de taxi", songs))
        assertEquals(1, SongChoice.pick("esa del taxi", songs))
        assertEquals(1, SongChoice.pick("la de taxi de arjona", songs))
        assertEquals(2, SongChoice.pick("poneme la señora de las cuatro decadas", songs))
        assertEquals(2, SongChoice.pick("la de las cuatro décadas", songs))
        assertEquals(0, SongChoice.pick("quiero la uno", songs))
        assertEquals(1, SongChoice.pick("quiero la opción 2", songs))
        assertEquals(1, SongChoice.pick("dame la segunda", songs))
        assertEquals(1, SongChoice.pick("la del medio", songs))
        assertEquals(2, SongChoice.pick("la 3 porfa", songs))
        assertEquals(0, SongChoice.pick("cualquiera", songs))
        assertEquals(SongChoice.CANCEL, SongChoice.pick("no, ninguna", songs))
        assertEquals(null, SongChoice.pick("qué hora es", songs))
        // Lo que no entienden las reglas lo resuelve la IA.
        assertEquals(1, SongChoice.parseAi("2", 3))
        assertEquals(SongChoice.CANCEL, SongChoice.parseAi("0", 3))
        assertEquals(null, SongChoice.parseAi("?", 3))
    }

    private class FakeAi(private val answer: String) : com.sara.core.memory.ConversationalAssistant {
        override fun isAvailable() = true
        override suspend fun reply(text: String) = answer
    }

    @Test
    fun `si las reglas no entienden pregunta a la ia`() = kotlinx.coroutines.runBlocking {
        val songs = listOf(Song("Mujeres", "Ricardo Arjona"), Song("Historia de Taxi", "Ricardo Arjona"))
        assertEquals(1, SongChoice.resolve("la que habla del auto amarillo", songs, FakeAi("2")))
        assertEquals(null, SongChoice.resolve("la que habla del auto amarillo", songs, null))
    }
}
