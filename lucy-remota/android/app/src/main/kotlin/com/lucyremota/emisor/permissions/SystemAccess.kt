package com.lucyremota.emisor.permissions

import android.Manifest
import android.content.ComponentName
import android.content.Context
import android.content.pm.PackageManager
import android.provider.Settings
import com.lucyremota.emisor.apps.SaraAccessibilityService
import com.lucyremota.emisor.media.SaraNotificationListener

/**
 * Acceso total al sistema. Con el permiso «WRITE_SECURE_SETTINGS» (se da una sola vez desde una
 * PC por USB, con el botón de Lucy PC o con adb), la app se vuelve a prender sola la Accesibilidad
 * y el acceso a notificaciones cuando el teléfono los apaga (Xiaomi/POCO lo hace al actualizar).
 */
object SystemAccess {
    /** Lo que hay que correr en la PC (el botón de Lucy PC lo hace solo). */
    fun adbCommand(context: Context) = "adb shell pm grant ${context.packageName} android.permission.WRITE_SECURE_SETTINGS"

    fun canWriteSecure(context: Context): Boolean =
        context.checkSelfPermission(Manifest.permission.WRITE_SECURE_SETTINGS) == PackageManager.PERMISSION_GRANTED

    /** Prende lo que falte. Devuelve qué cosas volvió a prender (para el registro). */
    fun heal(context: Context): List<String> {
        if (!canWriteSecure(context)) return emptyList()
        val fixed = mutableListOf<String>()
        runCatching {
            if (addComponent(context, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES, ComponentName(context, SaraAccessibilityService::class.java))) {
                Settings.Secure.putString(context.contentResolver, Settings.Secure.ACCESSIBILITY_ENABLED, "1")
                fixed += "Accesibilidad"
            }
        }
        runCatching {
            if (addComponent(context, "enabled_notification_listeners", ComponentName(context, SaraNotificationListener::class.java))) fixed += "acceso a notificaciones"
        }
        return fixed
    }

    /** Agrega el componente a la lista del sistema si no está. true = lo agregó. */
    private fun addComponent(context: Context, key: String, component: ComponentName): Boolean {
        val resolver = context.contentResolver
        val current = Settings.Secure.getString(resolver, key).orEmpty()
        val parts = current.split(':').map { it.trim() }.filter { it.isNotEmpty() }
        val flat = component.flattenToString()
        val short = component.flattenToShortString()
        if (parts.any { it == flat || it == short }) return false
        return Settings.Secure.putString(resolver, key, (parts + flat).joinToString(":"))
    }
}
