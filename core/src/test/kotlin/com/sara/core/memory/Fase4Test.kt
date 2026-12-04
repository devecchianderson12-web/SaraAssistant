package com.sara.core.memory

import com.sara.core.model.CommandIntent
import org.junit.Test
import org.junit.Assert.assertEquals

class Fase4Test {
    @Test
    fun `crear un protocolo hablando`() {
        val r = MemoryParser.parse("Sara, creá el protocolo noche: silenciá el teléfono y apagá la compu")
        assertEquals(CommandIntent.Remember(MemoryKeys.routineKey("protocolo noche"), "silenciá el teléfono y apagá la compu"), r)
    }

    @Test
    fun `recordar donde estacione`() {
        val r = MemoryParser.parse("acordate que estacioné en el piso 3") as CommandIntent.Remember
        assertEquals("estacioné en el piso 3", r.value)
    }
}
