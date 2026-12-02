package com.captnz.board.canvas

import android.content.Context
import android.graphics.*
import android.graphics.pdf.PdfRenderer
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.text.Layout
import android.text.StaticLayout
import android.text.TextPaint
import android.util.AttributeSet
import android.util.LruCache
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import com.captnz.board.model.*
import java.io.File
import kotlin.math.*

class BoardCanvasView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : View(context, attrs, defStyleAttr) {

    // Dual-buffer architecture: committedBitmap holds all completed strokes/shapes/text/images
    private var committedBitmap: Bitmap? = null
    private var committedCanvas: Canvas? = null
    private var bufferDirty = true

    // Bounded LRU cache for rendered PDF page backgrounds (prevents OOM on large PDFs)
    private val pdfBitmapCache = object : LruCache<String, Bitmap>(6) {
        override fun entryRemoved(evicted: Boolean, key: String, oldValue: Bitmap, newValue: Bitmap?) {
            if (evicted && !oldValue.isRecycled) {
                oldValue.recycle()
            }
        }
    }
    private val pdfBitmapPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)

    // Pages
    val pages = mutableListOf(BoardPage())
    var currentPageIndex = 0
        private set

    val currentPage: BoardPage
        get() = pages[currentPageIndex]

    // Tool state
    var currentTool: ToolType = ToolType.PEN
    var currentColor: Int = Color.WHITE
    var currentStrokeWidth: Float = 6f
    var smartInkEnabled: Boolean = false

    // Viewport transform (world -> screen)
    private val viewMatrix = Matrix()
    private val inverseMatrix = Matrix()
    private var currentScale = 1f
    private var panX = 0f
    private var panY = 0f

    // Active stroke state (drawn directly in onDraw for zero-lag 120Hz feedback)
    private val activePoints = mutableListOf<BoardPoint>()
    private val activePath = Path()
    private var lastTouchX = 0f
    private var lastTouchY = 0f
    private var isDrawing = false
    private var activePointerId = MotionEvent.INVALID_POINTER_ID

    // Active shape preview
    private var shapeStartX = 0f
    private var shapeStartY = 0f
    private var shapeEndX = 0f
    private var shapeEndY = 0f
    private var isDrawingShape = false

    // Selection / transform state for TextItem & ImageItem
    private var selectedItem: BoardItem? = null
    private var dragMode = DragMode.NONE
    private var dragStartWorldX = 0f
    private var dragStartWorldY = 0f
    private var origX = 0f
    private var origY = 0f
    private var origW = 0f
    private var origH = 0f
    private var origRot = 0f

    private enum class DragMode { NONE, MOVE, RESIZE, ROTATE }

    // Multitouch pan & pinch-zoom
    private var isMultitouch = false
    private var prevPanMidX = 0f
    private var prevPanMidY = 0f
    private var strokeStartTime = 0L

    // Smart Ink accumulator
    private val smartInkStrokes = mutableListOf<BoardItem.StrokeItem>()
    private val smartInkHandler = Handler(Looper.getMainLooper())
    private val smartInkRunnable = Runnable {
        if (smartInkEnabled && smartInkStrokes.isNotEmpty()) {
            val snapshot = smartInkStrokes.toList()
            val boundsWorld = RectF()
            snapshot.forEachIndexed { idx, s ->
                if (idx == 0) boundsWorld.set(s.bounds) else boundsWorld.union(s.bounds)
            }
            val boundsScreen = RectF(boundsWorld)
            viewMatrix.mapRect(boundsScreen)
            onSmartInkReady?.invoke(snapshot, boundsScreen)
        }
    }

    // Callbacks
    var onStateChanged: (() -> Unit)? = null
    var onSmartInkReady: ((List<BoardItem.StrokeItem>, RectF) -> Unit)? = null
    var onRequestTextInput: ((worldX: Float, worldY: Float, existing: BoardItem.TextItem?) -> Unit)? = null
    var onAnyTouchDown: (() -> Unit)? = null

    // Reusable Paints
    private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.DITHER_FLAG).apply {
        style = Paint.Style.STROKE
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
    }

    private val eraserPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeCap = Paint.Cap.ROUND
        strokeJoin = Paint.Join.ROUND
        xfermode = PorterDuffXfermode(PorterDuff.Mode.CLEAR)
    }

    private val bgPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val gridPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { strokeWidth = 1.5f }
    private val textPaint = TextPaint(Paint.ANTI_ALIAS_FLAG)
    private val selectionPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#38BDF8")
        style = Paint.Style.STROKE
        strokeWidth = 3f
        pathEffect = DashPathEffect(floatArrayOf(12f, 8f), 0f)
    }
    private val handlePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#38BDF8")
        style = Paint.Style.FILL
    }

    private val scaleDetector = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(detector: ScaleGestureDetector): Boolean {
            val factor = detector.scaleFactor
            val newScale = (currentScale * factor).coerceIn(0.25f, 5.0f)
            val actualFactor = newScale / currentScale
            currentScale = newScale

            val fx = detector.focusX
            val fy = detector.focusY
            viewMatrix.postScale(actualFactor, actualFactor, fx, fy)
            updatePanFromMatrix()
            bufferDirty = true
            invalidate()
            return true
        }
    })

    init {
        setLayerType(LAYER_TYPE_HARDWARE, null)
        isFocusable = true
        isFocusableInTouchMode = true
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        if (w > 0 && h > 0) {
            committedBitmap?.recycle()
            committedBitmap = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
            committedCanvas = Canvas(committedBitmap!!)
            bufferDirty = true
        }
    }

    private fun updatePanFromMatrix() {
        val values = FloatArray(9)
        viewMatrix.getValues(values)
        panX = values[Matrix.MTRANS_X]
        panY = values[Matrix.MTRANS_Y]
    }

    private fun screenToWorld(sx: Float, sy: Float): Pair<Float, Float> {
        viewMatrix.invert(inverseMatrix)
        val pt = floatArrayOf(sx, sy)
        inverseMatrix.mapPoints(pt)
        return pt[0] to pt[1]
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)

        // 1. Draw background directly on GPU canvas (fast, never erased by pixel eraser)
        drawBackground(canvas, currentPage.background, width.toFloat(), height.toFloat(), viewMatrix)
        drawPdfPageBackground(canvas, currentPage, width.toFloat(), height.toFloat(), viewMatrix)

        // 2. Rebuild committed buffer only when dirty (page switch, undo, zoom, pan, resize)
        if (bufferDirty) {
            rebuildCommittedBuffer()
            bufferDirty = false
        }

        // 3. Blit persistent committed bitmap in 1 GPU texture draw
        committedBitmap?.let { bmp ->
            canvas.drawBitmap(bmp, 0f, 0f, null)
        }

        // 4. Draw active stroke or shape directly on top for zero-lag 120Hz feedback
        if (isDrawing && activePoints.isNotEmpty()) {
            canvas.save()
            canvas.concat(viewMatrix)
            configurePaintForTool(currentTool, currentColor, currentStrokeWidth, strokePaint)
            if (currentTool == ToolType.ERASER_PIXEL) {
                // Show subtle eraser cursor ring on active draw
                strokePaint.color = if (currentPage.background.isDark) Color.argb(120, 255, 255, 255) else Color.argb(120, 0, 0, 0)
                strokePaint.strokeWidth = currentStrokeWidth * 2.5f
            }
            canvas.drawPath(activePath, strokePaint)
            canvas.restore()
        } else if (isDrawingShape) {
            canvas.save()
            canvas.concat(viewMatrix)
            configurePaintForTool(ToolType.PEN, currentColor, currentStrokeWidth, strokePaint)
            drawShapeGeometry(canvas, currentTool, shapeStartX, shapeStartY, shapeEndX, shapeEndY, strokePaint)
            canvas.restore()
        }

        // 5. Draw selection handles if an item is selected
        selectedItem?.let { item ->
            canvas.save()
            canvas.concat(viewMatrix)
            drawSelectionOverlay(canvas, item)
            canvas.restore()
        }
    }

    private fun rebuildCommittedBuffer() {
        val c = committedCanvas ?: return
        c.drawColor(Color.TRANSPARENT, PorterDuff.Mode.CLEAR)
        c.save()
        c.concat(viewMatrix)
        for (item in currentPage.items) {
            drawItemToCanvas(c, item)
        }
        c.restore()
    }

    private fun drawItemToCanvas(c: Canvas, item: BoardItem) {
        when (item) {
            is BoardItem.StrokeItem -> {
                if (item.isPixelEraser) {
                    eraserPaint.strokeWidth = item.strokeWidth * 2.5f
                    c.drawPath(item.path, eraserPaint)
                } else {
                    configurePaintForStroke(item, strokePaint)
                    c.drawPath(item.path, strokePaint)
                }
            }
            is BoardItem.ShapeItem -> {
                configurePaintForTool(ToolType.PEN, item.color, item.strokeWidth, strokePaint)
                drawShapeGeometry(c, item.shapeType, item.startX, item.startY, item.endX, item.endY, strokePaint)
            }
            is BoardItem.TextItem -> drawTextItem(c, item)
            is BoardItem.ImageItem -> drawImageItem(c, item)
        }
    }

    private fun configurePaintForTool(tool: ToolType, color: Int, width: Float, paint: Paint) {
        paint.xfermode = null
        paint.strokeWidth = width
        if (tool == ToolType.HIGHLIGHTER) {
            paint.color = Color.argb(95, Color.red(color), Color.green(color), Color.blue(color))
            paint.strokeWidth = width * 3.2f
        } else {
            paint.color = color
        }
    }

    private fun configurePaintForStroke(item: BoardItem.StrokeItem, paint: Paint) {
        paint.xfermode = null
        if (item.isHighlighter) {
            paint.color = Color.argb(95, Color.red(item.color), Color.green(item.color), Color.blue(item.color))
            paint.strokeWidth = item.strokeWidth * 3.2f
        } else {
            paint.color = item.color
            paint.strokeWidth = item.strokeWidth
        }
    }

    private fun drawTextItem(c: Canvas, item: BoardItem.TextItem) {
        c.save()
        val rect = getTextBounds(item)
        c.rotate(item.rotationDeg, rect.centerX(), rect.centerY())

        if (item.isSticky || item.bgColor != Color.TRANSPARENT) {
            bgPaint.color = if (item.bgColor != Color.TRANSPARENT) item.bgColor else Color.parseColor("#FEF08A")
            c.drawRoundRect(rect, 14f, 14f, bgPaint)
        }

        textPaint.color = item.color
        textPaint.textSize = item.fontSize
        val pad = if (item.isSticky) 18f else 8f
        val layoutWidth = max(60, (item.width - pad * 2).toInt())
        val layout = StaticLayout.Builder
            .obtain(item.text, 0, item.text.length, textPaint, layoutWidth)
            .setAlignment(Layout.Alignment.ALIGN_NORMAL)
            .setLineSpacing(4f, 1.1f)
            .build()
        c.translate(item.x + pad, item.y + pad)
        layout.draw(c)
        c.restore()
    }

    private fun drawImageItem(c: Canvas, item: BoardItem.ImageItem) {
        c.save()
        val cx = item.x + item.width * 0.5f
        val cy = item.y + item.height * 0.5f
        c.rotate(item.rotationDeg, cx, cy)
        val dst = RectF(item.x, item.y, item.x + item.width, item.y + item.height)
        c.drawBitmap(item.bitmap, null, dst, null)
        c.restore()
    }

    private fun getTextBounds(item: BoardItem.TextItem): RectF {
        textPaint.textSize = item.fontSize
        val pad = if (item.isSticky) 18f else 8f
        val layoutWidth = max(60, (item.width - pad * 2).toInt())
        val layout = StaticLayout.Builder
            .obtain(item.text, 0, item.text.length, textPaint, layoutWidth)
            .build()
        val h = max(item.fontSize * 1.6f, layout.height + pad * 2)
        return RectF(item.x, item.y, item.x + item.width, item.y + h)
    }

    private fun drawSelectionOverlay(c: Canvas, item: BoardItem) {
        val rect = when (item) {
            is BoardItem.TextItem -> getTextBounds(item)
            is BoardItem.ImageItem -> RectF(item.x, item.y, item.x + item.width, item.y + item.height)
            else -> return
        }
        val rot = when (item) {
            is BoardItem.TextItem -> item.rotationDeg
            is BoardItem.ImageItem -> item.rotationDeg
            else -> 0f
        }
        c.save()
        c.rotate(rot, rect.centerX(), rect.centerY())
        c.drawRect(rect, selectionPaint)
        // Resize handle (bottom-right)
        c.drawCircle(rect.right, rect.bottom, 16f / currentScale, handlePaint)
        // Rotate handle (top-center)
        c.drawLine(rect.centerX(), rect.top, rect.centerX(), rect.top - 36f / currentScale, selectionPaint)
        c.drawCircle(rect.centerX(), rect.top - 36f / currentScale, 14f / currentScale, handlePaint)
        c.restore()
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (event.actionMasked == MotionEvent.ACTION_DOWN) {
            onAnyTouchDown?.invoke()
        }

        // Palm rejection: ignore oversized non-stylus touches
        val actionIndex = event.actionIndex
        if (event.getToolType(actionIndex) != MotionEvent.TOOL_TYPE_STYLUS &&
            event.getTouchMajor(actionIndex) > 130f &&
            event.pointerCount == 1
        ) {
            return true
        }

        scaleDetector.onTouchEvent(event)

        if (event.pointerCount >= 2) {
            handleMultitouchPan(event)
            return true
        }

        if (isMultitouch && event.actionMasked == MotionEvent.ACTION_UP) {
            isMultitouch = false
            activePointerId = MotionEvent.INVALID_POINTER_ID
            return true
        }
        if (isMultitouch) return true

        val (wx, wy) = screenToWorld(event.x, event.y)

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                activePointerId = event.getPointerId(0)
                strokeStartTime = System.currentTimeMillis()
                smartInkHandler.removeCallbacks(smartInkRunnable)

                when {
                    currentTool == ToolType.TEXT -> {
                        val hit = findTextOrImageAt(wx, wy) as? BoardItem.TextItem
                        onRequestTextInput?.invoke(wx, wy, hit)
                    }
                    currentTool == ToolType.SELECT -> handleSelectDown(wx, wy)
                    currentTool == ToolType.ERASER_STROKE -> {
                        eraseStrokesAt(wx, wy)
                        isDrawing = true
                    }
                    isShapeTool(currentTool) -> {
                        shapeStartX = wx
                        shapeStartY = wy
                        shapeEndX = wx
                        shapeEndY = wy
                        isDrawingShape = true
                    }
                    else -> {
                        isDrawing = true
                        activePoints.clear()
                        activePath.reset()
                        activePoints.add(BoardPoint(wx, wy))
                        activePath.moveTo(wx, wy)
                        lastTouchX = wx
                        lastTouchY = wy
                    }
                }
                invalidate()
            }

            MotionEvent.ACTION_MOVE -> {
                if (event.getPointerId(0) != activePointerId) return true
                when {
                    currentTool == ToolType.SELECT -> handleSelectMove(wx, wy)
                    currentTool == ToolType.ERASER_STROKE && isDrawing -> {
                        for (h in 0 until event.historySize) {
                            val (hwx, hwy) = screenToWorld(event.getHistoricalX(h), event.getHistoricalY(h))
                            eraseStrokesAt(hwx, hwy)
                        }
                        eraseStrokesAt(wx, wy)
                    }
                    isDrawingShape -> {
                        shapeEndX = wx
                        shapeEndY = wy
                        invalidate()
                    }
                    isDrawing -> {
                        // Process 120Hz batched historical points for zero-gap curves
                        for (h in 0 until event.historySize) {
                            val (hwx, hwy) = screenToWorld(event.getHistoricalX(h), event.getHistoricalY(h))
                            appendSmoothPoint(hwx, hwy, event.getHistoricalEventTime(h))
                        }
                        appendSmoothPoint(wx, wy, event.eventTime)
                        invalidate()
                    }
                }
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                when {
                    currentTool == ToolType.SELECT -> {
                        if (dragMode == DragMode.NONE && selectedItem is BoardItem.TextItem) {
                            // Tap on selected text -> edit
                            val t = selectedItem as BoardItem.TextItem
                            if (hypot((wx - dragStartWorldX).toDouble(), (wy - dragStartWorldY).toDouble()) < 12.0) {
                                onRequestTextInput?.invoke(t.x, t.y, t)
                            }
                        }
                        dragMode = DragMode.NONE
                    }
                    isDrawingShape -> {
                        isDrawingShape = false
                        if (hypot((shapeEndX - shapeStartX).toDouble(), (shapeEndY - shapeStartY).toDouble()) > 6.0) {
                            val shape = BoardItem.ShapeItem(
                                shapeType = currentTool,
                                startX = shapeStartX,
                                startY = shapeStartY,
                                endX = shapeEndX,
                                endY = shapeEndY,
                                color = currentColor,
                                strokeWidth = currentStrokeWidth
                            )
                            commitItem(shape)
                        }
                        invalidate()
                    }
                    isDrawing -> {
                        isDrawing = false
                        if (currentTool != ToolType.ERASER_STROKE && activePoints.isNotEmpty()) {
                            val stroke = BoardItem.StrokeItem(
                                points = activePoints.toList(),
                                color = currentColor,
                                strokeWidth = currentStrokeWidth,
                                isHighlighter = currentTool == ToolType.HIGHLIGHTER,
                                isPixelEraser = currentTool == ToolType.ERASER_PIXEL
                            )
                            commitItem(stroke)

                            if (smartInkEnabled && currentTool == ToolType.PEN) {
                                smartInkStrokes.add(stroke)
                                smartInkHandler.postDelayed(smartInkRunnable, 600L)
                            }
                        }
                        activePoints.clear()
                        activePath.reset()
                        invalidate()
                    }
                }
                activePointerId = MotionEvent.INVALID_POINTER_ID
            }
        }
        return true
    }

    private fun handleMultitouchPan(event: MotionEvent) {
        // Cancel any accidental single-finger dot started right before 2nd finger touched
        if (!isMultitouch) {
            isMultitouch = true
            if (isDrawing && System.currentTimeMillis() - strokeStartTime < 150) {
                isDrawing = false
                activePoints.clear()
                activePath.reset()
            }
            isDrawingShape = false
            prevPanMidX = (event.getX(0) + event.getX(1)) * 0.5f
            prevPanMidY = (event.getY(0) + event.getY(1)) * 0.5f
            invalidate()
            return
        }

        if (event.actionMasked == MotionEvent.ACTION_MOVE && event.pointerCount >= 2) {
            val midX = (event.getX(0) + event.getX(1)) * 0.5f
            val midY = (event.getY(0) + event.getY(1)) * 0.5f
            val dx = midX - prevPanMidX
            val dy = midY - prevPanMidY
            prevPanMidX = midX
            prevPanMidY = midY
            viewMatrix.postTranslate(dx, dy)
            updatePanFromMatrix()
            bufferDirty = true
            invalidate()
        }
    }

    private fun appendSmoothPoint(wx: Float, wy: Float, time: Long) {
        val dx = wx - lastTouchX
        val dy = wy - lastTouchY
        if (dx * dx + dy * dy < 1.5f) return
        val midX = (lastTouchX + wx) * 0.5f
        val midY = (lastTouchY + wy) * 0.5f
        activePath.quadTo(lastTouchX, lastTouchY, midX, midY)
        activePoints.add(BoardPoint(wx, wy, time))
        lastTouchX = wx
        lastTouchY = wy
    }

    private fun commitItem(item: BoardItem) {
        currentPage.items.add(item)
        currentPage.undoStack.addLast(BoardAction.AddItem(item))
        currentPage.redoStack.clear()

        // Incremental draw onto committedCanvas (no full buffer rebuild!)
        committedCanvas?.let { c ->
            c.save()
            c.concat(viewMatrix)
            drawItemToCanvas(c, item)
            c.restore()
        }
        onStateChanged?.invoke()
    }

    private fun eraseStrokesAt(wx: Float, wy: Float) {
        val radius = max(20f, currentStrokeWidth * 2.5f)
        val hitRect = RectF(wx - radius, wy - radius, wx + radius, wy + radius)
        val removed = currentPage.items.filter { item ->
            when (item) {
                is BoardItem.StrokeItem -> !item.isPixelEraser && RectF.intersects(item.bounds, hitRect) &&
                    item.points.any { pt -> hypot((pt.x - wx).toDouble(), (pt.y - wy).toDouble()) <= radius }
                is BoardItem.ShapeItem -> {
                    val r = RectF(min(item.startX, item.endX), min(item.startY, item.endY),
                        max(item.startX, item.endX), max(item.startY, item.endY))
                    r.inset(-radius, -radius)
                    r.contains(wx, wy)
                }
                else -> false
            }
        }
        if (removed.isNotEmpty()) {
            currentPage.items.removeAll(removed.toSet())
            currentPage.undoStack.addLast(BoardAction.RemoveItems(removed))
            currentPage.redoStack.clear()
            bufferDirty = true
            invalidate()
            onStateChanged?.invoke()
        }
    }

    private fun handleSelectDown(wx: Float, wy: Float) {
        dragStartWorldX = wx
        dragStartWorldY = wy
        selectedItem?.let { sel ->
            val rect = when (sel) {
                is BoardItem.TextItem -> getTextBounds(sel)
                is BoardItem.ImageItem -> RectF(sel.x, sel.y, sel.x + sel.width, sel.y + sel.height)
                else -> null
            }
            if (rect != null) {
                val handleR = 32f / currentScale
                if (hypot((wx - rect.right).toDouble(), (wy - rect.bottom).toDouble()) <= handleR) {
                    dragMode = DragMode.RESIZE
                    origW = rect.width()
                    origH = rect.height()
                    return
                }
                if (hypot((wx - rect.centerX()).toDouble(), (wy - (rect.top - 36f / currentScale)).toDouble()) <= handleR) {
                    dragMode = DragMode.ROTATE
                    origRot = if (sel is BoardItem.TextItem) sel.rotationDeg else (sel as BoardItem.ImageItem).rotationDeg
                    return
                }
            }
        }

        val hit = findTextOrImageAt(wx, wy)
        selectedItem = hit
        if (hit != null) {
            dragMode = DragMode.MOVE
            origX = if (hit is BoardItem.TextItem) hit.x else (hit as BoardItem.ImageItem).x
            origY = if (hit is BoardItem.TextItem) hit.y else (hit as BoardItem.ImageItem).y
        } else {
            dragMode = DragMode.NONE
        }
    }

    private fun handleSelectMove(wx: Float, wy: Float) {
        val sel = selectedItem ?: return
        val dx = wx - dragStartWorldX
        val dy = wy - dragStartWorldY
        when (dragMode) {
            DragMode.MOVE -> {
                when (sel) {
                    is BoardItem.TextItem -> { sel.x = origX + dx; sel.y = origY + dy }
                    is BoardItem.ImageItem -> { sel.x = origX + dx; sel.y = origY + dy }
                    else -> {}
                }
                bufferDirty = true
                invalidate()
            }
            DragMode.RESIZE -> {
                when (sel) {
                    is BoardItem.TextItem -> sel.width = max(120f, origW + dx)
                    is BoardItem.ImageItem -> {
                        val ratio = origH / max(1f, origW)
                        sel.width = max(80f, origW + dx)
                        sel.height = sel.width * ratio
                    }
                    else -> {}
                }
                bufferDirty = true
                invalidate()
            }
            DragMode.ROTATE -> {
                val rect = when (sel) {
                    is BoardItem.TextItem -> getTextBounds(sel)
                    is BoardItem.ImageItem -> RectF(sel.x, sel.y, sel.x + sel.width, sel.y + sel.height)
                    else -> return
                }
                val angle = Math.toDegrees(atan2((wy - rect.centerY()).toDouble(), (wx - rect.centerX()).toDouble())).toFloat() + 90f
                when (sel) {
                    is BoardItem.TextItem -> sel.rotationDeg = angle
                    is BoardItem.ImageItem -> sel.rotationDeg = angle
                    else -> {}
                }
                bufferDirty = true
                invalidate()
            }
            DragMode.NONE -> {}
        }
    }

    private fun findTextOrImageAt(wx: Float, wy: Float): BoardItem? {
        for (item in currentPage.items.asReversed()) {
            when (item) {
                is BoardItem.TextItem -> if (getTextBounds(item).contains(wx, wy)) return item
                is BoardItem.ImageItem -> if (RectF(item.x, item.y, item.x + item.width, item.y + item.height).contains(wx, wy)) return item
                else -> {}
            }
        }
        return null
    }

    private fun isShapeTool(t: ToolType): Boolean =
        t == ToolType.SHAPE_LINE || t == ToolType.SHAPE_ARROW || t == ToolType.SHAPE_RECT ||
            t == ToolType.SHAPE_CIRCLE || t == ToolType.SHAPE_TRIANGLE

    // Public API for Toolbar & Activities

    fun addOrUpdateTextItem(text: String, worldX: Float, worldY: Float, existing: BoardItem.TextItem?, isSticky: Boolean = false) {
        if (existing != null) {
            existing.text = text
            bufferDirty = true
            invalidate()
        } else if (text.isNotBlank()) {
            val textColor = if (isSticky) Color.parseColor("#1E293B")
            else if (currentPage.background.isDark) Color.WHITE else Color.parseColor("#0F172A")
            val item = BoardItem.TextItem(
                text = text,
                x = worldX,
                y = worldY,
                color = textColor,
                isSticky = isSticky,
                bgColor = if (isSticky) Color.parseColor("#FEF08A") else Color.TRANSPARENT
            )
            commitItem(item)
            invalidate()
        }
    }

    fun addImageBitmap(bitmap: Bitmap) {
        val maxDim = 640f
        val scale = min(maxDim / bitmap.width, maxDim / bitmap.height).coerceAtMost(1f)
        val w = bitmap.width * scale
        val h = bitmap.height * scale
        val (cx, cy) = screenToWorld(width * 0.5f, height * 0.5f)
        val item = BoardItem.ImageItem(
            bitmap = bitmap,
            x = cx - w * 0.5f,
            y = cy - h * 0.5f,
            width = w,
            height = h
        )
        commitItem(item)
        currentTool = ToolType.SELECT
        selectedItem = item
        invalidate()
    }

    fun convertSmartInkToText(strokesToReplace: List<BoardItem.StrokeItem>, recognizedText: String) {
        if (recognizedText.isBlank() || strokesToReplace.isEmpty()) return
        val bounds = RectF()
        strokesToReplace.forEachIndexed { i, s ->
            if (i == 0) bounds.set(s.bounds) else bounds.union(s.bounds)
        }
        val textColor = if (currentPage.background.isDark) Color.WHITE else Color.parseColor("#0F172A")
        val textItem = BoardItem.TextItem(
            text = recognizedText,
            x = bounds.left,
            y = bounds.top,
            width = max(260f, bounds.width()),
            fontSize = max(32f, min(72f, bounds.height() * 0.65f)),
            color = textColor
        )
        currentPage.items.removeAll(strokesToReplace.toSet())
        currentPage.items.add(textItem)
        currentPage.undoStack.addLast(BoardAction.ReplaceItems(strokesToReplace, textItem))
        currentPage.redoStack.clear()
        smartInkStrokes.clear()
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
    }

    fun clearSmartInkBuffer() {
        smartInkStrokes.clear()
    }

    fun undo(): Boolean {
        val action = currentPage.undoStack.removeLastOrNull() ?: return false
        when (action) {
            is BoardAction.AddItem -> currentPage.items.remove(action.item)
            is BoardAction.RemoveItems -> currentPage.items.addAll(action.items)
            is BoardAction.ReplaceItems -> {
                currentPage.items.remove(action.added)
                currentPage.items.addAll(action.removed)
            }
            is BoardAction.ClearAll -> currentPage.items.addAll(action.previousItems)
        }
        currentPage.redoStack.addLast(action)
        selectedItem = null
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
        return true
    }

    fun redo(): Boolean {
        val action = currentPage.redoStack.removeLastOrNull() ?: return false
        when (action) {
            is BoardAction.AddItem -> currentPage.items.add(action.item)
            is BoardAction.RemoveItems -> currentPage.items.removeAll(action.items.toSet())
            is BoardAction.ReplaceItems -> {
                currentPage.items.removeAll(action.removed.toSet())
                currentPage.items.add(action.added)
            }
            is BoardAction.ClearAll -> currentPage.items.clear()
        }
        currentPage.undoStack.addLast(action)
        selectedItem = null
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
        return true
    }

    fun clearBoard() {
        if (currentPage.items.isEmpty()) return
        val prev = currentPage.items.toList()
        currentPage.items.clear()
        currentPage.undoStack.addLast(BoardAction.ClearAll(prev))
        currentPage.redoStack.clear()
        selectedItem = null
        smartInkStrokes.clear()
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
    }

    fun setBackground(bg: BoardBackground) {
        currentPage.background = bg
        if (bg.isDark && currentColor == Color.parseColor("#0F172A")) {
            currentColor = Color.WHITE
        } else if (!bg.isDark && currentColor == Color.WHITE) {
            currentColor = Color.parseColor("#0F172A")
        }
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
    }

    fun addPage() {
        val newBg = currentPage.background
        pages.add(BoardPage(background = newBg))
        currentPageIndex = pages.lastIndex
        resetViewportAndSwitch()
    }

    fun prevPage() {
        if (currentPageIndex > 0) {
            currentPageIndex--
            resetViewportAndSwitch()
        }
    }

    fun nextPage() {
        if (currentPageIndex < pages.lastIndex) {
            currentPageIndex++
            resetViewportAndSwitch()
        }
    }

    fun switchToPage(index: Int) {
        if (index in pages.indices && index != currentPageIndex) {
            currentPageIndex = index
            resetViewportAndSwitch()
        }
    }

    fun deletePage(index: Int): Boolean {
        if (pages.size <= 1 || index !in pages.indices) return false
        pages.removeAt(index)
        if (currentPageIndex >= pages.size) {
            currentPageIndex = pages.lastIndex
        } else if (index < currentPageIndex) {
            currentPageIndex--
        }
        resetViewportAndSwitch()
        return true
    }

    fun resetZoom() {
        viewMatrix.reset()
        currentScale = 1f
        panX = 0f
        panY = 0f
        bufferDirty = true
        invalidate()
    }

    private fun resetViewportAndSwitch() {
        selectedItem = null
        smartInkStrokes.clear()
        bufferDirty = true
        invalidate()
        onStateChanged?.invoke()
    }

    fun loadPdfPages(pdfFilePath: String, pageCount: Int) {
        if (pageCount <= 0) return
        val newPages = (0 until pageCount).map { idx ->
            BoardPage(
                background = BoardBackground.PURE_WHITE,
                pdfFilePath = pdfFilePath,
                pdfPageIndex = idx
            )
        }
        val currentIsEmpty = pages.size == 1 &&
            currentPage.items.isEmpty() &&
            currentPage.pdfFilePath == null

        if (currentIsEmpty) {
            pages.clear()
            pages.addAll(newPages)
            currentPageIndex = 0
        } else {
            val insertAt = currentPageIndex + 1
            pages.addAll(insertAt, newPages)
            currentPageIndex = insertAt
        }

        if (currentColor == Color.WHITE) {
            currentColor = Color.parseColor("#0F172A")
        }
        resetZoom()
        resetViewportAndSwitch()
    }

    private fun getOrRenderPdfPageBitmap(page: BoardPage): Bitmap? {
        val path = page.pdfFilePath ?: return null
        val pageIdx = page.pdfPageIndex
        if (pageIdx < 0) return null
        val key = "$path#$pageIdx"
        pdfBitmapCache.get(key)?.let { cached ->
            if (!cached.isRecycled) return cached
        }
        val file = File(path)
        if (!file.exists()) return null
        return try {
            ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY).use { pfd ->
                PdfRenderer(pfd).use { renderer ->
                    if (pageIdx >= renderer.pageCount) return null
                    renderer.openPage(pageIdx).use { pdfPage ->
                        val maxEdge = 2048f
                        val scale = min(maxEdge / max(1, pdfPage.width), maxEdge / max(1, pdfPage.height))
                            .coerceIn(1f, 3f)
                        val w = (pdfPage.width * scale).roundToInt().coerceIn(1, 2048)
                        val h = (pdfPage.height * scale).roundToInt().coerceIn(1, 2048)
                        val bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
                        bmp.eraseColor(Color.WHITE)
                        pdfPage.render(bmp, null, null, PdfRenderer.Page.RENDER_MODE_FOR_DISPLAY)
                        pdfBitmapCache.put(key, bmp)
                        bmp
                    }
                }
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun drawPdfPageBackground(
        canvas: Canvas,
        page: BoardPage,
        viewWidth: Float,
        viewHeight: Float,
        matrix: Matrix
    ) {
        val bmp = getOrRenderPdfPageBitmap(page) ?: return
        if (viewWidth <= 0f || viewHeight <= 0f) return
        val fitScale = min((viewWidth * 0.96f) / bmp.width, (viewHeight * 0.96f) / bmp.height)
        val drawW = bmp.width * fitScale
        val drawH = bmp.height * fitScale
        val dx = (viewWidth - drawW) * 0.5f
        val dy = (viewHeight - drawH) * 0.5f
        val destRect = RectF(dx, dy, dx + drawW, dy + drawH)
        canvas.save()
        canvas.concat(matrix)
        canvas.drawBitmap(bmp, null, destRect, pdfBitmapPaint)
        canvas.restore()
    }

    fun renderPageToBitmap(pageIndex: Int, outWidth: Int, outHeight: Int): Bitmap {
        val page = pages[pageIndex]
        val bmp = Bitmap.createBitmap(outWidth, outHeight, Bitmap.Config.ARGB_8888)
        val c = Canvas(bmp)
        val scaleX = outWidth / max(1f, width.toFloat())
        val scaleY = outHeight / max(1f, height.toFloat())
        val scale = min(scaleX, scaleY)
        val m = Matrix().apply { postScale(scale, scale) }

        drawBackground(c, page.background, outWidth.toFloat(), outHeight.toFloat(), m)
        drawPdfPageBackground(c, page, outWidth.toFloat(), outHeight.toFloat(), Matrix())
        c.save()
        c.concat(m)
        for (item in page.items) {
            drawItemToCanvas(c, item)
        }
        c.restore()
        return bmp
    }

    companion object {
        fun drawBackground(c: Canvas, bg: BoardBackground, w: Float, h: Float, matrix: Matrix) {
            val bgColor = if (bg.isDark) Color.parseColor("#090D16") else Color.parseColor("#FFFFFF")
            c.drawColor(bgColor)
            if (bg == BoardBackground.SOLID_BLACK || bg == BoardBackground.PURE_WHITE) return

            val values = FloatArray(9)
            matrix.getValues(values)
            val scale = values[Matrix.MSCALE_X].coerceAtLeast(0.2f)
            val tx = values[Matrix.MTRANS_X]
            val ty = values[Matrix.MTRANS_Y]
            val step = 56f * scale

            val lineColor = Color.parseColor("#E2E8F0")
            val dotColor = Color.parseColor("#CBD5E1")
            val paint = Paint(Paint.ANTI_ALIAS_FLAG)

            when (bg) {
                BoardBackground.RULED_LINES -> {
                    paint.color = lineColor
                    paint.strokeWidth = 1.5f
                    var y = (ty % step)
                    if (y < 0) y += step
                    while (y < h) {
                        c.drawLine(0f, y, w, y, paint)
                        y += step
                    }
                }
                BoardBackground.GRID_GRAPH -> {
                    paint.color = lineColor
                    paint.strokeWidth = 1.2f
                    var x = (tx % step)
                    if (x < 0) x += step
                    while (x < w) {
                        c.drawLine(x, 0f, x, h, paint)
                        x += step
                    }
                    var y = (ty % step)
                    if (y < 0) y += step
                    while (y < h) {
                        c.drawLine(0f, y, w, y, paint)
                        y += step
                    }
                }
                BoardBackground.DOTTED_GRID -> {
                    paint.color = dotColor
                    paint.style = Paint.Style.FILL
                    val r = max(2f, 2.5f * scale)
                    var x = (tx % step)
                    if (x < 0) x += step
                    while (x < w) {
                        var y = (ty % step)
                        if (y < 0) y += step
                        while (y < h) {
                            c.drawCircle(x, y, r, paint)
                            y += step
                        }
                        x += step
                    }
                }
                else -> {}
            }
        }

        fun drawShapeGeometry(
            c: Canvas,
            type: ToolType,
            sx: Float,
            sy: Float,
            ex: Float,
            ey: Float,
            paint: Paint
        ) {
            when (type) {
                ToolType.SHAPE_LINE -> c.drawLine(sx, sy, ex, ey, paint)
                ToolType.SHAPE_ARROW -> {
                    c.drawLine(sx, sy, ex, ey, paint)
                    val angle = atan2((ey - sy).toDouble(), (ex - sx).toDouble())
                    val headLen = max(22f, paint.strokeWidth * 4f)
                    val a1 = angle - Math.toRadians(28.0)
                    val a2 = angle + Math.toRadians(28.0)
                    c.drawLine(ex, ey, (ex - headLen * cos(a1)).toFloat(), (ey - headLen * sin(a1)).toFloat(), paint)
                    c.drawLine(ex, ey, (ex - headLen * cos(a2)).toFloat(), (ey - headLen * sin(a2)).toFloat(), paint)
                }
                ToolType.SHAPE_RECT -> {
                    c.drawRect(min(sx, ex), min(sy, ey), max(sx, ex), max(sy, ey), paint)
                }
                ToolType.SHAPE_CIRCLE -> {
                    val cx = (sx + ex) * 0.5f
                    val cy = (sy + ey) * 0.5f
                    val rx = abs(ex - sx) * 0.5f
                    val ry = abs(ey - sy) * 0.5f
                    c.drawOval(cx - rx, cy - ry, cx + rx, cy + ry, paint)
                }
                ToolType.SHAPE_TRIANGLE -> {
                    val path = Path().apply {
                        moveTo((sx + ex) * 0.5f, min(sy, ey))
                        lineTo(min(sx, ex), max(sy, ey))
                        lineTo(max(sx, ex), max(sy, ey))
                        close()
                    }
                    c.drawPath(path, paint)
                }
                else -> {}
            }
        }
    }
}
