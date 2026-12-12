package com.lucyremota.remoto

import com.lucyremota.nucleo.execution.DefaultCommandExecutor
import com.lucyremota.nucleo.execution.MediaAction
import com.lucyremota.nucleo.execution.MediaActionResult
import com.lucyremota.nucleo.execution.MediaControl
import com.lucyremota.nucleo.execution.VolumeControl
import com.lucyremota.nucleo.execution.VolumeState
import com.lucyremota.nucleo.interpreter.CompositeCommandInterpreter
import com.lucyremota.nucleo.interpreter.RuleBasedCommandInterpreter
import com.lucyremota.nucleo.memory.InMemoryStore
import com.lucyremota.nucleo.model.AssistantIdentity
import com.lucyremota.nucleo.model.CommandIntent
import com.lucyremota.protocolo.LinkState
import com.lucyremota.protocolo.PairedPc
import com.lucyremota.protocolo.PairingQr
import com.lucyremota.protocolo.PhoneLink
import com.lucyremota.protocolo.PhoneStore
import com.lucyremota.protocolo.SoftwareIdentity
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File

class RemotoTest {
    init { AssistantIdentity.name = "Lucy" }

    private val interpreter = PcInterpreter(CompositeCommandInterpreter(RuleBasedCommandInterpreter(), aiAvailable = { true }))

    private fun intentOf(text: String) = runBlocking { interpreter.interpret(text).intent }

    @Test
    fun `servicios de musica`() {
        assertEquals("spotify", MusicServices.parse("en Spotify"))
        assertEquals("youtube_music", MusicServices.parse("YouTube Music"))
        assertEquals("youtube", MusicServices.parse("youtube"))
        assertEquals("soundcloud", MusicServices.parse("soundcloud"))
        assertEquals(null, MusicServices.parse("no sé"))
    }

    @Test
    fun `ordenes seguidas con la computadora`() {
        val seq = intentOf("Lucy, poné música y luego bloqueá la computadora") as CommandIntent.Sequence
        assertEquals(2, seq.steps.size)
        assertTrue(seq.steps[0].toString(), seq.steps[0] is CommandIntent.PlayMusic)
        assertEquals(CommandIntent.Skill("pc", "LOCK_SESSION", emptyMap()), seq.steps[1])
    }

    private fun pc(text: String): Pair<String, Map<String, String>>? = (intentOf(text) as? CommandIntent.Skill)?.takeIf { it.skill == "pc" }?.let { it.action to it.args }

    @Test
    fun `fase 5 pantalla, apagado programado y pasar la musica`() {
        assertEquals("GET_SCREEN", pc("Lucy, ¿qué hay en mi pantalla?")?.first)
        assertEquals("GET_SCREEN", pc("leeme lo que dice la pantalla")?.first)
        assertEquals("GET_SCREEN", pc("fijate qué estoy viendo en la compu")?.first)
        assertEquals("si", pc("mandame la pantalla al celu")?.second?.get(PcInterpreter.SAVE))
        assertEquals("si", pc("pasame una captura al teléfono")?.second?.get(PcInterpreter.SAVE))
        assertEquals("TAKE_SCREENSHOT", pc("sacá una captura")?.first)
        assertEquals("SCREEN_OFF", pc("apagá la pantalla")?.first)
        assertEquals("SHUTDOWN" to mapOf("minutes" to "20"), pc("apagá la compu en 20 minutos"))
        assertEquals("SHUTDOWN" to mapOf("minutes" to "30"), pc("apagá la computadora en media hora"))
        assertEquals("SHUTDOWN" to mapOf("minutes" to "60"), pc("apagá la pc en una hora"))
        assertEquals("SHUTDOWN" to emptyMap<String, String>(), pc("apagá la compu"))
        assertEquals("RESTART" to mapOf("minutes" to "5"), pc("reiniciá la compu en 5 minutos"))
        assertEquals(PcInterpreter.HANDOFF_TO_PC, pc("pasá la música a la compu")?.first)
        assertEquals(PcInterpreter.HANDOFF_TO_PC, pc("seguí la música en la computadora")?.first)
        assertEquals(PcInterpreter.HANDOFF_TO_PHONE, pc("pasá la música al celu")?.first)
        assertEquals(PcInterpreter.HANDOFF_TO_PHONE, pc("pasame la música al teléfono")?.first)
    }

