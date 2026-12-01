package com.captnz.board.export

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.pdf.PdfDocument
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import androidx.core.content.FileProvider
import com.captnz.board.canvas.BoardCanvasView
import com.google.zxing.BarcodeFormat
import com.google.zxing.EncodeHintType
import com.google.zxing.qrcode.QRCodeWriter
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.MultipartBody
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.asRequestBody
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.TimeUnit

object PdfExportAndShare {

    private val uploadClient = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .writeTimeout(10, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        .build()

    suspend fun exportAllPagesToPdf(context: Context, boardView: BoardCanvasView): File =
        withContext(Dispatchers.Default) {
            val outWidth = 1920
            val outHeight = 1080
            val pdfDoc = PdfDocument()

            for (i in 0 until boardView.pages.size) {
                val pageInfo = PdfDocument.PageInfo.Builder(outWidth, outHeight, i + 1).create()
                val pdfPage = pdfDoc.startPage(pageInfo)
                val bmp = boardView.renderPageToBitmap(i, outWidth, outHeight)
                pdfPage.canvas.drawBitmap(bmp, 0f, 0f, null)
                bmp.recycle()
                pdfDoc.finishPage(pdfPage)
            }

            val outFile = File(context.cacheDir, "Captnz_Board_${System.currentTimeMillis()}.pdf")
            FileOutputStream(outFile).use { fos ->
                pdfDoc.writeTo(fos)
            }
            pdfDoc.close()
            outFile
        }

    suspend fun savePdfToDownloads(context: Context, pdfFile: File, fileName: String): Uri? =
        withContext(Dispatchers.IO) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                val values = ContentValues().apply {
                    put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                    put(MediaStore.Downloads.MIME_TYPE, "application/pdf")
                    put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/CaptnzBoard")
                    put(MediaStore.Downloads.IS_PENDING, 1)
                }
                val resolver = context.contentResolver
                val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return@withContext null
                resolver.openOutputStream(uri)?.use { out ->
                    pdfFile.inputStream().use { it.copyTo(out) }
                }
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                resolver.update(uri, values, null, null)
                uri
            } else {
                @Suppress("DEPRECATION")
                val downloadsDir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
                downloadsDir.mkdirs()
                val dest = File(downloadsDir, fileName)
                pdfFile.copyTo(dest, overwrite = true)
                Uri.fromFile(dest)
            }
        }

    suspend fun uploadPdfWithFallback(pdfFile: File): String? = withContext(Dispatchers.IO) {
        tryUploadTmpFiles(pdfFile)
            ?: tryUploadFileIo(pdfFile)
            ?: tryUpload0x0(pdfFile)
    }

    private fun tryUploadTmpFiles(file: File): String? {
        return try {
            val body = MultipartBody.Builder()
                .setType(MultipartBody.FORM)
                .addFormDataPart("file", file.name, file.asRequestBody("application/pdf".toMediaType()))
                .build()
            val req = Request.Builder()
                .url("https://tmpfiles.org/api/v1/upload")
                .post(body)
                .build()
            uploadClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return null
                val json = JSONObject(resp.body?.string() ?: return null)
                val url = json.optJSONObject("data")?.optString("url").orEmpty()
                if (url.isBlank()) return null
                url.replace("tmpfiles.org/", "tmpfiles.org/dl/")
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun tryUploadFileIo(file: File): String? {
        return try {
            val body = MultipartBody.Builder()
                .setType(MultipartBody.FORM)
                .addFormDataPart("file", file.name, file.asRequestBody("application/pdf".toMediaType()))
                .build()
            val req = Request.Builder()
                .url("https://file.io")
                .post(body)
                .build()
            uploadClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return null
                val json = JSONObject(resp.body?.string() ?: return null)
                json.optString("link").takeIf { it.isNotBlank() }
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun tryUpload0x0(file: File): String? {
        return try {
            val body = MultipartBody.Builder()
                .setType(MultipartBody.FORM)
                .addFormDataPart("file", file.name, file.asRequestBody("application/pdf".toMediaType()))
                .build()
            val req = Request.Builder()
                .url("https://0x0.st")
                .header("User-Agent", "CaptnzBoard/1.0.3")
                .post(body)
                .build()
            uploadClient.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return null
                resp.body?.string()?.trim()?.takeIf { it.startsWith("http") }
            }
        } catch (_: Exception) {
            null
        }
    }

    fun generateQrBitmap(content: String, sizePx: Int = 640): Bitmap {
        val hints = mapOf(
            EncodeHintType.MARGIN to 2,
            EncodeHintType.CHARACTER_SET to "UTF-8"
        )
        val matrix = QRCodeWriter().encode(content, BarcodeFormat.QR_CODE, sizePx, sizePx, hints)
        val bmp = Bitmap.createBitmap(sizePx, sizePx, Bitmap.Config.ARGB_8888)
        val pixels = IntArray(sizePx * sizePx)
        for (y in 0 until sizePx) {
            val offset = y * sizePx
            for (x in 0 until sizePx) {
                pixels[offset + x] = if (matrix.get(x, y)) Color.BLACK else Color.WHITE
            }
        }
        bmp.setPixels(pixels, 0, sizePx, 0, 0, sizePx, sizePx)
        return bmp
    }

    fun sharePdfViaAndroidSheet(context: Context, pdfFile: File) {
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", pdfFile)
        val intent = Intent(Intent.ACTION_SEND).apply {
            type = "application/pdf"
            putExtra(Intent.EXTRA_STREAM, uri)
            putExtra(Intent.EXTRA_SUBJECT, "Captnz Board Notes")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        context.startActivity(Intent.createChooser(intent, "Share Board PDF"))
    }
}
