package com.sara.core.memory

import com.sara.core.execution.AppLaunchResult
import com.sara.core.execution.AppLauncher
import com.sara.core.execution.DefaultCommandExecutor
import com.sara.core.execution.MediaAction
import com.sara.core.execution.MediaActionResult
import com.sara.core.execution.MediaControl
import com.sara.core.execution.VolumeControl
import com.sara.core.execution.VolumeState
import com.sara.core.interpreter.CompositeCommandInterpreter
import com.sara.core.interpreter.RuleBasedCommandInterpreter
import com.sara.core.model.CommandIntent
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

class MemoryTest {
    private fun intentOf(text: String) = RuleBasedCommandInterpreter().interpretNow(text).intent

    @Test
    fun `aprende la app de musica`() {
        val bitchord = CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Bitchord")
        assertEquals(bitchord, intentOf("Sara, cada que te pida que pongas música quiero que ejecutes la aplicación de bitchord"))
        assertEquals(bitchord, intentOf("cada vez que te pida música abrí BitChord"))
        assertEquals(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Spotify"), intentOf("de ahora en más usá Spotify para la música"))
        assertEquals(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Youtube Music"), intentOf("cambiá la app de música a YouTube Music"))
        assertEquals(CommandIntent.Forget(MemoryKeys.MUSIC_APP), intentOf("olvidate de la app de música"))
        assertEquals(CommandIntent.Forget(MemoryKeys.MUSIC_APP), intentOf("volvé a la app de música por defecto"))
    }

    @Test
    fun `rutinas y datos`() {
        assertEquals(
            CommandIntent.Remember(MemoryKeys.routineKey("buenas noches"), "sacá la música y cerrá las apps"),
            intentOf("cuando te diga buenas noches, hacé sacá la música y cerrá las apps"),
        )
        assertTrue(intentOf("acordate que mi color favorito es el azul") is CommandIntent.Remember)
        assertEquals(CommandIntent.RecallMemory, intentOf("¿qué recordás?"))
        // Lo de siempre sigue funcionando.
        assertEquals(CommandIntent.PlayMusic(null, null), intentOf("poné algo de música"))
        assertEquals(CommandIntent.CloseBackgroundApps, intentOf("borrá todo"))
    }

    @Test
    fun `charla local`() {
        val now = LocalDateTime.of(2026, 11, 17, 9, 5)
        assertEquals("Son las 9 y 5.", SmallTalk.answer("¿qué hora es?", now))
        assertEquals("Es la 1 y media.", SmallTalk.spokenTime(1, 30))
        assertEquals("Hoy es martes 17 de noviembre.", SmallTalk.answer("qué día es hoy", now))
        assertEquals("Muy bien, ¿y vos?", SmallTalk.answer("¿Cómo estás?"))
        assertNull(SmallTalk.answer("¿qué tiempo hace en Córdoba?"))
        assertEquals(CommandIntent.Chat("¿Cómo estás?"), intentOf("¿Cómo estás?"))
    }

    @Test
    fun `whatsapp a un grupo`() {
        assertEquals(
            CommandIntent.SendMessage("notas", "Hola", group = true),
            intentOf("sara, envia un mensaje al grupo que dice \"notas\" en mi whatsapp en el cual solo estoy yo que diga \"hola\""),
        )
        assertEquals(
            CommandIntent.SendMessage("familia", "Ya llego", group = true),
            intentOf("mandá un mensaje al grupo familia que diga ya llego"),
        )
    }

    private class FakeMedia : MediaControl {
        var lastApp: String? = null
        override suspend fun perform(action: MediaAction, query: String?, app: String?): MediaActionResult {
            lastApp = app
            return MediaActionResult.Done(app)
        }
    }

    private object NoVolume : VolumeControl {
        override fun state() = VolumeState(1, 0, 15)
        override fun setIndex(index: Int) = true
        override fun setMuted(muted: Boolean) = true
    }

    private object Apps : AppLauncher {
        override suspend fun open(name: String) = AppLaunchResult.Opened(name, false)
        override suspend fun findLabel(name: String) = if (name.lowercase() == "bitchord") "BitChord" else null
    }

    private class FakeAi(private val available: Boolean) : ConversationalAssistant {
        override fun isAvailable() = available
        override suspend fun reply(text: String) = "Hace 20 grados."
    }

    @Test
    fun `usa la app guardada y la puede cambiar`() = runBlocking {
        val memory = InMemoryStore()
        val media = FakeMedia()
        val executor = DefaultCommandExecutor(media, NoVolume, apps = Apps, memory = memory)

        assertEquals("Listo, la música en BitChord.", executor.execute(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Bitchord")).response)
        executor.execute(CommandIntent.PlayMusic())
        assertEquals("BitChord", media.lastApp)
        // Una app pedida explícitamente gana.
        executor.execute(CommandIntent.PlayMusic(null, "spotify"))
        assertEquals("spotify", media.lastApp)

        assertFalse(executor.execute(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Inexistente")).success)
        assertEquals("BitChord", memory.get(MemoryKeys.MUSIC_APP))

        executor.execute(CommandIntent.Forget(MemoryKeys.MUSIC_APP))
        executor.execute(CommandIntent.PlayMusic())
        assertNull(media.lastApp)
    }

    @Test
    fun `rutina guardada se ejecuta y la ia responde preguntas`() = runBlocking {
        val memory = InMemoryStore()
        memory.put(MemoryKeys.routineKey("buenas noches"), "sacá la música")
        val interpreter = CompositeCommandInterpreter(RuleBasedCommandInterpreter(), memory = memory, aiAvailable = { true })
        assertEquals(CommandIntent.StopMusic, interpreter.interpret("Buenas noches").intent)
        assertEquals(CommandIntent.Chat("¿quién ganó el partido?"), interpreter.interpret("¿quién ganó el partido?").intent)

        val withAi = DefaultCommandExecutor(FakeMedia(), NoVolume, assistant = FakeAi(true))
        assertEquals("Hace 20 grados.", withAi.execute(CommandIntent.Chat("¿qué tiempo hace?")).response)
        val noAi = DefaultCommandExecutor(FakeMedia(), NoVolume, assistant = FakeAi(false))
        assertFalse(noAi.execute(CommandIntent.Chat("¿qué tiempo hace?")).success)
        assertEquals("Muy bien, ¿y vos?", noAi.execute(CommandIntent.Chat("¿cómo estás?")).response)
    }

    @Test
    fun `casos del telefono`() = runBlocking {
        // «Qué puedes hacer» (el reconocedor escribe con «tú»).
        assertEquals("Música, volumen, apps, WhatsApp y preguntas.", SmallTalk.answer("y Qué puedes hacer"))
        // Pedido sin texto: Sara pregunta qué decir.
        assertEquals(
            CommandIntent.SendMessage("notas", "", group = true),
            intentOf("puedes enviar los mensajes al grupo de notas de WhatsApp"),
        )
        // Pregunta sin IA configurada: no es «no te entendí», es «falta la clave».
        val noAi = CompositeCommandInterpreter(RuleBasedCommandInterpreter(), aiAvailable = { false })
        // El clima ahora lo resuelve la habilidad local (rápida); otras preguntas van a la IA.
        assertEquals(CommandIntent.Skill("clima", "consultar", mapOf("dia" to "hoy")), noAi.interpret("cómo está el clima").intent)
        assertEquals(CommandIntent.Chat("quién ganó el partido"), noAi.interpret("quién ganó el partido").intent)
        assertTrue(noAi.interpret("blablá").intent is CommandIntent.Unknown)
        val result = DefaultCommandExecutor(FakeMedia(), NoVolume, assistant = FakeAi(false)).execute(CommandIntent.Chat("cómo está el clima"))
        assertEquals(com.sara.core.model.PermissionKind.AI_KEY, result.needsPermission)
    }

    @Test
    fun `pregunta que decir y despues manda`() = runBlocking {
        val messenger = object : com.sara.core.execution.Messenger {
            var sent: String? = null
            override suspend fun prepare(contact: String, group: Boolean) =
                com.sara.core.execution.MessagePrepareResult.Found(com.sara.core.execution.MessageContact("Notas", "buscar"))
            override suspend fun send(contact: com.sara.core.execution.MessageContact, message: String): com.sara.core.execution.MessageSendResult {
                sent = message
                return com.sara.core.execution.MessageSendResult.Sent
            }
        }
        val executor = DefaultCommandExecutor(FakeMedia(), NoVolume, messenger = messenger, confirmMessages = { false })
        val first = executor.execute(CommandIntent.SendMessage("notas", "", group = true))
        assertEquals("¿Qué le digo?", first.followUp?.question)
        val done = first.followUp!!.onAnswer("hola")
        assertEquals("Hola", messenger.sent)
        assertTrue(done.success)
    }

    private object InstalledApps : AppLauncher {
        override suspend fun open(name: String) = AppLaunchResult.Opened(name, false)
        override suspend fun findLabel(name: String): String? = null
        override suspend fun installedApps() = listOf(
            com.sara.core.apps.InstalledApp("BitChord", "bit.chord"),
            com.sara.core.apps.InstalledApp("YouTube Music", "yt.music"),
            com.sara.core.apps.InstalledApp("YouTube", "yt"),
            com.sara.core.apps.InstalledApp("Calculadora", "calc"),
        )
        override suspend fun musicApps() = setOf("bit.chord", "yt.music")
    }

    @Test
    fun `elegir la app de musica con como`() {
        assertEquals(
            CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Bitchord"),
            intentOf("Sara, quiero usar bitchord como buscador predeterminado de música"),
        )
        assertEquals(
            CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Yt Music"),
            intentOf("Sara, vamos a usar yt music como buscador de música a partir de ahora"),
        )
        assertEquals(
            CommandIntent.Remember(MemoryKeys.MUSIC_APP, "Bichos"),
            intentOf("quiero usar bichos como buscador predeterminado de musica"),
        )
    }

    @Test
    fun `nombre mal entendido pregunta antes de cambiar`() = runBlocking {
        val memory = InMemoryStore()
        memory.put(MemoryKeys.MUSIC_APP, "BitChord")
        val executor = DefaultCommandExecutor(FakeMedia(), NoVolume, apps = InstalledApps, memory = memory)

        // «yt music» es YouTube Music: se cambia sólo porque el usuario lo pidió.
        val yt = executor.execute(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "yt music"))
        assertEquals("Listo, la música en YouTube Music.", yt.response)
        assertEquals("YouTube Music", memory.get(MemoryKeys.MUSIC_APP))

        // «bichos» (BitChord mal oído): pregunta y no cambia nada hasta el sí.
        val bichos = executor.execute(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "bichos"))
        assertEquals("¿Te referís a BitChord?", bichos.confirmation?.question)
        assertEquals("YouTube Music", memory.get(MemoryKeys.MUSIC_APP))
        assertEquals("Listo, la música en BitChord.", bichos.confirmation!!.onConfirm().response)
        assertEquals("BitChord", memory.get(MemoryKeys.MUSIC_APP))

        // Algo que no se parece a nada: no cambia.
        assertFalse(executor.execute(CommandIntent.Remember(MemoryKeys.MUSIC_APP, "zzzz")).success)
        assertEquals("BitChord", memory.get(MemoryKeys.MUSIC_APP))
    }

    @Test
    fun `abrir app mal entendida ofrece la parecida`() = runBlocking {
        val launcher = object : AppLauncher {
            override suspend fun open(name: String) =
                if (name == "BitChord") AppLaunchResult.Opened(name, false) else AppLaunchResult.NotFound(name)
            override suspend fun installedApps() = InstalledApps.installedApps()
        }
        val executor = DefaultCommandExecutor(FakeMedia(), NoVolume, apps = launcher)
        val result = executor.execute(CommandIntent.OpenApp("bichos"))
        assertEquals("¿Te referís a BitChord?", result.confirmation?.question)
        assertTrue(result.confirmation!!.onConfirm().success)
    }
}