    @Test
    fun `mostrame la pc`() {
        for (f in listOf("Lucy, mostrame la PC", "mostrame la pantalla", "mostrame la compu", "quiero ver la pantalla de la compu",
            "controlá la computadora desde el celu", "quiero controlar la pc", "abrí la pantalla de la compu", "mostrame la notebook", "¿podés mostrarme la pantalla?", "me podés mostrar la pantalla de la compu", "Lucy mostrame la pantalla de la computadora")) {
            assertEquals(f, PcInterpreter.SHOW_PC, pc(f)?.first)
        }
        assertEquals("MINIMIZE_WINDOWS", pc("mostrame el escritorio")?.first)
        assertEquals("GET_SCREEN", pc("¿qué hay en mi pantalla?")?.first)
        assertTrue(pc("abrí Chrome en la compu")?.first != PcInterpreter.SHOW_PC)
    }

    @Test
    fun `entiende las ordenes de la computadora`() {
        assertEquals("TAKE_SCREENSHOT", pc("Lucy, sacá una captura de pantalla")?.first)
        assertEquals("MINIMIZE_WINDOWS", pc("Minimizá todas las ventanas")?.first)
        assertEquals("MINIMIZE_WINDOWS", pc("mostrame el escritorio")?.first)
        assertEquals("SCREEN_OFF", pc("Apagá la pantalla")?.first)
        assertEquals("LOCK_SESSION", pc("bloqueá la computadora")?.first)
        assertEquals("SHUTDOWN", pc("Lucy, apagá la compu")?.first)
        assertEquals("RESTART", pc("reiniciá la pc")?.first)
        assertEquals("CANCEL_SHUTDOWN", pc("cancelá el apagado")?.first)
        assertEquals("OPEN_SYSTEM_PAGE" to mapOf("page" to "settings"), pc("Abrí la configuración de Windows"))
        assertEquals("OPEN_SYSTEM_PAGE" to mapOf("page" to "bluetooth"), pc("abrí la configuración de bluetooth"))
        assertEquals("OPEN_SYSTEM_PAGE" to mapOf("page" to "explorer"), pc("Abrí el explorador de archivos"))
        assertEquals("OPEN_SYSTEM_PAGE" to mapOf("page" to "downloads"), pc("abrí descargas"))
        assertEquals("OPEN_SYSTEM_PAGE" to mapOf("page" to "task_manager"), pc("abrí el administrador de tareas"))
        assertEquals("GET_TIME", pc("Decime qué hora es")?.first)
        assertEquals("WEB_SEARCH" to mapOf("query" to "recetas de pizza"), pc("buscá en google recetas de pizza"))
        assertEquals("CLOSE_APPLICATION" to mapOf("name" to "Chrome"), pc("cerrá Chrome"))
        assertEquals("FOCUS_APPLICATION" to mapOf("name" to "Spotify"), pc("cambiá a Spotify"))
    }

    @Test
    fun `lo comun lo entiende el cerebro de Sara`() {
        assertEquals(CommandIntent.PlayMusic(null, null), intentOf("Lucy, poné música"))
        assertEquals(CommandIntent.PlayMusic(null, null), intentOf("quiero escuchar música"))
        assertTrue(intentOf("Subí el volumen") is CommandIntent.AdjustVolume)
        assertTrue(intentOf("Silenciá la computadora") is CommandIntent.AdjustVolume)
        assertEquals(CommandIntent.OpenApp("google chrome"), intentOf("Abrí Google Chrome"))
        assertEquals(CommandIntent.OpenApp("whatsapp"), intentOf("abrí WhatsApp"))
        assertEquals(CommandIntent.NowPlaying, intentOf("¿qué está sonando?"))
        assertTrue(intentOf("¿qué es la fotosíntesis?") is CommandIntent.Chat)
    }

    private class MemStore : PhoneStore {
        override val deviceId = "tel-interop-2"
        override val deviceName = "Teléfono (prueba completa)"
        override var pairedPc: PairedPc? = null
    }

    private object NoMedia : MediaControl {
        override suspend fun perform(action: MediaAction, query: String?, app: String?) = MediaActionResult.NothingPlaying
    }

    private object NoVolume : VolumeControl {
        override fun state() = VolumeState(0, 0, 0)
        override fun setIndex(index: Int) = false
        override fun setMuted(muted: Boolean) = false
    }

