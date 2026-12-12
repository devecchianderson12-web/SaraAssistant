package com.lucyremota.emisor.pc

import android.content.Context
import android.content.Intent
import android.net.Uri
import com.lucyremota.emisor.apps.ActivityStarter
import com.lucyremota.emisor.container
import com.lucyremota.remoto.RemoteExecutor
import com.lucyremota.remoto.RemoteExecutor.ScreenViewer.Opened
import kotlinx.coroutines.delay

/**
 * «Lucy, mostrame la PC»: DualScreen del teléfono (si la PC lo tiene corriendo) o la pantalla en vivo
 * de Lucy. Se abre siempre a través de [RemoteScreenActivity], que confirma que de verdad apareció:
 * algunos teléfonos (Xiaomi) bloquean en silencio abrir pantallas desde segundo plano.
 */
class PcScreenViewer(private val context: Context, private val starter: ActivityStarter) : RemoteExecutor.ScreenViewer {

    private fun log(msg: String) = context.container.logger.d("Pantalla", msg)

    override fun note(msg: String) = log(msg)

    override fun hasDualScreen(): Boolean =
        runCatching { context.packageManager.getPackageInfo(DUALSCREEN, 0); true }.getOrDefault(false)

    override suspend fun openDualScreen(pcName: String, alias: String?): Opened {
        val uri = Uri.parse("dualscreen://view").buildUpon().apply {
            if (pcName.isNotBlank()) appendQueryParameter("name", pcName)
            if (!alias.isNullOrBlank()) appendQueryParameter("alias", alias)
        }.build()
        if (Intent(Intent.ACTION_VIEW, uri).setPackage(DUALSCREEN).resolveActivity(context.packageManager) == null) {
            log("DualScreen del teléfono es viejo (sin el enlace): uso la pantalla de Lucy")
            return Opened.UNAVAILABLE
        }
        log("Abro DualScreen del teléfono para «$pcName»" + (alias?.let { " (en DualScreen: «$it»)" } ?: ""))
        return open(RemoteScreenActivity.forward(context, uri), "DualScreen")
    }

    override suspend fun openBuiltIn(): Opened {
        log("Abro la pantalla en vivo de Lucy")
        return open(RemoteScreenActivity.intent(context), "la pantalla de la compu")
    }

    /**
     * Siempre se intenta abrir (antes se salteaba si Lucy «no parecía» estar en primer plano, y con la
     * esfera de voz arriba eso fallaba). Después se comprueba que de verdad apareció; si no, aviso para tocar.
     */
    private suspend fun open(intent: Intent, label: String): Opened {
        val before = System.currentTimeMillis()
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        val tried = runCatching { context.startActivity(intent) }
        tried.exceptionOrNull()?.let { log("No se pudo abrir: ${it.message}") }
        if (tried.isSuccess) {
            repeat(30) {
                if (RemoteScreenActivity.shownAt >= before) { log("Se abrió en ${System.currentTimeMillis() - before} ms"); return Opened.OPENED }
                delay(100)
            }
            log("El teléfono no dejó abrirla en 3 s (Xiaomi: falta «Mostrar ventanas emergentes en segundo plano»): dejé un aviso para tocar")
        }
        starter.postTapToOpen(intent, label)
        return Opened.NEEDS_TAP
    }

    companion object { const val DUALSCREEN = "com.dualscreen.app" }
}
