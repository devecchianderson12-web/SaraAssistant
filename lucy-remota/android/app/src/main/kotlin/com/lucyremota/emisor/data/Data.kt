package com.lucyremota.emisor.data

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import android.util.Log
import com.lucyremota.nucleo.assistant.CommandHistory
import com.lucyremota.nucleo.engine.ConnectivityStatus
import com.lucyremota.nucleo.model.HistoryEntry
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * Credenciales cifradas con una clave AES-GCM del Android Keystore (la clave nunca sale del
 * hardware seguro). Las claves de API las carga el usuario en Ajustes: nunca están en el código.
 */
class SecretStore(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("lucy_secrets", Context.MODE_PRIVATE)
    private val _version = MutableStateFlow(0)

    /** Cambia cada vez que se modifica un secreto (para refrescar la UI). */
    val version: StateFlow<Int> = _version.asStateFlow()

    fun get(name: String): String? {
        val stored = prefs.getString(name, null) ?: return null
        return runCatching {
            val bytes = Base64.decode(stored, Base64.NO_WRAP)
            val iv = bytes.copyOfRange(0, IV_SIZE)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            String(cipher.doFinal(bytes, IV_SIZE, bytes.size - IV_SIZE), Charsets.UTF_8)
        }.getOrNull()
    }

    fun has(name: String) = !get(name).isNullOrBlank()

    fun put(name: String, value: String?) {
        if (value.isNullOrBlank()) {
            prefs.edit().remove(name).apply()
        } else {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.ENCRYPT_MODE, key())
            val encrypted = cipher.iv + cipher.doFinal(value.trim().toByteArray(Charsets.UTF_8))
            prefs.edit().putString(name, Base64.encodeToString(encrypted, Base64.NO_WRAP)).apply()
        }
        _version.value++
    }

    private fun key(): SecretKey {
        val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (keyStore.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    companion object {
        const val AZURE_KEY = "azure_speech_key"
        const val PORCUPINE_ACCESS_KEY = "porcupine_access_key"
        const val ANTHROPIC_KEY = "anthropic_api_key"
        const val GEMINI_KEY = "gemini_api_key"
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val ALIAS = "lucy_secrets_v1"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val IV_SIZE = 12
    }
}

class ConnectivityMonitor(context: Context) : ConnectivityStatus {
    private val manager = context.applicationContext.getSystemService(ConnectivityManager::class.java)

    override fun isOnline(): Boolean {
        val caps = manager?.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
            caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
    }
}

/**
 * Log del sistema + registro para la pantalla de diagnóstico. Se guarda también en un archivo
 * privado («registro.txt», sólo texto de lo que hace la app, nunca audio) para que sobreviva a un
 * cierre y se pueda compartir con «Compartir registro».
 */
class DiagnosticsLog(context: Context? = null) : SaraLogger {
    private val _lines = MutableStateFlow<List<String>>(emptyList())
    val lines: StateFlow<List<String>> = _lines.asStateFlow()
    private val format = SimpleDateFormat("dd/MM HH:mm:ss", Locale.ROOT)
    val file: File? = context?.let { File(it.filesDir, "registro.txt") }

    init {
        file?.let { f ->
            runCatching { if (f.exists()) _lines.value = f.readLines().takeLast(150) }
        }
    }

    override fun d(tag: String, message: String) {
        Log.d("Lucy/$tag", message)
        append("· $tag: $message")
    }

    override fun w(tag: String, message: String, error: Throwable?) {
        Log.w("Lucy/$tag", message, error)
        append("! $tag: $message" + (error?.let { " (${it.javaClass.simpleName}: ${it.message})" } ?: ""))
    }

    @Synchronized
    private fun append(line: String) {
        val stamped = "${format.format(Date())} $line"
        _lines.value = (_lines.value + stamped).takeLast(150)
        file?.let { f ->
            runCatching {
                f.appendText(stamped + "\n")
                // Hasta ~300 KB: se queda con la mitad más nueva.
                if (f.length() > 300_000) f.writeText(f.readLines().takeLast(1500).joinToString("\n", postfix = "\n"))
            }
        }
    }

    /** Todo el registro guardado (para compartir). */
    fun fullText(): String = file?.takeIf { it.exists() }?.let { runCatching { it.readText() }.getOrNull() } ?: _lines.value.joinToString("\n")

    fun clear() {
        _lines.value = emptyList()
        file?.let { runCatching { it.delete() } }
    }
}

/**
 * Historial mínimo: sólo texto (nunca audio), máximo [MAX_ENTRIES] entradas, en almacenamiento
 * privado de la app. Se puede desactivar y borrar desde Privacidad.
 */
class FileCommandHistory(context: Context, private val enabled: () -> Boolean) : CommandHistory {
    private val file = File(context.filesDir, "history.json")
    private val mutex = Mutex()
    private val _entries = MutableStateFlow<List<HistoryEntry>>(emptyList())
    val entries: StateFlow<List<HistoryEntry>> = _entries.asStateFlow()

    suspend fun load() = mutex.withLock {
        _entries.value = withContext(Dispatchers.IO) { readFile() }
    }

    override suspend fun record(entry: HistoryEntry) {
        if (!enabled()) return
        mutex.withLock {
            val updated = (listOf(entry) + _entries.value).take(MAX_ENTRIES)
            _entries.value = updated
            withContext(Dispatchers.IO) { writeFile(updated) }
        }
    }

    suspend fun clear() = mutex.withLock {
        _entries.value = emptyList()
        withContext(Dispatchers.IO) { file.delete() }
    }

    private fun readFile(): List<HistoryEntry> = runCatching {
        if (!file.exists()) return emptyList()
        val array = JSONArray(file.readText())
        (0 until array.length()).map { i ->
            val o = array.getJSONObject(i)
            HistoryEntry(o.getLong("t"), o.getString("heard"), o.getString("intent"), o.getString("response"), o.getBoolean("ok"))
        }
    }.getOrDefault(emptyList())

    private fun writeFile(list: List<HistoryEntry>) {
        val array = JSONArray()
        list.forEach {
            array.put(
                JSONObject().put("t", it.timestampMillis).put("heard", it.heard).put("intent", it.intentLabel)
                    .put("response", it.response).put("ok", it.success),
            )
        }
        val tmp = File(file.parentFile, "history.json.tmp")
        tmp.writeText(array.toString())
        if (!tmp.renameTo(file)) {
            file.delete()
            tmp.renameTo(file)
        }
    }

    companion object {
        const val MAX_ENTRIES = 100
    }
}

/** Lo que Sara recuerda (preferencias y rutinas), guardado en el teléfono. */
class PrefsMemoryStore(context: Context) : com.lucyremota.nucleo.memory.MemoryStore {
    private val prefs = context.getSharedPreferences("lucy_memory", Context.MODE_PRIVATE)
    private val _entries = MutableStateFlow(read())
    /** Para mostrar los recuerdos en Ajustes. */
    val entries: StateFlow<Map<String, String>> = _entries.asStateFlow()

    private fun read(): Map<String, String> =
        prefs.all.mapNotNull { (k, v) -> (v as? String)?.let { k to it } }.toMap().toSortedMap()

    override fun all(): Map<String, String> = _entries.value

    @Synchronized
    override fun put(key: String, value: String) {
        prefs.edit().putString(key, value).apply()
        _entries.value = read() + (key to value)
    }

    @Synchronized
    override fun remove(key: String): Boolean {
        if (!prefs.contains(key)) return false
        prefs.edit().remove(key).apply()
        _entries.value = read() - key
        return true
    }

    fun clear() {
        prefs.edit().clear().apply()
        _entries.value = emptyMap()
    }
}
