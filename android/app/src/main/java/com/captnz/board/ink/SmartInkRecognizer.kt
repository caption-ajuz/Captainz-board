package com.captnz.board.ink

import com.captnz.board.model.BoardItem
import com.google.mlkit.common.model.DownloadConditions
import com.google.mlkit.common.model.RemoteModelManager
import com.google.mlkit.vision.digitalink.DigitalInkRecognition
import com.google.mlkit.vision.digitalink.DigitalInkRecognitionModel
import com.google.mlkit.vision.digitalink.DigitalInkRecognitionModelIdentifier
import com.google.mlkit.vision.digitalink.DigitalInkRecognizerOptions
import com.google.mlkit.vision.digitalink.Ink
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlin.coroutines.resume

class SmartInkRecognizer {

    private val modelIdentifier = DigitalInkRecognitionModelIdentifier.EN
    private val model = DigitalInkRecognitionModel.builder(modelIdentifier).build()
    private val recognizer = DigitalInkRecognition.getClient(
        DigitalInkRecognizerOptions.builder(model).build()
    )
    private var modelReady = false

    fun ensureModelDownloaded(onReady: ((Boolean) -> Unit)? = null) {
        val modelManager = RemoteModelManager.getInstance()
        modelManager.isModelDownloaded(model)
            .addOnSuccessListener { downloaded ->
                if (downloaded) {
                    modelReady = true
                    onReady?.invoke(true)
                } else {
                    val conditions = DownloadConditions.Builder().build()
                    modelManager.download(model, conditions)
                        .addOnSuccessListener {
                            modelReady = true
                            onReady?.invoke(true)
                        }
                        .addOnFailureListener {
                            onReady?.invoke(false)
                        }
                }
            }
            .addOnFailureListener {
                onReady?.invoke(false)
            }
    }

    suspend fun recognizeStrokes(strokes: List<BoardItem.StrokeItem>): String? {
        if (strokes.isEmpty()) return null
        if (!modelReady) {
            val ready = suspendCancellableCoroutine { cont ->
                ensureModelDownloaded { ok -> if (cont.isActive) cont.resume(ok) }
            }
            if (!ready) return null
        }

        val inkBuilder = Ink.builder()
        for (stroke in strokes) {
            val sb = Ink.Stroke.builder()
            for (pt in stroke.points) {
                sb.addPoint(Ink.Point.create(pt.x, pt.y, pt.t))
            }
            inkBuilder.addStroke(sb.build())
        }

        return suspendCancellableCoroutine { cont ->
            recognizer.recognize(inkBuilder.build())
                .addOnSuccessListener { result ->
                    val text = result.candidates.firstOrNull()?.text?.trim()
                    if (cont.isActive) cont.resume(text)
                }
                .addOnFailureListener {
                    if (cont.isActive) cont.resume(null)
                }
        }
    }

    fun close() {
        recognizer.close()
    }
}
