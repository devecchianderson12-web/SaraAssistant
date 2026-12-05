package com.sara.core.util

import org.junit.After
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Un segundo llamado seguido sólo cuenta si fue suelto y suena al nombre (datos reales de la CI). */
class InsistirTest {
    @After fun reset() { WakeWordTuning.profile = WakeWordProfile.SARA }

    @Test fun `sara mal oida cuenta, canciones no`() {
        assertTrue(WakeWordTuning.isolatedCall("cara"))
        assertTrue(WakeWordTuning.isolatedCall("sala"))
        assertFalse(WakeWordTuning.isolatedCall("ahora sí"))
        assertFalse(WakeWordTuning.isolatedCall("la música"))
        assertFalse(WakeWordTuning.isolatedCall("estamos cambiando la cara"))
    }

    @Test fun `lucy mal oida cuenta, canciones no`() {
        WakeWordTuning.profile = WakeWordProfile.LUCY
        assertTrue(WakeWordTuning.isolatedCall("luz"))
        assertTrue(WakeWordTuning.isolatedCall("luz y"))
        assertFalse(WakeWordTuning.isolatedCall("su city"))
        assertFalse(WakeWordTuning.isolatedCall("las luces"))
        assertFalse(WakeWordTuning.isolatedCall("las"))
        assertFalse(WakeWordTuning.isolatedCall("la playa"))
    }
}
