package com.lucyremota.emisor.ui

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Color
import android.os.SystemClock
import android.view.View
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.unit.dp
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.viewinterop.AndroidView
import com.lucyremota.nucleo.model.AssistantState
import org.json.JSONObject

/**
 * Los visuales de Lucy (mapa mental, anillo, galaxia, cerebro…), los mismos que en la PC:
 * una página local (assets/visuales/lucy.html) dibujada en un WebView, sin internet.
 * Si el teléfono no tiene WebView, [create] devuelve null y se usa la esfera de siempre.
 */
class LucyVisualView private constructor(context: Context) : WebView(context) {
    private var ready = false
    private val pending = ArrayList<String>()
    private var lastLevelAt = 0L
    private var lastLevel = -1f
    private var lastState = ""

    @SuppressLint("SetJavaScriptEnabled")
    private fun setup(visual: String, footer: Boolean, transparent: Boolean) {
        // En la pantalla de inicio va con fondo propio (#05070F, el de la app): transparente dentro de
        // Compose el WebView no se veía.
        setBackgroundColor(if (transparent) Color.TRANSPARENT else Color.rgb(5, 7, 15))
        // Sin capa propia: con LAYER_TYPE_HARDWARE el WebView quedaba en blanco dentro de la pantalla de
        // inicio (Compose); el WebView ya se dibuja con la GPU.
        isVerticalScrollBarEnabled = false
        isHorizontalScrollBarEnabled = false
        overScrollMode = OVER_SCROLL_NEVER
        settings.javaScriptEnabled = true
        settings.allowFileAccess = false
        settings.allowContentAccess = false
        settings.domStorageEnabled = false
        settings.setSupportZoom(false)
        settings.mediaPlaybackRequiresUserGesture = true
        webChromeClient = object : android.webkit.WebChromeClient() {
            override fun onConsoleMessage(m: android.webkit.ConsoleMessage): Boolean {
                android.util.Log.d("Lucy/Visual", "${m.messageLevel()} ${m.message()} (${m.sourceId()}:${m.lineNumber()})")
                return true
            }
        }
        webViewClient = object : WebViewClient() {
            // Sólo la página local: nunca navega a otra dirección.
            override fun shouldOverrideUrlLoading(view: WebView, request: android.webkit.WebResourceRequest) = true

            override fun onPageFinished(view: WebView, url: String) {
                ready = true
                pending.forEach { evaluateJavascript(it, null) }
                pending.clear()
            }
        }
        val id = visual.filter { it.isLetterOrDigit() }.ifBlank { "mapa" }
        loadUrl("file:///android_asset/visuales/lucy.html?visual=$id&transparente=${if (transparent) 1 else 0}&fondo=05070F&pie=${if (footer) 1 else 0}$PAGE_EXTRA")
    }

    /** Sólo se mira: los toques pasan a la app (tocar = hablar con Lucy o cerrar la capa). */
    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: android.view.MotionEvent) = false

    private fun js(code: String) {
        if (ready) evaluateJavascript(code, null) else if (pending.size < 40) pending += code
    }

    private fun q(s: String) = JSONObject.quote(s)

    fun state(s: AssistantState) {
        val id = when (s) {
            is AssistantState.Listening -> "listening"
            is AssistantState.Processing, is AssistantState.Executing -> "thinking"
            is AssistantState.Speaking -> "speaking"
            is AssistantState.Error -> "offline"
            else -> "idle"
        }
        if (id != lastState) {
            lastState = id
            js("lucy.estado(${q(id)})")
        }
        // El mapa mental enciende la rama de lo que está haciendo (música, teléfono, PC, archivos…).
        if (s is AssistantState.Executing) js("lucy.accion(${q(s.intent::class.java.simpleName)}, true)")
    }

    /** Volumen de la voz 0..1 (como mucho ~20 veces por segundo para no cargar el teléfono). */
    fun level(v: Float) {
        val now = SystemClock.uptimeMillis()
        if (now - lastLevelAt < 50 || kotlin.math.abs(v - lastLevel) < 0.02f) return
        lastLevelAt = now
        lastLevel = v
        js("lucy.nivel(${"%.3f".format(java.util.Locale.US, v.coerceIn(0f, 1f))})")
    }

    fun visual(id: String) = js("lucy.visual(${q(id)})")

    /** Datos del mapa mental: nombre de la PC y la voz elegida. */
    fun data(pc: String?, voice: String?) {
        val o = JSONObject()
        pc?.takeIf { it.isNotBlank() }?.let { o.put("pc", it) }
        voice?.takeIf { it.isNotBlank() }?.let { o.put("voz", it) }
        if (o.length() > 0) js("lucy.datos($o)")
    }

    companion object {
        /** Lista para el selector de Ajustes (id → nombre). */
        val OPTIONS = listOf(
            "mapa" to "Mapa mental",
            "anillo" to "Anillo de Lucy",
            "galaxia" to "Galaxia",
            "cerebro" to "Globo cognitivo",
            "cortex" to "Córtex",
            "reator" to "Reactor",
            "holograma" to "Holograma",
            "esfera" to "Esfera",
            "aura" to "Aura",
            "globo" to "Globo",
        )

        fun create(context: Context, visual: String, footer: Boolean = false, transparent: Boolean = true): LucyVisualView? =
            runCatching { LucyVisualView(context).apply { setup(visual, footer, transparent) } }.getOrNull()
    }
}

/** Parámetros propios de la app para la página de los visuales (en Sara: nombre y sin PC). */
private const val PAGE_EXTRA = ""

/**
 * Visual de Lucy para Compose. Tocar en cualquier parte la activa (como el círculo de antes).
 * [fallback] se muestra si el teléfono no puede abrir el WebView.
 */
