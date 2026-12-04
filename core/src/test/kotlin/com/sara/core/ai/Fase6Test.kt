package com.sara.core.ai

import com.sara.core.model.CommandIntent
import com.sara.core.skills.SkillParser
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class Fase6Test {
    private fun skill(text: String) = SkillParser.parse(text)

    @Test
    fun `entiende el modo interprete`() {
        assertEquals(CommandIntent.Skill(Interpreter.SKILL, "iniciar", mapOf("idioma" to "ingles")), skill("modo intérprete al inglés"))
        assertEquals("portugues", skill("activá el modo traductor al portugués")?.args?.get("idioma"))
        assertEquals("ingles", skill("modo intérprete")?.args?.get("idioma"))
        assertEquals("italiano", skill("traducime todo al italiano")?.args?.get("idioma"))
        assertEquals("frances", skill("Lucy, modo intérprete en francés")?.args?.get("idioma"))
    }

    @Test
    fun `bluetooth cortado con «y» al final no busca un dispositivo «y»`() {
        assertEquals(CommandIntent.Skill("dispositivo", "bluetooth", mapOf("estado" to "conectar")), skill("conéctate al bluetooth y"))
        assertEquals("Auto", skill("conectate al Auto y")?.args?.get("dispositivo"))
        assertEquals("Gol G3", skill("conectate al Gol G3")?.args?.get("dispositivo"))
    }

    @Test
    fun `entiende la camara sin confundir la pantalla de la compu`() {
        assertEquals("camara", skill("¿Qué estoy viendo?")?.skill)
        assertEquals("camara", skill("Sara, ¿qué es esto?")?.skill)
        assertEquals("camara", skill("leeme el cartel")?.skill)
        assertEquals("camara", skill("¿qué tengo adelante?")?.skill)
        assertTrue(skill("qué estoy viendo en la compu")?.skill != "camara")
    }

    @Test
    fun `el interprete traduce en el otro idioma hasta que digas listo`() = runTest {
        val translator = object : Translator {
            override fun isAvailable() = true
            override suspend fun translate(text: String, language: String) = "[$language] $text"
        }
        val first = Interpreter.start(translator, "ingles").followUp!!
        assertTrue(first.endless)
        val next = first.onAnswer("hola, ¿dónde queda la estación?").followUp!!
        assertEquals("[inglés] hola, ¿dónde queda la estación?", next.question)
        assertEquals("en-US", next.language)
        val end = next.onAnswer("listo")
        assertNull(end.followUp)
        assertTrue(end.response.contains("salgo"))
    }

    @Test
    fun `sin ia avisa en vez de entrar al modo`() {
        val off = object : Translator {
            override fun isAvailable() = false
            override suspend fun translate(text: String, language: String): String? = null
        }
        assertNull(Interpreter.start(off, "ingles").followUp)
        assertNull(Interpreter.start(null, "ingles").followUp)
    }
}
