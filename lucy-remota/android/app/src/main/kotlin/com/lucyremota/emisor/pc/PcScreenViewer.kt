package com.lucyremota.emisor.pc

import android.content.Context
import android.content.Intent
import android.net.Uri
import com.lucyremota.emisor.apps.ActivityStarter
import com.lucyremota.emisor.apps.StartOutcome
import com.lucyremota.remoto.RemoteExecutor

/** «Lucy, mostrame la PC»: DualScreen si está instalado; si no, la pantalla en vivo de Lucy. */
class PcScreenViewer(private val context: Context, private val starter: ActivityStarter) : RemoteExecutor.ScreenViewer {

    override fun hasDualScreen(): Boolean =
        runCatching { context.packageManager.getPackageInfo(DUALSCREEN, 0); true }.getOrDefault(false)

    override fun openDualScreen(pcName: String, alias: String?): Boolean {
        val uri = Uri.parse("dualscreen://view").buildUpon().apply {
            if (pcName.isNotBlank()) appendQueryParameter("name", pcName)
            if (!alias.isNullOrBlank()) appendQueryParameter("alias", alias)
        }.build()
        val intent = Intent(Intent.ACTION_VIEW, uri).setPackage(DUALSCREEN)
        if (intent.resolveActivity(context.packageManager) == null) return false // DualScreen viejo, sin este enlace
        return starter.start(intent, "DualScreen") !is StartOutcome.Failed
    }

    override fun openBuiltIn(): Boolean = starter.start(RemoteScreenActivity.intent(context), "la pantalla de la compu") is StartOutcome.Started

    companion object { const val DUALSCREEN = "com.dualscreen.app" }
}
