package com.sara.core.skills

import com.sara.core.ai.PlannerSupport
import com.sara.core.execution.DefaultCommandExecutor
import com.sara.core.execution.MediaAction
import com.sara.core.execution.MediaActionResult
import com.sara.core.execution.MediaControl
import com.sara.core.execution.VolumeControl
import com.sara.core.execution.VolumeState
import com.sara.core.interpreter.CompositeCommandInterpreter
import com.sara.core.interpreter.RuleBasedCommandInterpreter
import com.sara.core.memory.InMemoryStore
import com.sara.core.memory.MemoryKeys
import com.sara.core.model.CommandIntent
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Errores vistos en los registros reales de Sara y Lucy (04 y 05/12). */
class RegistrosTest {

    @Test
    fun `una palabra suelta (ruido de la radio) no va a la IA`() = runBlocking {
        val interpreter = CompositeCommandInterpreter(RuleBasedCommandInterpreter(), plannerAvailable = { true }, aiAvailable = { true })
        assertFalse(interpreter.interpret("emisora").intent is CommandIntent.Plan)
        assertFalse(interpreter.interpret("conéctate").intent is CommandIntent.Plan)
        // Un pedido de verdad sí.
        assertTrue(interpreter.interpret("Mariposa traicionera de Maná").intent is CommandIntent.Plan)
    }

    @Test
    fun `la IA no ejecuta dos veces la misma accion en un pedido`() = runBlocking {
        var runs = 0
        val skill = object : Skill {
            override val id = "musica"
            override val description = "test"
            override val actions = listOf(SkillAction("poner", "test", listOf(Param("busqueda", ParamType.STRING, "q"))))
            override suspend fun run(action: String, args: Map<String, String>): SkillResult { runs++; return SkillResult.Done("Sonando") }
        }
        val support = PlannerSupport({ SkillRegistry(listOf(skill)) }, InMemoryStore())
        support.beginTurn()
        val call = PlannerSupport.Call("1", "musica__poner", mapOf("busqueda" to "Mariposa traicionera"))
        support.run(call)
        val second = support.run(call.copy(id = "2"))
        assertEquals(1, runs)
        assertTrue(second.first.startsWith("YA SE HIZO"))
        support.beginTurn()
        support.run(call)
        assertEquals(2, runs)
    }

    @Test
    fun `la app preferida se pasa aparte de la pedida`() = runBlocking {
        var got: Triple<String?, String?, String?>? = null
        val media = object : MediaControl {
            override suspend fun perform(action: MediaAction, query: String?, app: String?) = MediaActionResult.Done(app)
            override suspend fun play(query: String?, app: String?, preferred: String?): MediaActionResult {
                got = Triple(query, app, preferred); return MediaActionResult.Done(preferred)
            }
        }
        val volume = object : VolumeControl {
            override fun state() = VolumeState(5, 0, 15, false, false)
            override fun setIndex(index: Int) = true
            override fun setMuted(muted: Boolean) = true
        }
        val memory = InMemoryStore().apply { put(MemoryKeys.MUSIC_APP, "BitChord") }
        val executor = DefaultCommandExecutor(media, volume, memory = memory)
        executor.execute(CommandIntent.PlayMusic("linkin park"))
        assertEquals(Triple("linkin park", null, "BitChord"), got)
        executor.execute(CommandIntent.PlayMusic("queen", "spotify"))
        assertEquals(Triple("queen", "spotify", "BitChord"), got)
    }

    @Test
    fun `la hora se dice bien a la una y a las trece`() {
        assertEquals("Es la 1 y 5.", com.sara.core.memory.SmallTalk.spokenTime(1, 5))
        assertEquals("Son las 13 y 28.", com.sara.core.memory.SmallTalk.spokenTime(13, 28))
    }
}
