package com.lucyremota.emisor.camera

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageFormat
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.ImageReader
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import com.lucyremota.emisor.apps.ActivityStarter
import com.lucyremota.emisor.apps.StartOutcome
import com.lucyremota.nucleo.ai.VisionAssistant
import com.lucyremota.nucleo.skills.Param
import com.lucyremota.nucleo.skills.ParamType
import com.lucyremota.nucleo.skills.Skill
import com.lucyremota.nucleo.skills.SkillAction
import com.lucyremota.nucleo.skills.SkillResult
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.ByteArrayOutputStream

/**
 * «¿Qué estoy viendo?»: saca una foto con la cámara de atrás (sin mostrar nada, en una pantalla
 * transparente que se cierra sola), la achica y se la muestra a la IA. La foto no se guarda.
 */
class CameraSkill(
    private val context: Context,
    private val starter: ActivityStarter,
    private val vision: () -> VisionAssistant,
) : Skill {
    override val id = "camara"
    override val description = "Mira con la cámara de atrás y te dice qué hay (objetos, carteles, etiquetas, texto)."
    override val actions = listOf(
        SkillAction(
            "mirar", "Saca una foto con la cámara y contesta la pregunta sobre lo que se ve.",
            listOf(Param("pregunta", ParamType.STRING, "Qué querés saber de lo que tenés adelante.", required = false)),
        ),
    )

    override suspend fun run(action: String, args: Map<String, String>): SkillResult {
        val ai = vision()
        if (!ai.isAvailable()) return SkillResult.Failed("Para mirar con la cámara necesito la IA activada en Ajustes.")
        return when (val shot = CameraLook.capture(context, starter)) {
            is CameraLook.Shot.Photo -> SkillResult.Done(ai.see(shot.jpeg, "image/jpeg", args["pregunta"] ?: "¿Qué estoy viendo?"))
            CameraLook.Shot.NoPermission -> SkillResult.Failed("Necesito permiso para usar la cámara. Abrí la app y aceptalo.")
            CameraLook.Shot.NeedsTap -> SkillResult.Partial("Tocá la notificación para abrir la cámara.")
            is CameraLook.Shot.Failed -> SkillResult.Failed(shot.why)
        }
    }
}

object CameraLook {
    sealed interface Shot {
        class Photo(val jpeg: ByteArray) : Shot
        data object NoPermission : Shot
        data object NeedsTap : Shot
        class Failed(val why: String) : Shot
    }

    @Volatile private var pending: CompletableDeferred<Shot>? = null

    suspend fun capture(context: Context, starter: ActivityStarter): Shot {
        val waiting = CompletableDeferred<Shot>()
        pending?.complete(Shot.Failed("Otra foto en curso."))
        pending = waiting
        val intent = Intent(context, CameraLookActivity::class.java)
        val started = withContext(Dispatchers.Main) { starter.start(intent, "la cámara") }
        val timeout = when (started) {
            is StartOutcome.Started -> if (started.deviceLocked) return Shot.Failed("Desbloqueá el teléfono para que pueda mirar.") else 15_000L
            StartOutcome.NeedsTap -> 30_000L
            is StartOutcome.Failed -> return Shot.Failed("No pude abrir la cámara.")
        }
        val shot = withTimeoutOrNull(timeout) { waiting.await() }
        if (pending === waiting) pending = null
        return shot ?: if (started == StartOutcome.NeedsTap) Shot.NeedsTap else Shot.Failed("La cámara no respondió.")
    }

    internal fun deliver(shot: Shot) {
        pending?.complete(shot)
    }

    /** La foto, derecha y como mucho de 1280 px (más rápido para la IA). */
    internal fun shrink(jpeg: ByteArray, rotation: Int): ByteArray {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, bounds)
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= 1280) sample *= 2
        val bitmap = BitmapFactory.decodeByteArray(jpeg, 0, jpeg.size, BitmapFactory.Options().apply { inSampleSize = sample }) ?: return jpeg
        val turned = if (rotation % 360 == 0) bitmap else Bitmap.createBitmap(bitmap, 0, 0, bitmap.width, bitmap.height, Matrix().apply { postRotate(rotation.toFloat()) }, true)
        return ByteArrayOutputStream().use { out -> turned.compress(Bitmap.CompressFormat.JPEG, 80, out); out.toByteArray() }
    }
}

