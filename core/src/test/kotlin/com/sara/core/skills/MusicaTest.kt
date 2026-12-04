package com.sara.core.skills

import com.sara.core.interpreter.RuleBasedCommandInterpreter
import com.sara.core.model.CommandIntent
import org.junit.Assert.assertEquals
import org.junit.Test

class MusicaTest {
    private fun intentOf(text: String) = RuleBasedCommandInterpreter().interpretNow(text).intent

    @Test
    fun `saca el relleno de lo que hay que buscar`() {
        assertEquals(CommandIntent.PlayMusic("arjona"), intentOf("pone alguna música de Arjona"))
        assertEquals(CommandIntent.PlayMusic(null, null), intentOf("poné una música"))
        assertEquals(CommandIntent.PlayMusic("bachi"), intentOf("ponele poner música poner algo de bachi"))
        assertEquals(CommandIntent.PlayMusic("queen", "spotify"), intentOf("puedes poner algún tema de Queen en Spotify"))
    }
}
