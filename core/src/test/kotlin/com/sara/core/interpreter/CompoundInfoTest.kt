package com.sara.core.interpreter

import com.sara.core.model.CommandIntent
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** «Decime la hora, el clima y bloqueá la pantalla»: las tres cosas, en orden. */
class CompoundInfoTest {

    private fun steps(text: String) = (splitCompoundWith(text)?.intent as? CommandIntent.Sequence)?.steps

    @Test
    fun horaClimaYBloquear() {
        listOf(
            "decime la hora, el clima y bloqueá la pantalla",
            "decime la hora el clima y bloquea la pantalla",
            "qué hora es, cómo está el clima y bloqueá la pantalla",
            "Sara dime la hora y el clima y bloquea la pantalla",
        ).forEach { text ->
            val s = steps(text)
            assertEquals(text, 3, s?.size)
            assertTrue(text, s!![0] is CommandIntent.Chat)
            assertEquals(text, "clima", (s[1] as CommandIntent.Skill).skill)
            assertEquals(text, "bloquear", (s[2] as CommandIntent.Skill).action)
        }
    }

    @Test
    fun horaSueltaYClima() {
        val s = steps("la hora y el clima")
        assertEquals(2, s?.size)
        assertEquals(CommandIntent.Chat("qué hora es"), s!![0])
    }

    @Test
    fun saludoNoSeParte() {
        assertNull(splitCompoundWith("hola, cómo estás"))
    }
}

class WeatherPlaceTest {
    private fun place(text: String) = (com.sara.core.skills.SkillParser.parse(text) as? CommandIntent.Skill)?.args?.get("lugar")

    @Test
    fun artigasConSegundaPregunta() {
        assertEquals("Artigas", place("Qué tiempo está haciendo en ortiga Así que tiempo va a ser para mañana"))
        assertEquals("Artigas", place("cómo está el clima en Artigas"))
        assertEquals("Mar del Plata", place("cómo está el clima en Mar del Plata mañana"))
    }
}