/** Pantalla transparente: pide el permiso si hace falta, saca la foto y se cierra. */
class CameraLookActivity : Activity() {
    private val thread = HandlerThread("camara").apply { start() }
    private val handler = Handler(thread.looper)
    private var camera: CameraDevice? = null
    private var reader: ImageReader? = null
    private var texture: SurfaceTexture? = null
    private var done = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) shoot()
        else requestPermissions(arrayOf(Manifest.permission.CAMERA), 7)
        // Por las dudas: nunca queda abierta.
        handler.postDelayed({ finishWith(CameraLook.Shot.Failed("La cámara no respondió.")) }, 12_000)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) shoot() else finishWith(CameraLook.Shot.NoPermission)
    }

    @Suppress("MissingPermission")
    private fun shoot() {
        val manager = getSystemService(CameraManager::class.java)
        val id = runCatching {
            manager.cameraIdList.firstOrNull { manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK }
                ?: manager.cameraIdList.firstOrNull()
        }.getOrNull() ?: return finishWith(CameraLook.Shot.Failed("No encontré la cámara."))
        val chars = manager.getCameraCharacteristics(id)
        val rotation = chars.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90
        val sizes = chars.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)?.getOutputSizes(ImageFormat.JPEG).orEmpty()
        val size = sizes.filter { it.width <= 2000 }.maxByOrNull { it.width * it.height } ?: sizes.minByOrNull { it.width * it.height }
            ?: return finishWith(CameraLook.Shot.Failed("La cámara no da fotos."))
        val jpegReader = ImageReader.newInstance(size.width, size.height, ImageFormat.JPEG, 2).also { reader = it }
        jpegReader.setOnImageAvailableListener({ r ->
            val image = r.acquireLatestImage() ?: return@setOnImageAvailableListener
            val bytes = image.planes[0].buffer.let { b -> ByteArray(b.remaining()).also { b.get(it) } }
            image.close()
            finishWith(CameraLook.Shot.Photo(CameraLook.shrink(bytes, rotation)))
        }, handler)
        val preview = SurfaceTexture(0).apply { setDefaultBufferSize(640, 480) }.also { texture = it }
        val previewSurface = Surface(preview)
        runCatching {
            manager.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(device: CameraDevice) {
                    camera = device
                    @Suppress("DEPRECATION")
                    device.createCaptureSession(listOf(previewSurface, jpegReader.surface), object : CameraCaptureSession.StateCallback() {
                        override fun onConfigured(session: CameraCaptureSession) {
                            runCatching {
                                val warm = device.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
                                    addTarget(previewSurface)
                                    set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
                                    set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
                                }.build()
                                session.setRepeatingRequest(warm, null, handler)
                                // Un momento para que ajuste luz y foco, y la foto.
                                handler.postDelayed({
                                    runCatching {
                                        val still = device.createCaptureRequest(CameraDevice.TEMPLATE_STILL_CAPTURE).apply {
                                            addTarget(jpegReader.surface)
                                            set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
                                            set(CaptureRequest.JPEG_QUALITY, 90.toByte())
                                        }.build()
                                        session.capture(still, null, handler)
                                    }.onFailure { finishWith(CameraLook.Shot.Failed("No pude sacar la foto.")) }
                                }, 1_200)
                            }.onFailure { finishWith(CameraLook.Shot.Failed("No pude usar la cámara.")) }
                        }

                        override fun onConfigureFailed(session: CameraCaptureSession) = finishWith(CameraLook.Shot.Failed("No pude usar la cámara."))
                    }, handler)
                }

                override fun onDisconnected(device: CameraDevice) = finishWith(CameraLook.Shot.Failed("Otra app está usando la cámara."))
                override fun onError(device: CameraDevice, error: Int) = finishWith(CameraLook.Shot.Failed("Otra app está usando la cámara."))
            }, handler)
        }.onFailure { finishWith(CameraLook.Shot.Failed("No pude abrir la cámara.")) }
    }

    private fun finishWith(shot: CameraLook.Shot) {
        if (done) return
        done = true
        CameraLook.deliver(shot)
        runOnUiThread { finish() }
    }

    override fun onDestroy() {
        if (!done) {
            done = true
            CameraLook.deliver(CameraLook.Shot.Failed("Se cerró la cámara."))
        }
        runCatching { camera?.close() }
        runCatching { reader?.close() }
        runCatching { texture?.release() }
        thread.quitSafely()
        super.onDestroy()
    }
}