    /** Frase → intérprete → ejecutor → protocolo → Receptor de Windows real (.NET, PC simulada). */
    @Test
    fun `de la frase a la computadora y vuelta`() = runBlocking {
        val qrFile = System.getenv("LUCY_INTEROP_QR")
        assumeTrue("sin PC simulada", qrFile != null)
        val file = File(qrFile!!)
        withTimeout(30_000) { while (!file.exists()) delay(200) }
        val link = PhoneLink(MemStore(), SoftwareIdentity(), { println("[tel] $it") }, relayUrl = null)
        link.start()
        link.pairWithQr(PairingQr.parse(file.readText().trim())!!)
        withTimeout(15_000) { while (link.state.value !is LinkState.Connected || link.catalog.value.isEmpty()) delay(100) }
        val orders = OrderLog()
        val local = DefaultCommandExecutor(NoMedia, NoVolume, memory = InMemoryStore())
        val exec = RemoteExecutor(link, local, orders, { "prueba" })
        suspend fun say(text: String) = exec.execute(interpreter.interpret(text).intent)

        val up = say("Lucy, poné el volumen al 30")
        assertTrue(up.response, up.success)
        // Las órdenes hechas sólo dicen «Okey»; lo que hizo la PC queda en las órdenes enviadas.
        assertEquals("Okey.", up.response)
        withTimeout(5_000) { while (orders.orders.value.none { it.message == "Volumen al 30 %" }) delay(50) }
        val more = say("subí el volumen")
        assertEquals("Okey.", more.response)
        withTimeout(5_000) { while (orders.orders.value.none { it.message == "Volumen al 40 %" }) delay(50) }
        // Sensible: pide confirmación y sólo con «sí» la hace.
        val off = say("apagá la computadora")
        assertNotNull(off.confirmation)
        assertTrue(off.confirmation!!.onConfirm().success)
        // La PC simulada no sabe abrir programas: se avisa sin mandar.
        val app = say("abrí Photoshop")
        assertTrue(!app.success && app.response.contains("todavía no sabe"))
        assertTrue(orders.orders.value.any { it.intent == "SET_VOLUME" && it.status == "success" })
        link.unpair()
        link.close()
    }

    private class CountingMedia : MediaControl {
        var calls = 0
        override suspend fun perform(action: MediaAction, query: String?, app: String?): MediaActionResult {
            calls++
            return MediaActionResult.Done(app)
        }
    }

    /** En el teléfono Lucy sólo informa: las acciones nunca se hacen en el teléfono. */
    @Test
    fun `lucy no hace acciones en el telefono`() = runBlocking {
        val link = PhoneLink(MemStore(), SoftwareIdentity(), { }, relayUrl = null)
        val media = CountingMedia()
        val memory = InMemoryStore()
        val local = DefaultCommandExecutor(media, NoVolume, memory = memory)
        val songs = object : com.lucyremota.nucleo.skills.SongCatalog {
            override suspend fun topSongs(artist: String, limit: Int) = listOf(
                com.lucyremota.nucleo.skills.Song("In the End", "Linkin Park"), com.lucyremota.nucleo.skills.Song("Numb", "Linkin Park"),
            )
            override suspend fun topSongsIfArtist(query: String, limit: Int) = topSongs(query, limit)
        }
        val exec = RemoteExecutor(link, local, OrderLog(), { "prueba" }, prefs = memory, songs = songs, songChoices = { true })

        // Mensajes y alarmas: no se hacen en el teléfono.
        val msg = exec.execute(CommandIntent.SendMessage("notas", "hola"))
        assertTrue(!msg.success && msg.response == RemoteExecutor.ONLY_PC)
        val alarm = exec.execute(CommandIntent.Skill("alarma", "crear", mapOf("hora" to "7")))
        assertEquals(RemoteExecutor.ONLY_PC, alarm.response)
        // «Vamos a usar YouTube Music»: es el servicio de la PC, sin buscar apps del teléfono.
        val yt = exec.execute(CommandIntent.Remember(com.lucyremota.nucleo.memory.MemoryKeys.MUSIC_APP, "yt music"))
        assertEquals("youtube_music", memory.get(MusicServices.KEY))
        assertTrue(yt.success)
        // «Poné Arjona» (sólo el nombre): también ofrece las opciones.
        val bare = exec.execute(CommandIntent.PlayMusic("arjona"))
        assertEquals("De Linkin Park tengo: 1, In the End; 2, Numb. ¿Cuál querés?", bare.followUp?.question)
        // Música de un artista: ofrece las opciones (después la elegida va a la PC).
        val asked = exec.execute(CommandIntent.PlayMusic("linkin park", artist = true))
        assertEquals("De Linkin Park tengo: 1, In the End; 2, Numb. ¿Cuál querés?", asked.followUp?.question)
        assertEquals(0, media.calls)
        link.close()
    }
}
