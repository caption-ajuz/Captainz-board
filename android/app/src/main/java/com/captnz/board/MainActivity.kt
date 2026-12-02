package com.captnz.board

import android.app.AlertDialog
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.graphics.pdf.PdfRenderer
import android.net.Uri
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.*
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.lifecycleScope
import com.captnz.board.canvas.BoardCanvasView
import com.captnz.board.databinding.ActivityMainBinding
import com.captnz.board.export.PdfExportAndShare
import com.captnz.board.ink.SmartInkRecognizer
import com.captnz.board.model.BoardBackground
import com.captnz.board.model.BoardItem
import com.captnz.board.model.ToolType
import com.captnz.board.update.GitHubUpdateChecker
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private val smartInkRecognizer = SmartInkRecognizer()
    private var pendingSmartInkStrokes: List<BoardItem.StrokeItem> = emptyList()
    private var pendingSmartInkText: String = ""

    private val quickColors = listOf(
        Color.WHITE,
        Color.parseColor("#0F172A"),
        Color.parseColor("#38BDF8"),
        Color.parseColor("#4ADE80"),
        Color.parseColor("#FACC15"),
        Color.parseColor("#F87171"),
        Color.parseColor("#C084FC")
    )

    private val pickImageLauncher = registerForActivityResult(ActivityResultContracts.GetContent()) { uri ->
        uri?.let { loadImageFromUri(it) }
    }

    private val pickPdfLauncher = registerForActivityResult(ActivityResultContracts.GetContent()) { uri ->
        uri?.let { loadPdfFromUri(it) }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        enableImmersiveFullscreen()
        applySafeAreaInsets()
        setupColorPalette()
        setupToolbar()
        setupTopBars()
        setupCanvasCallbacks()
        handleIncomingIntent(intent)
        checkForGitHubUpdates()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIncomingIntent(intent)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) enableImmersiveFullscreen()
    }

    override fun onDestroy() {
        super.onDestroy()
        smartInkRecognizer.close()
    }

    private fun enableImmersiveFullscreen() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        val controller = WindowInsetsControllerCompat(window, binding.root)
        controller.hide(WindowInsetsCompat.Type.systemBars())
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
    }

    private fun applySafeAreaInsets() {
        val baseMarginPx = (14 * resources.displayMetrics.density).toInt()
        ViewCompat.setOnApplyWindowInsetsListener(binding.root) { _, windowInsets ->
            val insets = windowInsets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout()
            )
            (binding.topLeftBar.layoutParams as? FrameLayout.LayoutParams)?.let { lp ->
                lp.topMargin = baseMarginPx + insets.top
                lp.marginStart = baseMarginPx + insets.left
                binding.topLeftBar.layoutParams = lp
            }
            (binding.topRightBar.layoutParams as? FrameLayout.LayoutParams)?.let { lp ->
                lp.topMargin = baseMarginPx + insets.top
                lp.marginEnd = baseMarginPx + insets.right
                binding.topRightBar.layoutParams = lp
            }
            (binding.updateBanner.layoutParams as? FrameLayout.LayoutParams)?.let { lp ->
                lp.topMargin = baseMarginPx + insets.top
                binding.updateBanner.layoutParams = lp
            }
            (binding.bottomToolbarContainer.layoutParams as? FrameLayout.LayoutParams)?.let { lp ->
                lp.bottomMargin = baseMarginPx + insets.bottom
                lp.marginStart = baseMarginPx + insets.left
                lp.marginEnd = baseMarginPx + insets.right
                binding.bottomToolbarContainer.layoutParams = lp
            }
            windowInsets
        }
    }

    private fun setupColorPalette() {
        val container = binding.colorPaletteContainer
        container.removeAllViews()
        val sizePx = (26 * resources.displayMetrics.density).toInt()
        val marginPx = (5 * resources.displayMetrics.density).toInt()

        for (color in quickColors) {
            val dot = View(this).apply {
                layoutParams = LinearLayout.LayoutParams(sizePx, sizePx).apply {
                    setMargins(marginPx, 0, marginPx, 0)
                }
                background = GradientDrawable().apply {
                    shape = GradientDrawable.OVAL
                    setColor(color)
                    setStroke(3, Color.parseColor("#66FFFFFF"))
                }
                setOnClickListener {
                    binding.boardCanvas.currentColor = color
                    if (binding.boardCanvas.currentTool == ToolType.ERASER_STROKE ||
                        binding.boardCanvas.currentTool == ToolType.ERASER_PIXEL ||
                        binding.boardCanvas.currentTool == ToolType.SELECT
                    ) {
                        selectTool(ToolType.PEN)
                    }
                }
            }
            container.addView(dot)
        }

        // Custom color picker button
        val customBtn = TextView(this).apply {
            layoutParams = LinearLayout.LayoutParams(sizePx, sizePx).apply {
                setMargins(marginPx, 0, marginPx, 0)
            }
            text = "+"
            gravity = Gravity.CENTER
            setTextColor(Color.WHITE)
            textSize = 14f
            background = GradientDrawable().apply {
                shape = GradientDrawable.OVAL
                setColor(Color.parseColor("#334155"))
                setStroke(2, Color.parseColor("#94A3B8"))
            }
            setOnClickListener { showCustomColorPickerDialog() }
        }
        container.addView(customBtn)
    }

    private fun setupToolbar() {
        binding.toolPen.setOnClickListener { selectTool(ToolType.PEN) }
        binding.toolHighlighter.setOnClickListener { selectTool(ToolType.HIGHLIGHTER) }
        binding.toolEraser.setOnClickListener { showEraserModeMenu(it) }
        binding.toolSelect.setOnClickListener { selectTool(ToolType.SELECT) }
        binding.toolShapes.setOnClickListener { showShapesMenu(it) }
        binding.toolText.setOnClickListener { selectTool(ToolType.TEXT) }

        binding.btnStrokeSize.setOnClickListener {
            binding.strokeOptionsBar.visibility =
                if (binding.strokeOptionsBar.visibility == View.VISIBLE) View.GONE else View.VISIBLE
        }

        binding.seekStrokeWidth.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                val width = progress.coerceAtLeast(2)
                binding.boardCanvas.currentStrokeWidth = width.toFloat()
                binding.tvStrokeWidth.text = width.toString()
            }
            override fun onStartTrackingTouch(seekBar: SeekBar?) {}
            override fun onStopTrackingTouch(seekBar: SeekBar?) {}
        })

        binding.btnUndo.setOnClickListener { binding.boardCanvas.undo() }
        binding.btnRedo.setOnClickListener { binding.boardCanvas.redo() }
    }

    private fun updateSmartInkLabel(enabled: Boolean) {
        val compact = resources.configuration.screenWidthDp < 540
        binding.btnSmartInk.text = if (compact) {
            if (enabled) "Ink: ON" else "Ink: OFF"
        } else {
            if (enabled) "Smart Ink: ON" else "Smart Ink: OFF"
        }
        binding.btnSmartInk.setTextColor(
            Color.parseColor(if (enabled) "#38BDF8" else "#94A3B8")
        )
    }

    private fun setupTopBars() {
        val compact = resources.configuration.screenWidthDp < 540
        if (compact) {
            binding.btnAddPage.text = "+"
            binding.btnAddPage.setPadding(16, 0, 16, 0)
            binding.tvPageCounter.setPadding(6, 0, 6, 0)
        }
        updateSmartInkLabel(binding.boardCanvas.smartInkEnabled)

        binding.btnMenu.setOnClickListener { showMainMenuDialog() }

        binding.btnSmartInk.setOnClickListener {
            val canvas = binding.boardCanvas
            canvas.smartInkEnabled = !canvas.smartInkEnabled
            updateSmartInkLabel(canvas.smartInkEnabled)
            if (canvas.smartInkEnabled) {
                smartInkRecognizer.ensureModelDownloaded { ready ->
                    if (!ready) {
                        Toast.makeText(this, "Downloading offline Smart Ink model...", Toast.LENGTH_SHORT).show()
                    }
                }
            } else {
                binding.btnConvertToText.visibility = View.GONE
                canvas.clearSmartInkBuffer()
            }
        }

        binding.btnResetZoom.setOnClickListener {
            binding.boardCanvas.resetZoom()
            Toast.makeText(this, "Zoom reset", Toast.LENGTH_SHORT).show()
        }

        binding.btnPrevPage.setOnClickListener { binding.boardCanvas.prevPage() }
        binding.tvPageCounter.setOnClickListener { showPagesAndFilesDialog() }
        binding.btnNextPage.setOnClickListener { binding.boardCanvas.nextPage() }
        binding.btnAddPage.setOnClickListener { binding.boardCanvas.addPage() }

        binding.btnConvertToText.setOnClickListener {
            if (pendingSmartInkStrokes.isNotEmpty() && pendingSmartInkText.isNotBlank()) {
                binding.boardCanvas.convertSmartInkToText(pendingSmartInkStrokes, pendingSmartInkText)
                pendingSmartInkStrokes = emptyList()
                pendingSmartInkText = ""
            }
            binding.btnConvertToText.visibility = View.GONE
        }

        updatePageCounter()
    }

    private fun setupCanvasCallbacks() {
        binding.boardCanvas.onStateChanged = {
            runOnUiThread { updatePageCounter() }
        }

        binding.boardCanvas.onAnyTouchDown = {
            if (binding.btnConvertToText.visibility == View.VISIBLE) {
                binding.btnConvertToText.visibility = View.GONE
            }
            if (binding.strokeOptionsBar.visibility == View.VISIBLE) {
                binding.strokeOptionsBar.visibility = View.GONE
            }
        }

        binding.boardCanvas.onRequestTextInput = { wx, wy, existing ->
            showTextInputDialog(wx, wy, existing)
        }

        binding.boardCanvas.onSmartInkReady = { strokes, screenBounds ->
            lifecycleScope.launch {
                val recognized = smartInkRecognizer.recognizeStrokes(strokes)
                if (!recognized.isNullOrBlank()) {
                    pendingSmartInkStrokes = strokes
                    pendingSmartInkText = recognized
                    val chip = binding.btnConvertToText
                    chip.text = "Convert: \"$recognized\""
                    chip.visibility = View.VISIBLE
                    chip.post {
                        val maxX = (binding.root.width - chip.width - 16).coerceAtLeast(16).toFloat()
                        val maxY = (binding.root.height - chip.height - 90).coerceAtLeast(16).toFloat()
                        chip.x = screenBounds.left.coerceIn(16f, maxX)
                        chip.y = (screenBounds.bottom + 12f).coerceIn(72f, maxY)
                    }
                }
            }
        }
    }

    private fun selectTool(tool: ToolType) {
        binding.boardCanvas.currentTool = tool
        val activeColor = Color.parseColor("#38BDF8")
        val inactiveColor = Color.parseColor("#CBD5E1")

        binding.toolPen.setTextColor(if (tool == ToolType.PEN) activeColor else inactiveColor)
        binding.toolHighlighter.setTextColor(if (tool == ToolType.HIGHLIGHTER) activeColor else inactiveColor)
        binding.toolEraser.setTextColor(
            if (tool == ToolType.ERASER_STROKE || tool == ToolType.ERASER_PIXEL) activeColor else inactiveColor
        )
        binding.toolSelect.setTextColor(if (tool == ToolType.SELECT) activeColor else inactiveColor)
        binding.toolShapes.setTextColor(
            if (tool.name.startsWith("SHAPE_")) activeColor else inactiveColor
        )
        binding.toolText.setTextColor(if (tool == ToolType.TEXT) activeColor else inactiveColor)
    }

    private fun showEraserModeMenu(anchor: View) {
        val popup = PopupMenu(this, anchor)
        popup.menu.add(0, 1, 0, "Stroke Eraser (Instant)")
        popup.menu.add(0, 2, 1, "Pixel Eraser (Precision)")
        popup.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                1 -> selectTool(ToolType.ERASER_STROKE)
                2 -> selectTool(ToolType.ERASER_PIXEL)
            }
            true
        }
        popup.show()
    }

    private fun showShapesMenu(anchor: View) {
        val popup = PopupMenu(this, anchor)
        popup.menu.add(0, 1, 0, "Line")
        popup.menu.add(0, 2, 1, "Arrow")
        popup.menu.add(0, 3, 2, "Rectangle")
        popup.menu.add(0, 4, 3, "Circle / Oval")
        popup.menu.add(0, 5, 4, "Triangle")
        popup.menu.add(0, 6, 5, "Sticky Note")
        popup.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                1 -> selectTool(ToolType.SHAPE_LINE)
                2 -> selectTool(ToolType.SHAPE_ARROW)
                3 -> selectTool(ToolType.SHAPE_RECT)
                4 -> selectTool(ToolType.SHAPE_CIRCLE)
                5 -> selectTool(ToolType.SHAPE_TRIANGLE)
                6 -> showTextInputDialog(400f, 300f, null, defaultSticky = true)
            }
            true
        }
        popup.show()
    }

    private data class DarkMenuCard(
        val title: String,
        val subtitle: String,
        val onClick: () -> Unit
    )

    private fun Int.dp(): Int = (this * resources.displayMetrics.density).toInt()

    private fun showDarkCardMenuDialog(title: String, items: List<DarkMenuCard>) {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#0F1117"))
        }
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(16.dp(), 12.dp(), 16.dp(), 18.dp())
        }
        scroll.addView(container)

        lateinit var dialog: AlertDialog
        for (item in items) {
            val card = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setBackgroundResource(R.drawable.bg_card_dark)
                setPadding(16.dp(), 14.dp(), 16.dp(), 14.dp())
                layoutParams = LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT,
                    ViewGroup.LayoutParams.WRAP_CONTENT
                ).apply {
                    bottomMargin = 10.dp()
                }
                isClickable = true
                isFocusable = true
                setOnClickListener {
                    dialog.dismiss()
                    item.onClick()
                }
            }
            val tvTitle = TextView(this).apply {
                text = item.title
                setTextColor(Color.parseColor("#F8FAFC"))
                textSize = 15f
                setTypeface(null, android.graphics.Typeface.BOLD)
            }
            val tvSub = TextView(this).apply {
                text = item.subtitle
                setTextColor(Color.parseColor("#94A3B8"))
                textSize = 12f
                setPadding(0, 3.dp(), 0, 0)
            }
            card.addView(tvTitle)
            card.addView(tvSub)
            container.addView(card)
        }

        dialog = AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle(title)
            .setView(scroll)
            .setNegativeButton("Close", null)
            .create()
        dialog.show()
    }

    private fun showPagesAndFilesDialog() {
        val scroll = ScrollView(this).apply {
            setBackgroundColor(Color.parseColor("#0F1117"))
        }
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(16.dp(), 10.dp(), 16.dp(), 18.dp())
        }
        scroll.addView(root)

        lateinit var dialog: AlertDialog

        val pagesHeaderRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            ).apply { bottomMargin = 10.dp() }
        }
        val tvPagesHeader = TextView(this).apply {
            text = "PAGES (${binding.boardCanvas.pages.size})"
            setTextColor(Color.parseColor("#94A3B8"))
            textSize = 11f
            letterSpacing = 0.08f
            setTypeface(null, android.graphics.Typeface.BOLD)
            layoutParams = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        }
        val btnNewPage = Button(this).apply {
            text = "+ New Page"
            isAllCaps = false
            textSize = 12f
            setTextColor(Color.parseColor("#0F1117"))
            setTypeface(null, android.graphics.Typeface.BOLD)
            setBackgroundResource(R.drawable.bg_chip_accent)
            setPadding(14.dp(), 0, 14.dp(), 0)
            layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, 34.dp())
            setOnClickListener {
                binding.boardCanvas.addPage()
                dialog.dismiss()
                showPagesAndFilesDialog()
            }
        }
        pagesHeaderRow.addView(tvPagesHeader)
        pagesHeaderRow.addView(btnNewPage)
        root.addView(pagesHeaderRow)

        val pages = binding.boardCanvas.pages
        val activeIdx = binding.boardCanvas.currentPageIndex
        for (i in pages.indices) {
            val page = pages[i]
            val isActive = i == activeIdx
            val card = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setBackgroundResource(if (isActive) R.drawable.bg_card_dark_active else R.drawable.bg_card_dark)
                setPadding(16.dp(), 12.dp(), 12.dp(), 12.dp())
                layoutParams = LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT,
                    ViewGroup.LayoutParams.WRAP_CONTENT
                ).apply { bottomMargin = 8.dp() }
                setOnClickListener {
                    binding.boardCanvas.switchToPage(i)
                    dialog.dismiss()
                }
            }
            val infoCol = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                layoutParams = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
            }
            val tvPageTitle = TextView(this).apply {
                text = if (isActive) "Page ${i + 1}  •  Active" else "Page ${i + 1}"
                setTextColor(if (isActive) Color.parseColor("#38BDF8") else Color.parseColor("#F8FAFC"))
                textSize = 14f
                setTypeface(null, android.graphics.Typeface.BOLD)
            }
            val tvPageMeta = TextView(this).apply {
                text = "${page.items.size} items  •  ${page.background.label}"
                setTextColor(Color.parseColor("#94A3B8"))
                textSize = 12f
                setPadding(0, 2.dp(), 0, 0)
            }
            infoCol.addView(tvPageTitle)
            infoCol.addView(tvPageMeta)
            card.addView(infoCol)

            if (pages.size > 1) {
                val btnDel = Button(this).apply {
                    text = "Delete"
                    isAllCaps = false
                    textSize = 11f
                    setTextColor(Color.parseColor("#F87171"))
                    setBackgroundColor(Color.TRANSPARENT)
                    minWidth = 0
                    setPadding(10.dp(), 4.dp(), 10.dp(), 4.dp())
                    setOnClickListener {
                        if (binding.boardCanvas.deletePage(i)) {
                            dialog.dismiss()
                            showPagesAndFilesDialog()
                        }
                    }
                }
                card.addView(btnDel)
            }
            root.addView(card)
        }

        val tvFilesHeader = TextView(this).apply {
            text = "FILES & DOCUMENTS"
            setTextColor(Color.parseColor("#94A3B8"))
            textSize = 11f
            letterSpacing = 0.08f
            setTypeface(null, android.graphics.Typeface.BOLD)
            setPadding(0, 10.dp(), 0, 8.dp())
        }
        root.addView(tvFilesHeader)

        val fileActions = listOf(
            DarkMenuCard("Import PDF Page", "Render a PDF page onto the current board") {
                pickPdfLauncher.launch("application/pdf")
            },
            DarkMenuCard("Import Image", "Insert PNG or JPG photo from device storage") {
                pickImageLauncher.launch("image/*")
            },
            DarkMenuCard("Export & Share PDF / QR", "Save multi-page PDF or share via QR / Android") {
                showExportShareModal()
            }
        )
        for (action in fileActions) {
            val card = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setBackgroundResource(R.drawable.bg_card_dark)
                setPadding(16.dp(), 12.dp(), 16.dp(), 12.dp())
                layoutParams = LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT,
                    ViewGroup.LayoutParams.WRAP_CONTENT
                ).apply { bottomMargin = 8.dp() }
                setOnClickListener {
                    dialog.dismiss()
                    action.onClick()
                }
            }
            card.addView(TextView(this).apply {
                text = action.title
                setTextColor(Color.parseColor("#F8FAFC"))
                textSize = 14f
                setTypeface(null, android.graphics.Typeface.BOLD)
            })
            card.addView(TextView(this).apply {
                text = action.subtitle
                setTextColor(Color.parseColor("#94A3B8"))
                textSize = 12f
                setPadding(0, 2.dp(), 0, 0)
            })
            root.addView(card)
        }

        dialog = AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Pages & Files")
            .setView(scroll)
            .setNegativeButton("Done", null)
            .create()
        dialog.show()
    }

    private fun showMainMenuDialog() {
        showDarkCardMenuDialog(
            "Captnz Board",
            listOf(
                DarkMenuCard("Pages & Files", "Switch, add, or delete pages and import files") {
                    showPagesAndFilesDialog()
                },
                DarkMenuCard("Export & Share PDF / QR", "Save PDF, generate Smart QR, or share") {
                    showExportShareModal()
                },
                DarkMenuCard("Board Background", "Choose dark, grid, lined, or light canvas") {
                    showBackgroundPickerDialog()
                },
                DarkMenuCard("Import Image", "Place an image onto the current page") {
                    pickImageLauncher.launch("image/*")
                },
                DarkMenuCard("Import PDF Page", "Render the first page of a PDF document") {
                    pickPdfLauncher.launch("application/pdf")
                },
                DarkMenuCard("Text / Formula QR Code", "Create an offline QR code for students") {
                    showTextFormulaQrDialog()
                },
                DarkMenuCard("Clear Current Page", "Erase all items on this page (undoable)") {
                    confirmClearBoard()
                }
            )
        )
    }

    private fun showBackgroundPickerDialog() {
        val bgs = BoardBackground.entries.toTypedArray()
        val cards = bgs.map { bg ->
            val currentTag = if (binding.boardCanvas.currentPage.background == bg) "  •  Active" else ""
            DarkMenuCard(
                title = "${bg.label}$currentTag",
                subtitle = if (bg.isDark) "Dark theme surface" else "Light theme surface",
                onClick = { binding.boardCanvas.setBackground(bg) }
            )
        }
        showDarkCardMenuDialog("Board Background", cards)
    }

    private fun confirmClearBoard() {
        AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Clear Board?")
            .setMessage("Clear all strokes, shapes, and items on this page? You can still Undo.")
            .setPositiveButton("Clear") { _, _ -> binding.boardCanvas.clearBoard() }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showTextInputDialog(
        worldX: Float,
        worldY: Float,
        existing: BoardItem.TextItem?,
        defaultSticky: Boolean = false
    ) {
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(48, 24, 48, 8)
        }
        val input = EditText(this).apply {
            hint = "Enter text or equation..."
            setText(existing?.text.orEmpty())
            minLines = 2
        }
        val stickyCheck = CheckBox(this).apply {
            text = "Sticky Note Style"
            isChecked = existing?.isSticky ?: defaultSticky
        }
        layout.addView(input)
        layout.addView(stickyCheck)

        AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle(if (existing != null) "Edit Text" else "Add Text / Sticky Note")
            .setView(layout)
            .setPositiveButton("Save") { _, _ ->
                binding.boardCanvas.addOrUpdateTextItem(
                    input.text.toString(),
                    worldX,
                    worldY,
                    existing,
                    stickyCheck.isChecked
                )
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showCustomColorPickerDialog() {
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(48, 24, 48, 12)
        }
        val preview = View(this).apply {
            layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 80)
        }
        var r = Color.red(binding.boardCanvas.currentColor)
        var g = Color.green(binding.boardCanvas.currentColor)
        var b = Color.blue(binding.boardCanvas.currentColor)

        fun updatePreview() {
            preview.setBackgroundColor(Color.rgb(r, g, b))
        }
        updatePreview()
        layout.addView(preview)

        fun makeSlider(label: String, initial: Int, onChange: (Int) -> Unit): SeekBar {
            val tv = TextView(this).apply { text = "$label: $initial" }
            val sb = SeekBar(this).apply {
                max = 255
                progress = initial
                setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
                    override fun onProgressChanged(s: SeekBar?, p: Int, fromUser: Boolean) {
                        tv.text = "$label: $p"
                        onChange(p)
                        updatePreview()
                    }
                    override fun onStartTrackingTouch(s: SeekBar?) {}
                    override fun onStopTrackingTouch(s: SeekBar?) {}
                })
            }
            layout.addView(tv)
            layout.addView(sb)
            return sb
        }

        makeSlider("Red", r) { r = it }
        makeSlider("Green", g) { g = it }
        makeSlider("Blue", b) { b = it }

        AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Custom Color")
            .setView(layout)
            .setPositiveButton("Apply") { _, _ ->
                binding.boardCanvas.currentColor = Color.rgb(r, g, b)
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showExportShareModal() {
        showDarkCardMenuDialog(
            "Export & Share (${binding.boardCanvas.pages.size} Pages)",
            listOf(
                DarkMenuCard("Save PDF to Downloads", "Export all pages as a single PDF file") {
                    exportAndSavePdf()
                },
                DarkMenuCard("Smart QR Share (Students Scan)", "Upload PDF and show scannable QR code") {
                    exportAndSmartQrShare()
                },
                DarkMenuCard("Share PDF via Android Sheet", "Send via Nearby Share, WhatsApp, or Drive") {
                    exportAndNativeShare()
                },
                DarkMenuCard("Text / Formula QR Code", "Generate an offline QR code for text or links") {
                    showTextFormulaQrDialog()
                }
            )
        )
    }

    private fun exportAndSavePdf() {
        Toast.makeText(this, "Generating PDF...", Toast.LENGTH_SHORT).show()
        lifecycleScope.launch {
            try {
                val pdfFile = PdfExportAndShare.exportAllPagesToPdf(this@MainActivity, binding.boardCanvas)
                val fileName = "Captnz_Board_${System.currentTimeMillis()}.pdf"
                val uri = PdfExportAndShare.savePdfToDownloads(this@MainActivity, pdfFile, fileName)
                if (uri != null) {
                    Toast.makeText(this@MainActivity, "Saved $fileName to Downloads", Toast.LENGTH_LONG).show()
                } else {
                    Toast.makeText(this@MainActivity, "Failed to save PDF", Toast.LENGTH_SHORT).show()
                }
            } catch (e: Exception) {
                Toast.makeText(this@MainActivity, "Export error: ${e.message}", Toast.LENGTH_LONG).show()
            }
        }
    }

    private fun exportAndNativeShare() {
        Toast.makeText(this, "Preparing PDF...", Toast.LENGTH_SHORT).show()
        lifecycleScope.launch {
            try {
                val pdfFile = PdfExportAndShare.exportAllPagesToPdf(this@MainActivity, binding.boardCanvas)
                PdfExportAndShare.sharePdfViaAndroidSheet(this@MainActivity, pdfFile)
            } catch (e: Exception) {
                Toast.makeText(this@MainActivity, "Share error: ${e.message}", Toast.LENGTH_LONG).show()
            }
        }
    }

    private fun exportAndSmartQrShare() {
        val progressDialog = AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Smart QR Share")
            .setMessage("Generating multi-page PDF & uploading for QR code...")
            .setCancelable(false)
            .show()

        lifecycleScope.launch {
            var pdfFile: File? = null
            try {
                pdfFile = PdfExportAndShare.exportAllPagesToPdf(this@MainActivity, binding.boardCanvas)
                val url = PdfExportAndShare.uploadPdfWithFallback(pdfFile)
                progressDialog.dismiss()

                if (url != null) {
                    showQrDialog("Scan to Download Board PDF", url, pdfFile)
                } else {
                    showOfflineFallbackDialog(pdfFile)
                }
            } catch (_: Exception) {
                progressDialog.dismiss()
                if (pdfFile != null) {
                    showOfflineFallbackDialog(pdfFile)
                } else {
                    Toast.makeText(this@MainActivity, "Failed to generate PDF", Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    private fun showQrDialog(title: String, content: String, pdfFile: File? = null) {
        val qrBmp = PdfExportAndShare.generateQrBitmap(content, 620)
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER_HORIZONTAL
            setPadding(36, 28, 36, 16)
        }
        val iv = ImageView(this).apply {
            setImageBitmap(qrBmp)
            adjustViewBounds = true
            layoutParams = LinearLayout.LayoutParams(560, 560)
        }
        val tv = TextView(this).apply {
            text = content
            textSize = 12f
            gravity = Gravity.CENTER
            setPadding(0, 16, 0, 0)
        }
        layout.addView(iv)
        layout.addView(tv)

        val builder = AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle(title)
            .setView(layout)
            .setPositiveButton("Done", null)

        if (pdfFile != null) {
            builder.setNeutralButton("Android Share") { _, _ ->
                PdfExportAndShare.sharePdfViaAndroidSheet(this, pdfFile)
            }
        }
        builder.show()
    }

    private fun showOfflineFallbackDialog(pdfFile: File) {
        AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Offline / Upload Unavailable")
            .setMessage("Could not upload PDF for a cloud QR link. You can share the PDF directly via Bluetooth / Nearby Share / WhatsApp or generate an offline Text/Formula QR.")
            .setPositiveButton("Share PDF") { _, _ ->
                PdfExportAndShare.sharePdfViaAndroidSheet(this, pdfFile)
            }
            .setNeutralButton("Text / Formula QR") { _, _ ->
                showTextFormulaQrDialog()
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showTextFormulaQrDialog() {
        val input = EditText(this).apply {
            hint = "Enter text, link, or formula for students to scan..."
            setPadding(36, 24, 36, 24)
        }
        AlertDialog.Builder(this, R.style.CaptnzDarkDialog)
            .setTitle("Text / Formula QR")
            .setView(input)
            .setPositiveButton("Generate QR") { _, _ ->
                val text = input.text.toString().trim()
                if (text.isNotEmpty()) {
                    showQrDialog("Scan Text / Formula", text)
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun loadImageFromUri(uri: Uri) {
        lifecycleScope.launch(Dispatchers.IO) {
            try {
                val bmp = contentResolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream)
                }
                withContext(Dispatchers.Main) {
                    if (bmp != null) {
                        binding.boardCanvas.addImageBitmap(bmp)
                    } else {
                        Toast.makeText(this@MainActivity, "Unsupported or empty image file", Toast.LENGTH_SHORT).show()
                    }
                }
            } catch (e: Exception) {
                withContext(Dispatchers.Main) {
                    Toast.makeText(this@MainActivity, "Image load failed: ${e.message}", Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    private fun loadPdfFromUri(uri: Uri) {
        Toast.makeText(this, "Opening PDF...", Toast.LENGTH_SHORT).show()
        lifecycleScope.launch(Dispatchers.IO) {
            try {
                val cachedFile = File(cacheDir, "imported_pdf_${System.currentTimeMillis()}.pdf")
                contentResolver.openInputStream(uri)?.use { input ->
                    cachedFile.outputStream().use { output ->
                        input.copyTo(output)
                    }
                } ?: throw IllegalStateException("Unable to read PDF stream")

                val pageCount = ParcelFileDescriptor.open(cachedFile, ParcelFileDescriptor.MODE_READ_ONLY).use { pfd ->
                    PdfRenderer(pfd).use { renderer ->
                        renderer.pageCount
                    }
                }

                if (pageCount <= 0) {
                    cachedFile.delete()
                    withContext(Dispatchers.Main) {
                        Toast.makeText(this@MainActivity, "PDF has no pages", Toast.LENGTH_SHORT).show()
                    }
                    return@launch
                }

                withContext(Dispatchers.Main) {
                    binding.boardCanvas.loadPdfPages(cachedFile.absolutePath, pageCount)
                    Toast.makeText(this@MainActivity, "Opened $pageCount-page PDF", Toast.LENGTH_SHORT).show()
                }
            } catch (e: Exception) {
                withContext(Dispatchers.Main) {
                    Toast.makeText(this@MainActivity, "PDF import failed: ${e.message}", Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    private fun handleIncomingIntent(intent: Intent?) {
        if (intent == null) return
        val uri: Uri? = when (intent.action) {
            Intent.ACTION_VIEW -> intent.data
            Intent.ACTION_SEND -> @Suppress("DEPRECATION") intent.getParcelableExtra(Intent.EXTRA_STREAM)
            else -> null
        }
        if (uri != null) {
            val type = intent.type ?: contentResolver.getType(uri) ?: ""
            if (type.contains("pdf")) {
                loadPdfFromUri(uri)
            } else if (type.startsWith("image/")) {
                loadImageFromUri(uri)
            }
        }
    }

    private fun updatePageCounter() {
        val current = binding.boardCanvas.currentPageIndex + 1
        val total = binding.boardCanvas.pages.size
        binding.tvPageCounter.text = "$current / $total"
    }

    private fun checkForGitHubUpdates() {
        lifecycleScope.launch {
            val update = GitHubUpdateChecker.checkForUpdate() ?: return@launch
            binding.tvUpdateMessage.text = "Update v${update.versionName} available"
            binding.updateBanner.visibility = View.VISIBLE
            binding.btnDownloadUpdate.setOnClickListener {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(update.downloadUrl)))
            }
            binding.btnDismissUpdate.setOnClickListener {
                binding.updateBanner.visibility = View.GONE
            }
        }
    }
}
