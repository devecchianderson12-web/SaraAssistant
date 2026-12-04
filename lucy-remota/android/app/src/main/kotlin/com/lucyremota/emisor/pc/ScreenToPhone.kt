package com.lucyremota.emisor.pc

import android.content.ContentValues
import android.content.Context
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import com.lucyremota.nucleo.ai.VisionAssistant
import com.lucyremota.remoto.RemoteExecutor
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** La pantalla de la PC en el teléfono: la mira la IA («¿qué hay en mi pantalla?») o se guarda en la galería. */
class ScreenToPhone(private val context: Context, private val vision: VisionAssistant) : RemoteExecutor.ScreenHandler {

    override suspend fun describe(image: ByteArray, mime: String, question: String): String {
        if (!vision.isAvailable()) {
            save(image, mime)
            return "Para describirte la pantalla necesito la IA activada. Igual te la guardé en la galería."
        }
        return vision.see(image, mime, question)
    }

    override suspend fun save(image: ByteArray, mime: String): String = withContext(Dispatchers.IO) {
        val name = "Pantalla ${SimpleDateFormat("yyyy-MM-dd HH.mm.ss", Locale.ROOT).format(Date())}.jpg"
        runCatching {
            if (Build.VERSION.SDK_INT >= 29) {
                val values = ContentValues().apply {
                    put(MediaStore.Images.Media.DISPLAY_NAME, name)
                    put(MediaStore.Images.Media.MIME_TYPE, mime)
                    put(MediaStore.Images.Media.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/Lucy Remota")
                }
                val uri = context.contentResolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values) ?: error("sin lugar")
                context.contentResolver.openOutputStream(uri)?.use { it.write(image) } ?: error("sin lugar")
                "Listo, te guardé la pantalla de la computadora en la galería, en la carpeta Lucy Remota."
            } else {
                val dir = File(context.getExternalFilesDir(Environment.DIRECTORY_PICTURES), "Lucy Remota").apply { mkdirs() }
                File(dir, name).writeBytes(image)
                "Listo, te guardé la pantalla de la computadora."
            }
        }.getOrElse { "No pude guardar la imagen en el teléfono." }
    }
}
