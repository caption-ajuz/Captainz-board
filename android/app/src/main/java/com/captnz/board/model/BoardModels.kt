package com.captnz.board.model

import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.Path
import android.graphics.RectF
import java.util.UUID

enum class ToolType {
    PEN,
    HIGHLIGHTER,
    ERASER_STROKE,
    ERASER_PIXEL,
    SELECT,
    SHAPE_LINE,
    SHAPE_ARROW,
    SHAPE_RECT,
    SHAPE_CIRCLE,
    SHAPE_TRIANGLE,
    TEXT
}

enum class BoardBackground(val label: String) {
    SOLID_BLACK("Solid Black"),
    PURE_WHITE("Pure White"),
    RULED_LINES("Ruled Lines"),
    GRID_GRAPH("Grid / Graph"),
    DOTTED_GRID("Dotted Grid");

    val isDark: Boolean
        get() = this == SOLID_BLACK
}

data class BoardPoint(
    val x: Float,
    val y: Float,
    val t: Long = System.currentTimeMillis()
)

sealed class BoardItem {
    abstract val id: String

    data class StrokeItem(
        override val id: String = UUID.randomUUID().toString(),
        val points: List<BoardPoint>,
        val color: Int,
        val strokeWidth: Float,
        val isHighlighter: Boolean = false,
        val isPixelEraser: Boolean = false
    ) : BoardItem() {
        val path: Path = buildSmoothPath(points)
        val bounds: RectF = RectF().apply {
            path.computeBounds(this, true)
            val pad = strokeWidth / 2f + 8f
            inset(-pad, -pad)
        }

        companion object {
            fun buildSmoothPath(pts: List<BoardPoint>): Path {
                val p = Path()
                if (pts.isEmpty()) return p
                p.moveTo(pts[0].x, pts[0].y)
                if (pts.size == 1) {
                    p.lineTo(pts[0].x + 0.1f, pts[0].y + 0.1f)
                    return p
                }
                var prevX = pts[0].x
                var prevY = pts[0].y
                for (i in 1 until pts.size) {
                    val currX = pts[i].x
                    val currY = pts[i].y
                    val midX = (prevX + currX) * 0.5f
                    val midY = (prevY + currY) * 0.5f
                    p.quadTo(prevX, prevY, midX, midY)
                    prevX = currX
                    prevY = currY
                }
                p.lineTo(prevX, prevY)
                return p
            }
        }
    }

    data class ShapeItem(
        override val id: String = UUID.randomUUID().toString(),
        val shapeType: ToolType,
        var startX: Float,
        var startY: Float,
        var endX: Float,
        var endY: Float,
        val color: Int,
        val strokeWidth: Float
    ) : BoardItem()

    data class TextItem(
        override val id: String = UUID.randomUUID().toString(),
        var text: String,
        var x: Float,
        var y: Float,
        var width: Float = 420f,
        var fontSize: Float = 36f,
        var color: Int = Color.WHITE,
        var rotationDeg: Float = 0f,
        var isSticky: Boolean = false,
        var bgColor: Int = Color.TRANSPARENT
    ) : BoardItem()

    data class ImageItem(
        override val id: String = UUID.randomUUID().toString(),
        val bitmap: Bitmap,
        var x: Float,
        var y: Float,
        var width: Float,
        var height: Float,
        var rotationDeg: Float = 0f
    ) : BoardItem()
}

sealed class BoardAction {
    data class AddItem(val item: BoardItem) : BoardAction()
    data class RemoveItems(val items: List<BoardItem>) : BoardAction()
    data class ReplaceItems(val removed: List<BoardItem>, val added: BoardItem) : BoardAction()
    data class ClearAll(val previousItems: List<BoardItem>) : BoardAction()
}

class BoardPage(
    val id: String = UUID.randomUUID().toString(),
    var background: BoardBackground = BoardBackground.SOLID_BLACK,
    var pdfFilePath: String? = null,
    var pdfPageIndex: Int = -1
) {
    val items: MutableList<BoardItem> = mutableListOf()
    val undoStack: ArrayDeque<BoardAction> = ArrayDeque()
    val redoStack: ArrayDeque<BoardAction> = ArrayDeque()
}