@Composable
fun LucyVisual(
    state: AssistantState,
    level: Float,
    visual: String,
    enabled: Boolean,
    modifier: Modifier,
    pcName: String? = null,
    voice: String? = null,
    onClick: () -> Unit,
    fallback: @Composable () -> Unit,
) {
    val context = LocalContext.current
    // Transparente: el visual flota sobre el fondo de la app, sin recuadro.
    val view = remember { LucyVisualView.create(context, visual, transparent = true) }
    if (view == null) {
        fallback()
        return
    }
    // En la pantalla de inicio el WebView metido en Compose dibujaba pero no se veía (en el teléfono y en
    // el emulador). Se muestra como en la esfera al llamarla, que sí anda: encima de la pantalla, en el
    // lugar exacto de este recuadro (sigue al desplazar y se recorta a la parte visible).
    val host = remember { (context as? android.app.Activity)?.findViewById<android.widget.FrameLayout>(android.R.id.content) }
    DisposableEffect(view, host) {
        host?.addView(view, android.widget.FrameLayout.LayoutParams(0, 0))
        onDispose {
            host?.removeView(view)
            runCatching { view.destroy() }
        }
    }
    LaunchedEffect(visual) { view.visual(visual) }
    LaunchedEffect(state) { view.state(state) }
    LaunchedEffect(level, state) { view.level(if (state is AssistantState.Speaking) maxOf(level, 0.3f) else level) }
    LaunchedEffect(pcName, voice) { view.data(pcName, voice) }
    val place = Modifier.onGloballyPositioned { c ->
        val h = host ?: return@onGloballyPositioned
        val origin = IntArray(2).also { h.getLocationInWindow(it) }
        val pos = c.positionInWindow()
        val clip = c.boundsInWindow()
        val lp = view.layoutParams as? android.widget.FrameLayout.LayoutParams ?: return@onGloballyPositioned
        if (lp.width != c.size.width || lp.height != c.size.height) {
            lp.width = c.size.width
            lp.height = c.size.height
            view.layoutParams = lp
        }
        view.translationX = pos.x - origin[0]
        view.translationY = pos.y - origin[1]
        view.clipBounds = android.graphics.Rect(
            (clip.left - pos.x).toInt(), (clip.top - pos.y).toInt(), (clip.right - pos.x).toInt(), (clip.bottom - pos.y).toInt(),
        )
        view.visibility = if (clip.width < 1f || clip.height < 1f) View.INVISIBLE else View.VISIBLE
    }
    Box(if (host != null) modifier.then(place) else modifier) {
        if (host == null) AndroidView(factory = { view }, modifier = Modifier.matchParentSize())
        // Capa transparente: el toque es para hablar con Lucy (el visual deja pasar los toques).
        Box(
            Modifier
                .matchParentSize()
                .clickable(remember { MutableInteractionSource() }, indication = null, enabled = enabled, onClick = onClick)
                .semantics { contentDescription = "Activar a Lucy" },
        )
    }
}

/**
 * Elegir el visual viéndolos: la misma grilla de la PC, con cada visual animado (escuchando,
 * pensando, hablando). Tocar uno lo elige; «Volver» cierra sin cambiar.
 */
@SuppressLint("SetJavaScriptEnabled", "JavascriptInterface")
@Composable
fun VisualPicker(current: String, onPick: (String) -> Unit, onDismiss: () -> Unit) {
    androidx.compose.ui.window.Dialog(
        onDismissRequest = onDismiss,
        properties = androidx.compose.ui.window.DialogProperties(usePlatformDefaultWidth = false),
    ) {
        val main = remember { android.os.Handler(android.os.Looper.getMainLooper()) }
        // Alto y ancho fijos de la pantalla: dentro de un diálogo el WebView quedaba con alto 0 y la
        // grilla se veía vacía (sólo el título y «Volver»).
        val cfg = androidx.compose.ui.platform.LocalConfiguration.current
        AndroidView(
            modifier = Modifier
                .width(cfg.screenWidthDp.dp)
                .height(cfg.screenHeightDp.dp),
            factory = { ctx ->
                WebView(ctx).apply {
                    layoutParams = android.view.ViewGroup.LayoutParams(
                        android.view.ViewGroup.LayoutParams.MATCH_PARENT, android.view.ViewGroup.LayoutParams.MATCH_PARENT,
                    )
                    setBackgroundColor(Color.BLACK)
                    settings.javaScriptEnabled = true
                    settings.allowFileAccess = false
                    settings.allowContentAccess = false
                    addJavascriptInterface(object {
                        @android.webkit.JavascriptInterface
                        fun mensaje(json: String) {
                            val o = runCatching { JSONObject(json) }.getOrNull() ?: return
                            main.post {
                                when (o.optString("tipo")) {
                                    "visual" -> o.optString("id").takeIf { id -> LucyVisualView.OPTIONS.any { it.first == id } }?.let(onPick)
                                    "cerrar" -> onDismiss()
                                }
                            }
                        }
                    }, "LucyHost")
                    webViewClient = object : WebViewClient() {
                        override fun shouldOverrideUrlLoading(view: WebView, request: android.webkit.WebResourceRequest) = true
                        override fun onPageFinished(view: WebView, url: String) { view.evaluateJavascript("lucy.elegir()", null) }
                    }
                    val id = current.filter { it.isLetterOrDigit() }.ifBlank { "mapa" }
                    loadUrl("file:///android_asset/visuales/lucy.html?visual=$id&pie=0$PAGE_EXTRA")
                }
            },
            onRelease = { runCatching { it.destroy() } },
        )
    }
}

