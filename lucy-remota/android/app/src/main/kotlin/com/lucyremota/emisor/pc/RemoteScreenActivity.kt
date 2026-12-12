package com.lucyremota.emisor.pc

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.os.Bundle
import android.text.InputType
import android.util.Base64
import android.view.GestureDetector
import android.view.Gravity
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import com.lucyremota.emisor.container
import com.lucyremota.protocolo.CommandStatus
import com.lucyremota.protocolo.LinkState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * «Lucy, mostrame la PC» sin DualScreen: la pantalla de la computadora en vivo (cuadros JPEG por el
 * mismo enlace cifrado de Lucy) y se maneja con el dedo: tocar = clic, dos toques = doble clic,
 * mantener = clic derecho, arrastrar = arrastrar, dos dedos = rueda, botón ⌨ = escribir.
 */
class RemoteScreenActivity : Activity() {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val inputs = Channel<JSONObject>(capacity = 64)
    private lateinit var screen: ScreenView
    private lateinit var status: TextView
    private var frames: Job? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        screen = ScreenView(this) { send(it) }
        status = TextView(this).apply {
            setTextColor(Color.WHITE); textSize = 15f; gravity = Gravity.CENTER
            text = "Conectando con la pantalla de la computadora…"
        }
        val bar = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(button("⌨") { askText() })
            addView(button("✕") { finish() })
        }
        setContentView(FrameLayout(this).apply {
            setBackgroundColor(Color.BLACK)
            addView(screen, FrameLayout.LayoutParams(-1, -1))
            addView(status, FrameLayout.LayoutParams(-1, -1))
            addView(bar, FrameLayout.LayoutParams(-2, -2, Gravity.END or Gravity.TOP))
        })
        hideBars()
        scope.launch { sendLoop() }
    }

    override fun onResume() {
        super.onResume()
        frames = scope.launch { frameLoop() }
    }

    override fun onPause() {
        frames?.cancel()
        super.onPause()
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    private fun button(label: String, onClick: () -> Unit) = TextView(this).apply {
        text = label; textSize = 20f; setTextColor(Color.WHITE); gravity = Gravity.CENTER
        setBackgroundColor(0x66000000)
        val s = (44 * resources.displayMetrics.density).roundToInt()
        layoutParams = LinearLayout.LayoutParams(s, s).apply { setMargins(0, s / 6, s / 6, 0) }
        setOnClickListener { onClick() }
    }

    private fun hideBars() {
        if (android.os.Build.VERSION.SDK_INT >= 30) {
            window.insetsController?.let {
                it.hide(WindowInsets.Type.systemBars())
                it.systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            }
        } else {
            @Suppress("DEPRECATION")
            window.decorView.systemUiVisibility = View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
        }
    }

    /** Pide cuadros uno tras otro (el próximo sale apenas llega el anterior: se adapta solo a la red). */
    private suspend fun frameLoop() {
        val link = container.link
        val width = maxOf(resources.displayMetrics.widthPixels, resources.displayMetrics.heightPixels).coerceIn(640, 1280)
        var quality = 45
        var failures = 0
        while (scope.isActive) {
            if (link.state.value !is LinkState.Connected) {
                status.text = "No encuentro la computadora. Reintentando…"; status.visibility = View.VISIBLE
                delay(1000); continue
            }
            val t0 = System.currentTimeMillis()
            val st = runCatching { link.send("SCREEN_FRAME", JSONObject().put("width", width).put("quality", quality), expiresMs = 8_000) }.getOrNull()
            val data = st?.result?.optString("image").orEmpty()
            if (st?.status != CommandStatus.SUCCESS || data.isEmpty()) {
                failures++
                if (failures >= 3) { status.text = st?.message?.ifBlank { null } ?: "No pude ver la pantalla de la computadora."; status.visibility = View.VISIBLE }
                delay(800); continue
            }
            failures = 0
            val bmp = withContext(Dispatchers.Default) {
                runCatching { Base64.decode(data, Base64.DEFAULT).let { BitmapFactory.decodeByteArray(it, 0, it.size) } }.getOrNull()
            } ?: continue
            status.visibility = View.GONE
            screen.show(bmp)
            // Red lenta (relé): menos calidad para que se mueva más fluido; red rápida: más nítido.
            val took = System.currentTimeMillis() - t0
            quality = when {
                took > 700 -> (quality - 5).coerceAtLeast(25)
                took < 250 -> (quality + 5).coerceAtMost(60)
                else -> quality
            }
        }
    }

    private fun send(input: JSONObject) {
        inputs.trySend(input)
    }

    /** Los toques salen en orden; los movimientos seguidos se juntan (sólo cuenta el último). */
    private suspend fun sendLoop() {
        val link = container.link
        for (first in inputs) {
            var next = first
            while (next.optString("action") == "move") {
                val more = inputs.tryReceive().getOrNull() ?: break
                if (more.optString("action") != "move") { send1(link, next); next = more; break }
                next = more
            }
            send1(link, next)
        }
    }

    private suspend fun send1(link: com.lucyremota.protocolo.PhoneLink, input: JSONObject) {
        if (link.state.value !is LinkState.Connected) return
        runCatching { link.send("REMOTE_INPUT", input, expiresMs = 5_000, returnWhenReceived = true) }
    }

    /** ⌨: lo que se escribe va a la PC (Enter al final). */
    private fun askText() {
        val field = EditText(this).apply {
            hint = "Escribí para la computadora"
            inputType = InputType.TYPE_CLASS_TEXT
            imeOptions = EditorInfo.IME_ACTION_SEND
        }
        val dialog = android.app.AlertDialog.Builder(this)
            .setView(field)
            .setPositiveButton("Enviar") { _, _ -> sendText(field.text.toString(), enter = true) }
            .setNeutralButton("Sólo escribir") { _, _ -> sendText(field.text.toString(), enter = false) }
            .setNegativeButton("Borrar ⌫") { _, _ -> send(JSONObject().put("action", "key").put("key", "back")) }
            .create()
        field.setOnEditorActionListener { _, id, _ ->
            if (id == EditorInfo.IME_ACTION_SEND) { sendText(field.text.toString(), enter = true); dialog.dismiss(); true } else false
        }
        dialog.setOnShowListener {
            field.requestFocus()
            getSystemService(InputMethodManager::class.java)?.showSoftInput(field, 0)
        }
        dialog.setOnDismissListener { hideBars() }
        dialog.show()
    }

    private fun sendText(text: String, enter: Boolean) {
        text.chunked(200).forEach { send(JSONObject().put("action", "text").put("text", it)) }
        if (enter) send(JSONObject().put("action", "key").put("key", "enter"))
    }

    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        // Teclado físico o Bluetooth conectado al teléfono: las letras van a la PC.
        if (event.action == KeyEvent.ACTION_DOWN && event.keyCode != KeyEvent.KEYCODE_BACK) {
            val key = when (event.keyCode) {
                KeyEvent.KEYCODE_ENTER -> "enter"; KeyEvent.KEYCODE_DEL -> "back"; KeyEvent.KEYCODE_TAB -> "tab"
                KeyEvent.KEYCODE_DPAD_UP -> "up"; KeyEvent.KEYCODE_DPAD_DOWN -> "down"
                KeyEvent.KEYCODE_DPAD_LEFT -> "left"; KeyEvent.KEYCODE_DPAD_RIGHT -> "right"
                KeyEvent.KEYCODE_ESCAPE -> "esc"; KeyEvent.KEYCODE_FORWARD_DEL -> "delete"
                else -> null
            }
            if (key != null) { send(JSONObject().put("action", "key").put("key", key)); return true }
            val ch = event.unicodeChar
            if (ch > 0) { send(JSONObject().put("action", "text").put("text", ch.toChar().toString())); return true }
        }
        return super.dispatchKeyEvent(event)
    }

    /** La imagen de la PC (ajustada sin deformar) y los gestos pasados a coordenadas 0..10000. */
    private class ScreenView(context: Context, val onInput: (JSONObject) -> Unit) : View(context) {
        private var bitmap: Bitmap? = null
        private val dst = RectF()
        private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
        private var dragging = false
        private var twoFinger = false
        private var lastScrollY = 0f
        private var scrollAcc = 0f
        private var lastMoveAt = 0L

        fun show(b: Bitmap) {
            val old = bitmap
            bitmap = b
            invalidate()
            if (old != null && old != b) postDelayed({ old.recycle() }, 100)
        }

        override fun onDraw(canvas: Canvas) {
            val b = bitmap ?: return
            val scale = minOf(width / b.width.toFloat(), height / b.height.toFloat())
            val w = b.width * scale; val h = b.height * scale
            dst.set((width - w) / 2, (height - h) / 2, (width + w) / 2, (height + h) / 2)
            canvas.drawBitmap(b, null, dst, paint)
        }

        private fun at(action: String, e: MotionEvent): JSONObject {
            val x = ((e.x - dst.left) / dst.width() * 10000).roundToInt().coerceIn(0, 10000)
            val y = ((e.y - dst.top) / dst.height() * 10000).roundToInt().coerceIn(0, 10000)
            return JSONObject().put("action", action).put("x", x).put("y", y)
        }

        private val gestures = GestureDetector(context, object : GestureDetector.SimpleOnGestureListener() {
            override fun onDown(e: MotionEvent) = true
            override fun onSingleTapConfirmed(e: MotionEvent): Boolean { onInput(at("tap", e)); return true }
            override fun onDoubleTap(e: MotionEvent): Boolean { onInput(at("double", e)); return true }
            override fun onLongPress(e: MotionEvent) {
                if (!dragging && !twoFinger) { onInput(at("right", e)); performHapticFeedback(HAPTIC_FEEDBACK_ENABLED) }
            }
            override fun onScroll(e1: MotionEvent?, e2: MotionEvent, dx: Float, dy: Float): Boolean {
                if (twoFinger || e2.pointerCount > 1) return true
                if (!dragging && e1 != null) { dragging = true; onInput(at("down", e1)) }
                val now = System.currentTimeMillis()
                if (now - lastMoveAt > 30) { lastMoveAt = now; onInput(at("move", e2)) }
                return true
            }
        })

        @android.annotation.SuppressLint("ClickableViewAccessibility")
        override fun onTouchEvent(e: MotionEvent): Boolean {
            if (bitmap == null) return true
            when (e.actionMasked) {
                MotionEvent.ACTION_POINTER_DOWN -> if (e.pointerCount == 2 && !dragging) {
                    twoFinger = true; lastScrollY = (e.getY(0) + e.getY(1)) / 2; scrollAcc = 0f
                }
                MotionEvent.ACTION_MOVE -> if (twoFinger && e.pointerCount >= 2) {
                    val y = (e.getY(0) + e.getY(1)) / 2
                    scrollAcc += y - lastScrollY; lastScrollY = y
                    val step = 40 * resources.displayMetrics.density
                    if (abs(scrollAcc) >= step) {
                        val clicks = (scrollAcc / step).toInt()
                        scrollAcc -= clicks * step
                        onInput(at("scroll", e).put("amount", clicks.coerceIn(-50, 50)))
                    }
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    if (dragging) onInput(at("up", e))
                    dragging = false
                    if (e.actionMasked == MotionEvent.ACTION_UP) twoFinger = false
                }
            }
            if (!twoFinger) gestures.onTouchEvent(e)
            return true
        }
    }

    companion object {
        fun intent(context: Context) = Intent(context, RemoteScreenActivity::class.java)
    }
}
