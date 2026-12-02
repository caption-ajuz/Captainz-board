/**
 * Captnz Board — Main Application Bootstrap
 * Coordinates 4K DPR canvas scaling, Procreate-style InkEngine, GestureManager,
 * Offline Smart Ink OCR (EN/ML/AR), Quick Chemistry & Geometry Kits, .cboard Projects,
 * Open Recent Files, Windows "Open with" integration, PageManager, and Floating UI.
 */

import './styles/main.css';
import { isNativeWpf, postToNative, notifyNativeLanguage, initHudRectTracker } from './nativeBridge.js';
import { applyLanguage, getLanguage, t } from './i18n/translations.js';
import { getOptimalDpr, InkEngine } from './engine/inkEngine.js';
import { GestureManager } from './engine/gestureManager.js';
import { LassoSnipTool } from './engine/lassoSnip.js';
import { SmartInkRecognizer } from './engine/smartInk.js';
import { OfflineSmartInkEngine } from './smart/smartInkEngine.js';
import { PageManager } from './document/pageManager.js';
import {
  isTauriRuntime,
  loadPdfFromBytes,
  openFileFromPath,
  pickAndImportImage,
  pickAndOpenPdf,
  pickAndOpenPpt,
} from './document/fileImporter.js';
import { loadCboardFromBytes, pickAndOpenCboard, saveCboardProject } from './document/cboardFormat.js';
import { exportSessionToPdf } from './document/pdfExporter.js';
import { RecoveryStore } from './document/recoveryStore.js';
import {
  getRecentFiles,
  loadRecentSnapshot,
  recordRecentFile,
  removeRecentFile,
} from './document/recentFiles.js';
import { buildChemistryFormulaSvg } from './kits/chemistryKit.js';
import { GeometryKitManager } from './kits/geometryTools.js';
import { createElementBadgeSvg } from './data/periodicTable.js';
import { SlideDrawer } from './ui/drawer.js';
import { FloatingOrb } from './ui/floatingOrb.js';
import { NavControls } from './ui/navControls.js';
import { PeriodicTableModal } from './ui/periodicModal.js';
import { ShareModal } from './ui/shareModal.js';

const PERMANENT_BRUSHES = new Set([
  'technical',
  'calligraphy',
  'chalk',
  'pencil',
  'marker',
  'dashed',
  'highlighter',
]);

const viewport = document.getElementById('board-viewport');
const transformLayer = document.getElementById('board-transform-layer');
const inkPreviewLayer = document.getElementById('ink-preview-layer');
const overlayTransformLayer = document.getElementById('overlay-transform-layer');
const bgCanvas = document.getElementById('bg-canvas');
const highlighterCanvas = document.getElementById('highlighter-canvas');
const inkCanvas = document.getElementById('ink-canvas');
const activeCanvas = document.getElementById('active-canvas');
const stampLayer = document.getElementById('stamp-layer');
const geometryLayer = document.getElementById('geometry-layer');
const toastEl = document.getElementById('toast');

let toastTimer = null;
function showToast(msg, duration = 2200) {
  toastEl.textContent = msg;
  toastEl.classList.remove('hidden');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => toastEl.classList.add('hidden'), duration);
}

// Backing <canvas> pixel buffers are clamped to max 1920x1080 and never resized on zoom.
function resizeCanvases() {
  const w = window.innerWidth;
  const h = window.innerHeight;
  const dpr = getOptimalDpr(w, h);
  const bufW = Math.min(1920, Math.round(w * dpr));
  const bufH = Math.min(1080, Math.round(h * dpr));
  for (const c of [bgCanvas, highlighterCanvas, inkCanvas, activeCanvas]) {
    c.width = bufW;
    c.height = bufH;
    c.dataset.dpr = String(dpr);
    c.style.width = `${w}px`;
    c.style.height = `${h}px`;
    const ctx = c.getContext('2d', { alpha: true, desynchronized: true });
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  }
  return dpr;
}

resizeCanvases();
if (isNativeWpf) {
  initHudRectTracker();
}

const recoveryStore = new RecoveryStore();
const offlineOcr = new OfflineSmartInkEngine();
let pageManager = null;
let orb = null;
let drawer = null;

const APP_VERSION = '1.1.5';
let recoveryPromptHandled = false;

// Offline Smart Ink local recognition hook + floating Convert-to-Text chip
const smartInkChipEl = document.getElementById('smart-ink-chip');
const btnSmartConvert = document.getElementById('btn-smart-convert');
const btnSmartDismiss = document.getElementById('btn-smart-dismiss');
let pendingSmartInk = null;

function hideSmartInkChip() {
  if (pendingSmartInk?.timer) clearTimeout(pendingSmartInk.timer);
  pendingSmartInk = null;
  smartInkChipEl?.classList.add('hidden');
}

function positionAndShowSmartInkChip(bounds) {
  if (!smartInkChipEl || !bounds) return;
  const cx = Math.max(110, Math.min(window.innerWidth - 110, (bounds.minX + bounds.maxX) / 2));
  const preferBelow = bounds.maxY + 56 < window.innerHeight - 24;
  const top = preferBelow
    ? bounds.maxY + 12
    : Math.max(16, bounds.minY - 52);
  smartInkChipEl.style.left = `${Math.round(cx)}px`;
  smartInkChipEl.style.top = `${Math.round(top)}px`;
  smartInkChipEl.classList.remove('hidden');
}

function queueSmartInkChipForStroke(stroke) {
  if (!smartInk.enabled || !stroke?.points?.length || stroke.shape) return;
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  for (const p of stroke.points) {
    if (p.x < minX) minX = p.x;
    if (p.y < minY) minY = p.y;
    if (p.x > maxX) maxX = p.x;
    if (p.y > maxY) maxY = p.y;
  }
  if (!Number.isFinite(minX)) return;

  if (!pendingSmartInk) {
    pendingSmartInk = {
      strokeIds: new Set(),
      bounds: { minX, minY, maxX, maxY },
      timer: null,
    };
  } else {
    pendingSmartInk.bounds.minX = Math.min(pendingSmartInk.bounds.minX, minX);
    pendingSmartInk.bounds.minY = Math.min(pendingSmartInk.bounds.minY, minY);
    pendingSmartInk.bounds.maxX = Math.max(pendingSmartInk.bounds.maxX, maxX);
    pendingSmartInk.bounds.maxY = Math.max(pendingSmartInk.bounds.maxY, maxY);
  }
  if (stroke.id) pendingSmartInk.strokeIds.add(stroke.id);

  if (pendingSmartInk.timer) clearTimeout(pendingSmartInk.timer);
  smartInkChipEl?.classList.add('hidden');
  pendingSmartInk.timer = setTimeout(() => {
    if (pendingSmartInk && smartInk.enabled) {
      positionAndShowSmartInkChip(pendingSmartInk.bounds);
    }
  }, 550);
}

btnSmartDismiss?.addEventListener('click', () => hideSmartInkChip());

btnSmartConvert?.addEventListener('click', async () => {
  if (isNativeWpf || !pendingSmartInk) return;
  const target = pendingSmartInk;
  const bounds = {
    x: Math.max(0, target.bounds.minX - 8),
    y: Math.max(0, target.bounds.minY - 8),
    w: Math.max(32, target.bounds.maxX - target.bounds.minX + 16),
    h: Math.max(32, target.bounds.maxY - target.bounds.minY + 16),
  };

  btnSmartConvert.disabled = true;
  btnSmartConvert.textContent = t('convertingText');
  try {
    const { text, langCode } = await offlineOcr.recognizeInkBounds(
      inkCanvas,
      bounds,
      getLanguage(),
      inkEngine.isDarkBackground
    );
    if (!text) {
      showToast(t('toastOcrNoText'), 2400);
      hideSmartInkChip();
      return;
    }

    const page = pageManager.getCurrentPage();
    if (target.strokeIds.size > 0 && page?.strokes?.length) {
      page.strokes = page.strokes.filter((s) => !target.strokeIds.has(s.id));
    } else {
      removeStrokesInsideBounds(page, bounds);
    }
    inkEngine.redrawPageStrokes(page.strokes);

    page.stamps = page.stamps || [];
    page.stamps.push({
      id: `txt_${Date.now()}`,
      kind: 'text',
      text,
      lang: langCode,
      dir: langCode === 'ara' ? 'rtl' : 'ltr',
      color: inkEngine.isDarkBackground ? '#f8fafc' : '#111827',
      fontSize: Math.max(18, Math.min(34, Math.round(bounds.h * 0.28))),
      x: bounds.x,
      y: bounds.y,
      w: Math.max(180, bounds.w + 24),
      h: Math.max(76, bounds.h + 18),
      rot: 0,
    });
    refreshStamps();
    orb?.setSmartInkLast(`OCR (${langCode})`);
    showToast(t('toastOcrConverted'), 1600);
    recoveryStore.scheduleSave(pageManager);
    hideSmartInkChip();
  } catch (err) {
    showToast(err?.message || 'Could not recognize ink', 3000);
  } finally {
    btnSmartConvert.disabled = false;
    btnSmartConvert.textContent = t('convertToText');
  }
});

const smartInk = new SmartInkRecognizer({
  onRecognized: (res) => {
    orb?.setSmartInkLast(`${res.label} (${Math.round(res.confidence * 100)}%)`);
  },
});

// 1. Ink Engine
const inkEngine = new InkEngine({
  inkCanvas,
  highlighterCanvas,
  activeCanvas,
  onStrokeCommitted: (stroke) => {
    pageManager.addStroke(stroke);
    const res = smartInk.analyzeStroke(stroke);
    if (res) {
      queueSmartInkChipForStroke(stroke);
    }
    recoveryStore.scheduleSave(pageManager);
  },
  onStrokeErased: (pt, radius) => {
    const removed = pageManager.eraseStrokeAt(pt, radius);
    if (removed) {
      inkEngine.redrawPageStrokes(pageManager.getCurrentPage().strokes);
      recoveryStore.scheduleSave(pageManager);
    }
  },
  onShapeSnapped: () => {
    showToast(t('toastShapeSnapped'), 1100);
  },
});

function removeStrokesInsideBounds(page, bounds) {
  if (!page?.strokes?.length) return false;
  const before = page.strokes.length;
  page.strokes = page.strokes.filter((s) => {
    if (!s.points || s.points.length === 0) return true;
    let hits = 0;
    for (const p of s.points) {
      if (
        p.x >= bounds.x - 10 &&
        p.x <= bounds.x + bounds.w + 10 &&
        p.y >= bounds.y - 10 &&
        p.y <= bounds.y + bounds.h + 10
      ) {
        hits += 1;
      }
    }
    return hits / s.points.length < 0.55;
  });
  return page.strokes.length !== before;
}

// 2. Lasso Snip, To-Text OCR & Interactive Stamp/Sticky-Note Layer
const lassoTool = new LassoSnipTool({
  bgCanvas,
  highlighterCanvas,
  inkCanvas,
  activeCanvas,
  stampLayer,
  actionsEl: document.getElementById('lasso-actions'),
  onPasteHere: (snip) => {
    const page = pageManager.getCurrentPage();
    page.stamps.push(snip);
    refreshStamps();
    recoveryStore.scheduleSave(pageManager);
  },
  onSendToNewPage: (snip) => {
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    const newPage = pageManager.insertBlankAfterCurrent();
    snip.x = Math.max(40, (window.innerWidth - snip.w) / 2);
    snip.y = Math.max(40, (window.innerHeight - snip.h) / 2);
    newPage.stamps.push(snip);
    refreshStamps();
    showToast(t('toastBlankInserted'));
    recoveryStore.scheduleSave(pageManager);
  },
  onConvertToText: async (bounds) => {
    try {
      showToast('Recognizing...', 1800);
      const { text, langCode } = await offlineOcr.recognizeInkBounds(
        inkCanvas,
        bounds,
        getLanguage(),
        inkEngine.isDarkBackground
      );
      if (!text) {
        showToast(t('toastOcrNoText'), 2400);
        return;
      }
      const page = pageManager.getCurrentPage();
      if (removeStrokesInsideBounds(page, bounds)) {
        inkEngine.redrawPageStrokes(page.strokes);
      }
      page.stamps = page.stamps || [];
      page.stamps.push({
        id: `txt_${Date.now()}`,
        kind: 'text',
        text,
        lang: langCode,
        dir: langCode === 'ara' ? 'rtl' : 'ltr',
        color: inkEngine.isDarkBackground ? '#f8fafc' : '#111827',
        fontSize: Math.max(18, Math.min(34, Math.round(bounds.h * 0.28))),
        x: bounds.x,
        y: bounds.y,
        w: Math.max(180, bounds.w + 24),
        h: Math.max(76, bounds.h + 18),
        rot: 0,
      });
      refreshStamps();
      orb?.setSmartInkLast(`OCR (${langCode})`);
      showToast(t('toastOcrConverted'), 1600);
      recoveryStore.scheduleSave(pageManager);
    } catch (err) {
      if (err?.code === 'NO_PACK_INSTALLED' || err?.message === 'NO_PACK_INSTALLED') {
        showToast(t('toastOcrNoPack'), 3200);
      } else {
        showToast(err?.message || 'Could not recognize ink', 3000);
      }
    }
  },
});

// 3. Session Helpers
function performUndo(announce = false) {
  if (pageManager.undo()) {
    inkEngine.redrawPageStrokes(pageManager.getCurrentPage().strokes);
    recoveryStore.scheduleSave(pageManager);
    if (announce) showToast(t('undo'), 900);
    return true;
  }
  return false;
}

function performRedo(announce = false) {
  if (pageManager.redo()) {
    inkEngine.redrawPageStrokes(pageManager.getCurrentPage().strokes);
    recoveryStore.scheduleSave(pageManager);
    if (announce) showToast(t('redo'), 900);
    return true;
  }
  return false;
}

function refreshStamps() {
  const page = pageManager.getCurrentPage();
  lassoTool.renderStamps(page.stamps || [], {
    getScale: () => gestureManager.getTransform().scale,
    getGridSnap: () => Boolean(orb?.smartState?.stickyGrid),
    onChange: () => recoveryStore.scheduleSave(pageManager),
    onDelete: (id) => {
      page.stamps = page.stamps.filter((s) => s.id !== id);
      refreshStamps();
      recoveryStore.scheduleSave(pageManager);
    },
  });
}

function placeStampCentered(stamp) {
  const page = pageManager.getCurrentPage();
  if (!page) return;
  const cx = window.innerWidth / 2;
  const cy = window.innerHeight / 2;
  const offset = ((page.stamps?.length || 0) % 5) * 16;
  page.stamps = page.stamps || [];
  page.stamps.push({
    ...stamp,
    x: Math.round(cx - stamp.w / 2 + offset),
    y: Math.round(cy - stamp.h / 2 + offset),
  });
  refreshStamps();
  recoveryStore.scheduleSave(pageManager);
}

// 4. Gesture Manager (Single-touch draw/pan, 2-finger pinch/pan, 2/3-finger tap Undo/Redo, Palm Eraser)
let currentLayout = null;
let currentViewMode = 'fit-page';
let lastRenderedZoom = 1;

function getFitWidthTransform(layout) {
  const cssW = window.innerWidth || 1920;
  const targetW = cssW * 0.75;
  const targetScale = Math.max(1, Math.min(3.5, targetW / Math.max(layout.width, 1)));
  const tx = cssW / 2 - (layout.x + layout.width / 2) * targetScale;
  const ty = 24 - layout.y * targetScale;
  return { scale: targetScale, tx, ty };
}

function applySmartPageView(layout, { animate = false } = {}) {
  if (!layout) return;
  currentLayout = layout;
  if (layout.isPortrait) {
    currentViewMode = 'fit-width';
    gestureManager.setViewTransform(getFitWidthTransform(layout), animate);
  } else {
    currentViewMode = 'fit-page';
    gestureManager.setViewTransform({ scale: 1, tx: 0, ty: 0 }, animate);
  }
  orb?.setZoomDisplay({
    mode: currentViewMode,
    isPortrait: layout.isPortrait,
    scale: gestureManager.getTransform().scale,
  });
}

function toggleZoomView() {
  if (currentLayout?.isPortrait) {
    currentViewMode = currentViewMode === 'fit-width' ? 'fit-page' : 'fit-width';
    const next =
      currentViewMode === 'fit-width'
        ? getFitWidthTransform(currentLayout)
        : { scale: 1, tx: 0, ty: 0 };
    gestureManager.setViewTransform(next, true);
  } else {
    currentViewMode = 'fit-page';
    gestureManager.setViewTransform({ scale: 1, tx: 0, ty: 0 }, true);
  }
}

const gestureManager = new GestureManager({
  viewport,
  transformLayer,
  overlayTransformLayer,
  onTransformChange: ({ scale, tx, ty }) => {
    inkEngine.setViewTransform({ scale, tx, ty });
    if (inkPreviewLayer) {
      const cs = inkEngine.committedScale || 1;
      const relScale = scale / cs;
      const relTx = tx - relScale * inkEngine.committedTx;
      const relTy = ty - relScale * inkEngine.committedTy;
      if (Math.abs(relScale - 1) < 1e-4 && Math.abs(relTx) < 0.05 && Math.abs(relTy) < 0.05) {
        inkPreviewLayer.style.transform = '';
      } else {
        inkPreviewLayer.style.transform = `translate3d(${relTx}px, ${relTy}px, 0) scale(${relScale})`;
      }
    }
    orb?.setZoomDisplay({
      mode: currentViewMode,
      isPortrait: Boolean(currentLayout?.isPortrait),
      scale,
    });
  },
  onZoomEnd: async ({ scale, tx, ty }) => {
    const page = pageManager?.getCurrentPage();
    if (!page) return;
    if (inkPreviewLayer) {
      inkPreviewLayer.style.transform = '';
    }
    inkEngine.renderAtViewTransform({ scale, tx, ty }, page.strokes);
    if (page.type === 'pdf' && Math.abs(scale - lastRenderedZoom) > 0.12) {
      lastRenderedZoom = scale;
      await pageManager.renderPageBackground(page, bgCanvas, null, scale);
    }
  },
  onDrawStart: (pt, overrideTool) => {
    orb.close();
    if (inkEngine.tool === 'lasso' && !overrideTool) {
      lassoTool.begin(pt);
      return;
    }
    inkEngine.beginStroke(pt, overrideTool);
  },
  onDrawMove: (pts) => {
    if (inkEngine.tool === 'lasso' && !gestureManager.isPalmErasing) {
      lassoTool.extend(pts);
      return;
    }
    inkEngine.extendStroke(pts);
  },
  onDrawEnd: () => {
    if (inkEngine.tool === 'lasso' && !gestureManager.isPalmErasing) {
      lassoTool.end();
      return;
    }
    inkEngine.endStroke();
  },
  onDrawCancel: () => {
    inkEngine.cancelStroke();
    lassoTool.clearSelection();
  },
  onTwoFingerTap: () => performUndo(true),
  onThreeFingerTap: () => performRedo(true),
});

// 5. Geometry Kit & Offline Periodic Table Modal
const geometryKit = new GeometryKitManager({
  layerEl: geometryLayer,
  inkEngine,
  getScale: () => gestureManager.getTransform().scale,
  getActiveStyle: () => ({
    tool: inkEngine.tool,
    dashStyle: inkEngine.dashStyle,
    color: inkEngine.color,
    size: inkEngine.size,
  }),
  onToolToggled: (toolName, active) => {
    orb?.setGeometryToolState(toolName, active);
  },
});

const periodicModal = new PeriodicTableModal({
  onPlaceElement: (el) => {
    if (isNativeWpf) {
      postToNative('place-element', { number: el.number });
      return;
    }
    placeStampCentered({
      id: `elem_${el.symbol}_${Date.now()}`,
      kind: 'svg',
      label: `${el.number} ${el.symbol}`,
      svgMarkup: createElementBadgeSvg(el),
      w: 140,
      h: 156,
      rot: 0,
    });
  },
});

function getKitStrokeColor() {
  return inkEngine.isDarkBackground && inkEngine.color.toLowerCase() === '#111827'
    ? '#f8fafc'
    : inkEngine.color;
}

// 6. Nested Floating Circle Toolbox (Orb)
orb = new FloatingOrb({
  onToolChange: (tool) => {
    if (isNativeWpf) {
      postToNative('select-tool', { tool });
      return;
    }
    lassoTool.clearSelection();
    gestureManager.setPanMode(tool === 'hand');
    if (tool !== 'hand') {
      inkEngine.setTool(tool);
    }
  },
  onColorChange: (color) => {
    if (isNativeWpf) postToNative('set-color', { color });
    else inkEngine.setColor(color);
  },
  onSizeChange: (size) => {
    if (isNativeWpf) postToNative('set-size', { size });
    else inkEngine.setSize(size);
  },
  onStreamlineChange: (pct) => {
    if (isNativeWpf) postToNative('set-streamline', { pct });
    else inkEngine.setStreamline(pct);
  },
  onNibAngleChange: (deg) => {
    if (isNativeWpf) postToNative('set-nib-angle', { deg });
    else inkEngine.setNibAngle(deg);
  },
  onDashStyleChange: (style) => {
    if (isNativeWpf) postToNative('set-dash-style', { style });
    else inkEngine.setDashStyle(style);
  },
  onVanishFadeChange: (sec) => {
    if (isNativeWpf) postToNative('set-vanish-fade', { sec });
    else inkEngine.setVanishDuration(sec);
  },
  onUndo: () => {
    if (isNativeWpf) postToNative('undo');
    else performUndo(false);
  },
  onRedo: () => {
    if (isNativeWpf) postToNative('redo');
    else performRedo(false);
  },
  onResetZoom: () => {
    if (isNativeWpf) postToNative('reset-zoom');
    else toggleZoomView();
  },
  onTouchLockToggle: (locked) => {
    if (isNativeWpf) {
      postToNative('set-touch-lock', { locked });
      return;
    }
    gestureManager.setTouchLocked(locked);
    showToast(t(locked ? 'toastTouchLocked' : 'toastTouchUnlocked'), 1500);
  },
  onGeometryToggle: (toolName) => {
    if (isNativeWpf) {
      postToNative('toggle-geometry', { tool: toolName });
      return undefined;
    }
    return geometryKit.toggle(toolName);
  },
  onPlaceAxes: () => {
    if (isNativeWpf) {
      postToNative('toggle-geometry', { tool: 'axes' });
      return undefined;
    }
    return geometryKit.toggle('axes');
  },
  onPlaceChemStencil: (stencil) => {
    if (isNativeWpf) {
      postToNative('place-chem-stencil', { id: stencil.id, label: stencil.label });
      return;
    }
    placeStampCentered({
      id: `chem_${stencil.id}_${Date.now()}`,
      kind: 'svg',
      label: stencil.label,
      svgMarkup: stencil.build(getKitStrokeColor()),
      w: stencil.w,
      h: stencil.h,
      rot: 0,
    });
  },
  onPlaceChemFormula: (raw) => {
    if (isNativeWpf) {
      postToNative('place-chem-formula', { formula: raw });
      return;
    }
    const built = buildChemistryFormulaSvg(raw, getKitStrokeColor(), inkEngine.isDarkBackground);
    if (!built) return;
    placeStampCentered({
      id: `formula_${Date.now()}`,
      kind: 'svg',
      label: raw,
      svgMarkup: built.svgMarkup,
      w: built.w,
      h: built.h,
      rot: 0,
    });
  },
  onPlaceChemCondition: (cond) => {
    if (isNativeWpf) {
      postToNative('place-chem-condition', { ascii: cond.ascii, label: cond.label });
      return;
    }
    const built = buildChemistryFormulaSvg(cond.ascii, getKitStrokeColor(), inkEngine.isDarkBackground);
    if (!built) return;
    placeStampCentered({
      id: `cond_${cond.id}_${Date.now()}`,
      kind: 'svg',
      label: cond.label,
      svgMarkup: built.svgMarkup,
      w: Math.max(96, Math.round(built.w * 0.78)),
      h: 48,
      rot: 0,
    });
  },
  onOpenPeriodicTable: () => periodicModal.open(),
  onSmartToggleChange: (state) => {
    if (isNativeWpf) {
      postToNative('set-smart-state', { ...state });
      return;
    }
    inkEngine.setQuickShapeEnabled(state.quickShape);
    smartInk.setEnabled(state.smartInk);
    if (!state.smartInk) hideSmartInkChip();
  },
  onAddStickyNote: (color) => {
    if (isNativeWpf) {
      postToNative('add-sticky-note', { color });
      return;
    }
    placeStampCentered({
      id: `note_${Date.now()}`,
      kind: 'sticky',
      color,
      text: '',
      w: 220,
      h: 180,
      rot: 0,
    });
  },
  onDownloadOcrPack: async (code, onProgress) => {
    try {
      await offlineOcr.downloadPack(code, onProgress);
      showToast(`${code.toUpperCase()} ${t('packReady')}`, 2000);
    } catch (err) {
      showToast(err?.message || 'Pack download failed', 3500);
    }
  },
  onRemoveOcrPack: async (code) => {
    await offlineOcr.removePack(code);
  },
  getOcrPackStatuses: () => offlineOcr.getAllPackStatuses(),
});

// 7. Navigation Controls (< > +)
const navControls = new NavControls({
  onPrev: () => {
    if (isNativeWpf) { postToNative('prev-page'); return; }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.prevPage();
  },
  onNext: () => {
    if (isNativeWpf) { postToNative('next-page'); return; }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.nextPage();
  },
  onAddBlank: () => {
    if (isNativeWpf) { postToNative('add-page'); return; }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.insertBlankAfterCurrent();
    showToast(t('toastBlankInserted'));
    recoveryStore.scheduleSave(pageManager);
  },
});

async function openRecentItem(item) {
  if (isNativeWpf) {
    postToNative('open-recent', { path: item.path || '', kind: item.kind || '' });
    return;
  }
  try {
    if (item.path && isTauriRuntime()) {
      await handleOpenFilePath(item.path);
      return;
    }
    const snap = await loadRecentSnapshot(item.id);
    if (!snap) {
      showToast('Recent file snapshot is no longer cached', 2800);
      return;
    }
    if (snap.kind === 'cboard' && snap.bytes) {
      await loadCboardFromBytes(new Uint8Array(snap.bytes), pageManager);
      showToast(`${t('toastProjectLoaded')}: ${snap.name}`);
    } else if (snap.kind === 'pdf' && snap.bytes) {
      const rawBytes = new Uint8Array(snap.bytes);
      const pdfDoc = await loadPdfFromBytes(rawBytes);
      pageManager.loadPdfDocument(`pdf_${Date.now()}`, pdfDoc, rawBytes, true);
      showToast(`${t('toastPdfLoaded')}: ${snap.name}`);
    } else if (snap.kind === 'image' && snap.dataUrl) {
      pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
      pageManager.addImagePage(snap.dataUrl);
      showToast(`${t('toastImageAdded')}: ${snap.name}`);
    }
    recoveryStore.scheduleSave(pageManager);
  } catch (err) {
    showToast(err?.message || 'Could not reopen recent file', 3200);
  }
}

// 8. Slide Drawer
drawer = new SlideDrawer({
  getRecentFiles,
  onOpenRecent: openRecentItem,
  onRemoveRecent: removeRecentFile,
  onBeforeOpen: () => {
    if (isNativeWpf) {
      postToNative('request-sync');
      return;
    }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    drawer.renderThumbnails(pageManager.pages, pageManager.currentIndex);
  },
  onRequestThumbnail: (page) => pageManager.renderThumbnailForPage(page),
  onSelectPage: (idx) => {
    if (isNativeWpf) { postToNative('go-to-page', { index: idx }); return; }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.goToPage(idx);
  },
  onDeletePage: (idx) => {
    if (isNativeWpf) { postToNative('delete-page', { index: idx }); return; }
    pageManager.deletePage(idx);
    drawer.renderThumbnails(pageManager.pages, pageManager.currentIndex);
    recoveryStore.scheduleSave(pageManager);
  },
  onDuplicatePage: (idx) => {
    if (isNativeWpf) { postToNative('duplicate-page', { index: idx }); return; }
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.duplicatePage(idx);
    drawer.renderThumbnails(pageManager.pages, pageManager.currentIndex);
    recoveryStore.scheduleSave(pageManager);
  },
  onLanguageChange: (lang) => {
    orb?.refreshDynamicLabels?.();
    if (drawer?.isOpen) {
      if (isNativeWpf) postToNative('request-sync');
      else drawer.renderThumbnails(pageManager.pages, pageManager.currentIndex);
    }
    if (isNativeWpf) {
      notifyNativeLanguage(lang);
    }
  },
  onBackgroundChange: async (bg) => {
    if (isNativeWpf) {
      const isDark = bg === 'blackboard';
      if (isDark && orb.currentColor.toLowerCase() === '#111827') {
        orb.setColor('#ffffff');
      } else if (!isDark && orb.currentColor.toLowerCase() === '#ffffff') {
        orb.setColor('#111827');
      }
      postToNative('set-background', { bg });
      return;
    }
    pageManager.setBackground(bg);
    const isDark = bg === 'blackboard';
    inkEngine.setDarkBackground(isDark);
    lassoTool.setDarkBackground(isDark);
    if (isDark && orb.currentColor.toLowerCase() === '#111827') {
      orb.setColor('#ffffff');
      inkEngine.setColor('#ffffff');
    } else if (!isDark && orb.currentColor.toLowerCase() === '#ffffff') {
      orb.setColor('#111827');
      inkEngine.setColor('#111827');
    }
    await pageManager.renderPageBackground(pageManager.getCurrentPage());
    recoveryStore.scheduleSave(pageManager);
  },
  onPalmToggle: (mode) => {
    if (isNativeWpf) postToNative('set-palm-mode', { mode });
    else gestureManager.setPalmMode(mode);
  },
  onClearPage: () => {
    if (isNativeWpf) { postToNative('clear-page'); return; }
    hideSmartInkChip();
    pageManager.clearCurrentPageInk();
    inkEngine.redrawPageStrokes([]);
    refreshStamps();
    showToast(t('toastCleared'));
    recoveryStore.scheduleSave(pageManager);
  },
  onNewBoard: () => {
    if (isNativeWpf) { postToNative('new-board'); return; }
    pageManager.createBlankSession();
    recoveryStore.clear();
  },
  onOpenCboard: async () => {
    if (isNativeWpf) { postToNative('open-cboard'); return; }
    try {
      const res = await pickAndOpenCboard(pageManager);
      if (!res) return;
      await recordRecentFile({ name: res.name, kind: 'cboard', path: res.path, bytes: res.bytes });
      drawer.renderRecentFiles();
      showToast(`${t('toastProjectLoaded')}: ${res.name}`);
      recoveryStore.scheduleSave(pageManager);
    } catch (err) {
      showToast(err?.message || 'Could not open .cboard project', 3500);
    }
  },
  onSaveCboard: async () => {
    if (isNativeWpf) { postToNative('save-cboard'); return; }
    try {
      const res = await saveCboardProject(pageManager);
      if (!res) return;
      await recordRecentFile({ name: res.name, kind: 'cboard', path: res.path, bytes: res.bytes });
      drawer.renderRecentFiles();
      showToast(t('toastProjectSaved'));
    } catch (err) {
      showToast(err?.message || 'Could not save .cboard project', 3500);
    }
  },
  onOpenPdf: async () => {
    if (isNativeWpf) { postToNative('open-pdf'); return; }
    try {
      const res = await pickAndOpenPdf();
      if (!res) return;
      pageManager.loadPdfDocument(`pdf_${Date.now()}`, res.pdfDoc, res.rawBytes, true);
      await recordRecentFile({ name: res.name, kind: 'pdf', path: res.path, bytes: res.rawBytes });
      drawer.renderRecentFiles();
      showToast(`${t('toastPdfLoaded')}: ${res.name}`);
      recoveryStore.scheduleSave(pageManager);
    } catch (err) {
      showToast(err?.message || 'Could not open PDF', 3500);
    }
  },
  onOpenPpt: async () => {
    if (isNativeWpf) { postToNative('open-ppt'); return; }
    try {
      const res = await pickAndOpenPpt();
      if (!res) return;
      if (res.mode === 'pdf') {
        pageManager.loadPdfDocument(`ppt_${Date.now()}`, res.pdfDoc, res.rawBytes, true);
        showToast(`${t('toastPptLoaded')}: ${res.name}`);
      } else {
        pageManager.loadFallbackPptSlides(res.slides);
        showToast(t('toastPptFallback'), 3000);
      }
      await recordRecentFile({ name: res.name, kind: 'ppt', path: res.path });
      drawer.renderRecentFiles();
      recoveryStore.scheduleSave(pageManager);
    } catch (err) {
      showToast(err?.message || 'Could not open presentation', 4000);
    }
  },
  onImportImage: async () => {
    if (isNativeWpf) { postToNative('import-image'); return; }
    try {
      const res = await pickAndImportImage();
      if (!res) return;
      const dims = await new Promise((resolve) => {
        const img = new Image();
        img.onload = () => {
          const maxDim = Math.min(640, Math.round((window.innerWidth || 1280) * 0.55));
          const scale = Math.min(maxDim / Math.max(1, img.naturalWidth), maxDim / Math.max(1, img.naturalHeight), 1);
          resolve({
            w: Math.max(80, Math.round(img.naturalWidth * scale)),
            h: Math.max(80, Math.round(img.naturalHeight * scale)),
          });
        };
        img.onerror = () => resolve({ w: 420, h: 320 });
        img.src = res.dataUrl;
      });
      insertCenteredStamp({
        id: `img_${Date.now()}`,
        kind: 'image',
        dataUrl: res.dataUrl,
        w: dims.w,
        h: dims.h,
        rot: 0,
        label: res.name || 'Imported Image',
      });
      await recordRecentFile({ name: res.name, kind: 'image', path: res.path, dataUrl: res.dataUrl });
      drawer.renderRecentFiles();
      showToast(t('toastImageAdded'));
    } catch (err) {
      showToast(err?.message || 'Could not import image', 3500);
    }
  },
  onExportPdf: async () => {
    if (isNativeWpf) { postToNative('export-pdf'); return; }
    try {
      showToast(t('toastExporting'), 5000);
      const ok = await exportSessionToPdf(pageManager, inkEngine);
      if (ok) showToast(t('toastExportSuccess'), 2800);
    } catch (err) {
      showToast(err?.message || 'Export failed', 3500);
    }
  },
  onShareBoard: () => {
    if (isNativeWpf) { postToNative('share-board'); return; }
    shareModal?.open();
  },
});

const shareModal = new ShareModal({
  pageManager,
  inkEngine,
  showToast,
  onSavePdf: async () => {
    try {
      showToast(t('toastExporting'), 5000);
      const ok = await exportSessionToPdf(pageManager, inkEngine);
      if (ok) showToast(t('toastExportSuccess'), 2800);
    } catch (err) {
      showToast(err?.message || 'Export failed', 3500);
    }
  },
  onSaveCboard: async () => {
    try {
      const res = await saveCboardProject(pageManager);
      if (!res) return;
      await recordRecentFile({ name: res.name, kind: 'cboard', path: res.path, bytes: res.bytes });
      drawer.renderRecentFiles();
      showToast(t('toastProjectSaved'));
    } catch (err) {
      showToast(err?.message || 'Could not save .cboard project', 3500);
    }
  },
});

// 9. Page Manager
pageManager = new PageManager({
  bgCanvas,
  onPageChanged: async (page, idx) => {
    hideSmartInkChip();
    lassoTool.clearSelection();
    inkEngine.clearTransient();
    drawer?.setActiveBackground(page.background || 'white');
    const isDark = page.background === 'blackboard';
    inkEngine.setDarkBackground(isDark);
    lassoTool.setDarkBackground(isDark);

    // Optional PowerPoint-style behavior: default to Vanishing Ink on PDF/PPT/Image slides
    const isSlideOrPdf = page.type === 'pdf' || page.type === 'pptx-fallback' || page.type === 'image';
    if (isSlideOrPdf && orb?.smartState?.vanishSlides && PERMANENT_BRUSHES.has(orb.currentTool)) {
      orb.setTool('vanishing');
      gestureManager.setPanMode(false);
      inkEngine.setTool('vanishing');
    }

    if (!pageManager) return;
    lastRenderedZoom = 1;
    const layout = await pageManager.renderPageBackground(page, bgCanvas, null, 1);
    if (!layout) return;
    inkEngine.redrawPageStrokes(page.strokes);
    refreshStamps();
    navControls?.update(idx, pageManager.getPageCount());
    applySmartPageView(layout, { animate: false });
  },
  onPagesUpdated: () => {
    if (!pageManager) return;
    navControls?.update(pageManager.currentIndex, pageManager.getPageCount());
  },
});

// Restore saved language & theme preferences
const savedLang = localStorage.getItem('captnz_lang') || 'en';
document.getElementById('select-language').value = savedLang;
applyLanguage(savedLang);
drawer.setTheme(localStorage.getItem('captnz_theme') || 'dark');

// Initial page render
pageManager.renderPageBackground(pageManager.getCurrentPage()).then((layout) => {
  applySmartPageView(layout, { animate: false });
});
navControls.update(0, pageManager.getPageCount());

// Window resize handling
let resizeTimer = null;
window.addEventListener('resize', () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(async () => {
    const dpr = resizeCanvases();
    inkEngine.setDpr(dpr);
    const page = pageManager.getCurrentPage();
    const layout = await pageManager.renderPageBackground(page);
    if (!layout) return;
    inkEngine.redrawPageStrokes(page.strokes);
    applySmartPageView(layout, { animate: false });
  }, 120);
});

// Keyboard shortcuts for presenter remotes & keyboards
window.addEventListener('keydown', (e) => {
  if (e.target && ['INPUT', 'TEXTAREA', 'SELECT'].includes(e.target.tagName)) return;
  if (e.key === 'ArrowRight' || e.key === 'PageDown') {
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.nextPage();
  } else if (e.key === 'ArrowLeft' || e.key === 'PageUp') {
    pageManager.captureCurrentThumbnail(inkCanvas, highlighterCanvas, inkEngine.isDarkBackground);
    pageManager.prevPage();
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
    e.preventDefault();
    performUndo(false);
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'y') {
    e.preventDefault();
    performRedo(false);
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
    e.preventDefault();
    saveCboardProject(pageManager).then(async (res) => {
      if (!res) return;
      await recordRecentFile({ name: res.name, kind: 'cboard', path: res.path, bytes: res.bytes });
      drawer.renderRecentFiles();
      showToast(t('toastProjectSaved'));
    });
  } else if ((e.ctrlKey || e.metaKey) && e.key === '0') {
    e.preventDefault();
    toggleZoomView();
  } else if (e.key.toLowerCase() === 'm' && !e.ctrlKey && !e.metaKey) {
    drawer.toggle();
  }
});

// Handle files opened via Windows "Open with Captnz Board" / file association / Open Recent
async function handleOpenFilePath(filePath) {
  if (!filePath) return;
  try {
    const res = await openFileFromPath(filePath);
    if (!res) return;
    if (res.kind === 'cboard') {
      await loadCboardFromBytes(res.bytes, pageManager);
      await recordRecentFile({ name: res.name, kind: 'cboard', path: filePath, bytes: res.bytes });
      showToast(`${t('toastProjectLoaded')}: ${res.name}`);
    } else if (res.kind === 'pdf') {
      pageManager.loadPdfDocument(`pdf_${Date.now()}`, res.pdfDoc, res.rawBytes, true);
      await recordRecentFile({ name: res.name, kind: 'pdf', path: filePath, bytes: res.rawBytes });
      showToast(`${t('toastPdfLoaded')}: ${res.name}`);
    } else if (res.kind === 'ppt') {
      if (res.mode === 'pdf') {
        pageManager.loadPdfDocument(`ppt_${Date.now()}`, res.pdfDoc, res.rawBytes, true);
        showToast(`${t('toastPptLoaded')}: ${res.name}`);
      } else {
        pageManager.loadFallbackPptSlides(res.slides);
        showToast(t('toastPptFallback'), 3000);
      }
      await recordRecentFile({ name: res.name, kind: 'ppt', path: filePath });
    } else if (res.kind === 'image') {
      pageManager.addImagePage(res.dataUrl);
      await recordRecentFile({ name: res.name, kind: 'image', path: filePath, dataUrl: res.dataUrl });
      showToast(`${t('toastImageAdded')}: ${res.name}`);
    }
    drawer.renderRecentFiles();
    recoveryStore.scheduleSave(pageManager);
  } catch (err) {
    showToast(err?.message || 'Could not open file', 3800);
  }
}

async function initWindowsFileAssociationBridge() {
  if (!isTauriRuntime()) return;
  try {
    const { listen } = await import('@tauri-apps/api/event');
    const { invoke } = await import('@tauri-apps/api/core');

    await listen('open-file-path', (event) => {
      handleOpenFilePath(event.payload);
    });

    const startupPath = await invoke('take_startup_file_path');
    if (startupPath) {
      await handleOpenFilePath(startupPath);
      return true;
    }
  } catch {
    // Non-fatal outside desktop shell
  }
  return false;
}

// Startup: check Windows file-open arg first; otherwise check crash recovery banner once
(async () => {
  if (isNativeWpf) return;

  const openedExternal = await initWindowsFileAssociationBridge();
  if (openedExternal) return;

  const hasBackup = await recoveryStore.hasRecoverableSession();
  if (!hasBackup || recoveryPromptHandled) return;
  const banner = document.getElementById('recovery-banner');
  banner.classList.remove('hidden');

  document.getElementById('btn-recovery-restore')?.addEventListener('click', async () => {
    recoveryPromptHandled = true;
    localStorage.removeItem('captnz_recovery_pending');
    banner.classList.add('hidden');
    await recoveryStore.restoreInto(pageManager);
    showToast(t('toastRestored'));
  }, { once: true });

  document.getElementById('btn-recovery-dismiss')?.addEventListener('click', async () => {
    recoveryPromptHandled = true;
    localStorage.removeItem('captnz_recovery_pending');
    banner.classList.add('hidden');
    await recoveryStore.clear();
  }, { once: true });
})();

// Silent startup auto-update check in Tauri desktop builds
async function initAutoUpdater() {
  if (!isTauriRuntime()) return;
  try {
    const { check } = await import('@tauri-apps/plugin-updater');
    const update = await check();
    if (!update?.available) return;

    const backdrop = document.getElementById('update-modal-backdrop');
    const badge = document.getElementById('update-version-badge');
    const notes = document.getElementById('update-modal-notes');
    const progressWrap = document.getElementById('update-progress-wrap');
    const progressBar = document.getElementById('update-progress-bar');
    const progressText = document.getElementById('update-progress-text');
    const btnDismiss = document.getElementById('btn-update-dismiss');
    const btnInstall = document.getElementById('btn-update-install');
    if (!backdrop || !btnInstall || !btnDismiss) return;

    badge.textContent = `v${update.version}`;
    if (update.body?.trim()) {
      notes.textContent = update.body.trim();
    }

    const closeUpdateModal = () => {
      if (backdrop.contains(document.activeElement)) {
        document.activeElement?.blur?.();
      }
      backdrop.classList.add('hidden');
      backdrop.setAttribute('aria-hidden', 'true');
      backdrop.inert = true;
    };

    backdrop.inert = false;
    backdrop.setAttribute('aria-hidden', 'false');
    backdrop.classList.remove('hidden');

    btnDismiss.onclick = closeUpdateModal;
    btnInstall.onclick = async () => {
      btnInstall.disabled = true;
      btnDismiss.disabled = true;
      progressWrap.classList.remove('hidden');
      let downloaded = 0;
      let contentLength = 0;

      try {
        await update.downloadAndInstall((event) => {
          if (event.event === 'Started') {
            contentLength = event.data.contentLength || 0;
            progressText.textContent = t('updateDownloading');
          } else if (event.event === 'Progress') {
            downloaded += event.data.chunkLength || 0;
            if (contentLength > 0) {
              const pct = Math.min(100, Math.round((downloaded / contentLength) * 100));
              progressBar.style.width = `${pct}%`;
              progressText.textContent = `${t('updateDownloading')} ${pct}%`;
            }
          } else if (event.event === 'Finished') {
            progressBar.style.width = '100%';
          }
        });
        const { relaunch } = await import('@tauri-apps/plugin-process');
        await relaunch();
      } catch (err) {
        btnInstall.disabled = false;
        btnDismiss.disabled = false;
        progressWrap.classList.add('hidden');
        showToast(err?.message || 'Update download failed', 3500);
      }
    };
  } catch {
    // Silent no-op when offline or updater key/manifest is unavailable
  }
}

function compareSemver(a, b) {
  const pa = String(a || '').replace(/^v/i, '').split('.').map((n) => parseInt(n, 10) || 0);
  const pb = String(b || '').replace(/^v/i, '').split('.').map((n) => parseInt(n, 10) || 0);
  const len = Math.max(pa.length, pb.length);
  for (let i = 0; i < len; i++) {
    const diff = (pa[i] || 0) - (pb[i] || 0);
    if (diff !== 0) return diff;
  }
  return 0;
}

async function initWebApkUpdateCheck() {
  if (isTauriRuntime() || !navigator.onLine) return;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 8000);
  try {
    const resp = await fetch(
      'https://api.github.com/repos/caption-ajuz/Captainz-board/releases/latest',
      {
        headers: { Accept: 'application/vnd.github+json' },
        signal: controller.signal,
      }
    );
    if (!resp.ok) return;
    const release = await resp.json();
    const rawTag = String(release?.tag_name || '').trim();
    const latestVersion = rawTag.replace(/^v/i, '');
    if (!latestVersion || compareSemver(latestVersion, APP_VERSION) <= 0) return;
    if (sessionStorage.getItem('captnz_dismissed_apk_ver') === latestVersion) return;

    const apkAsset = (release.assets || []).find((a) =>
      String(a?.name || '').toLowerCase().endsWith('.apk')
    );
    const downloadUrl = apkAsset?.browser_download_url || release?.html_url;
    if (!downloadUrl) return;

    const banner = document.getElementById('apk-update-banner');
    const textEl = document.getElementById('apk-update-text');
    const linkEl = document.getElementById('btn-apk-download');
    const dismissEl = document.getElementById('btn-apk-dismiss');
    if (!banner || !textEl || !linkEl || !dismissEl) return;

    textEl.textContent = `Update v${latestVersion} available`;
    linkEl.href = downloadUrl;
    banner.classList.remove('hidden');

    dismissEl.onclick = () => {
      banner.classList.add('hidden');
      sessionStorage.setItem('captnz_dismissed_apk_ver', latestVersion);
    };
  } catch {
    // Non-blocking: ignore offline/rate-limit errors
  } finally {
    clearTimeout(timer);
  }
}

setTimeout(() => {
  initAutoUpdater();
  initWebApkUpdateCheck();
}, 1500);

// ==================== Offline PWA Service Worker & File Handlers ====================
async function handleOpenedWebFile(file) {
  if (!file) return false;
  const name = file.name || 'shared-file';
  const ext = name.split('.').pop()?.toLowerCase() || '';
  try {
    if (ext === 'cboard' || file.type === 'application/x-captnz-board') {
      const bytes = new Uint8Array(await file.arrayBuffer());
      await loadCboardFromBytes(bytes, pageManager);
      await recordRecentFile({ name, kind: 'cboard', path: null, bytes });
      drawer.renderRecentFiles();
      showToast(`${t('toastProjectLoaded')}: ${name}`);
      recoveryStore.scheduleSave(pageManager);
      return true;
    }
    if (ext === 'pdf' || file.type === 'application/pdf') {
      const rawBytes = new Uint8Array(await file.arrayBuffer());
      const pdfDoc = await loadPdfFromBytes(rawBytes);
      pageManager.loadPdfDocument(`pdf_${Date.now()}`, pdfDoc, rawBytes, true);
      await recordRecentFile({ name, kind: 'pdf', path: null, bytes: rawBytes });
      drawer.renderRecentFiles();
      showToast(`${t('toastPdfLoaded')}: ${name}`);
      recoveryStore.scheduleSave(pageManager);
      return true;
    }
    if (['png', 'jpg', 'jpeg', 'webp'].includes(ext) || file.type.startsWith('image/')) {
      const dataUrl = await new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onerror = reject;
        reader.readAsDataURL(file);
      });
      pageManager.addImagePage(dataUrl);
      await recordRecentFile({ name, kind: 'image', path: null, dataUrl });
      drawer.renderRecentFiles();
      showToast(`${t('toastImageAdded')}: ${name}`);
      recoveryStore.scheduleSave(pageManager);
      return true;
    }
  } catch (err) {
    showToast(err?.message || 'Could not open file', 3500);
  }
  return false;
}

if ('serviceWorker' in navigator && !isTauriRuntime()) {
  window.addEventListener('load', () => {
    navigator.serviceWorker.register('./sw.js').catch(() => {
      // Non-fatal if SW registration is unavailable
    });
  });
}

if ('launchQueue' in window && typeof window.launchQueue.setConsumer === 'function') {
  window.launchQueue.setConsumer(async (launchParams) => {
    if (!launchParams?.files?.length) return;
    for (const handle of launchParams.files) {
      try {
        const file = await handle.getFile();
        await handleOpenedWebFile(file);
      } catch {
        // Ignore unreadable file handle
      }
    }
  });
}

(async () => {
  const params = new URLSearchParams(window.location.search);
  if (params.get('shared') === '1' && 'caches' in window) {
    try {
      const cache = await caches.open('captnz-share-target-v1');
      const res = await cache.match('/__shared_file__');
      if (res) {
        const blob = await res.blob();
        const rawName = res.headers.get('X-Shared-Filename');
        const name = rawName ? decodeURIComponent(rawName) : 'shared-file';
        const file = new File([blob], name, { type: blob.type });
        await cache.delete('/__shared_file__');
        await handleOpenedWebFile(file);
      }
      window.history.replaceState({}, '', window.location.pathname);
    } catch {
      // Ignore share cache read errors
    }
  }
})();

// ==================== Native WPF WebView2 HUD Event Bridge ====================
if (isNativeWpf) {
  const lassoEl = document.getElementById('lasso-actions');
  const lassoColorPopover = document.getElementById('lasso-color-popover');
  const snipEl = document.getElementById('snip-actions');

  const positionFloatingBarNearRect = (el, bounds) => {
    if (!el || !bounds || typeof bounds.x !== 'number') return;
    const vw = window.innerWidth || 1280;
    const vh = window.innerHeight || 720;
    const halfW = Math.min((el.offsetWidth || 340) / 2, vw * 0.45);
    const cx = Math.max(halfW + 16, Math.min(vw - halfW - 16, bounds.x + bounds.w / 2));
    const barH = el.offsetHeight || 48;
    const preferAbove = bounds.y - barH - 14 >= 14;
    const top = preferAbove
      ? bounds.y - barH - 14
      : Math.min(vh - barH - 16, bounds.y + bounds.h + 14);
    el.style.left = `${Math.round(cx)}px`;
    el.style.top = `${Math.round(Math.max(14, top))}px`;
  };

  document.getElementById('btn-lasso-move')?.addEventListener('click', () => postToNative('lasso-move-resize'));
  document.getElementById('btn-lasso-duplicate')?.addEventListener('click', () => postToNative('lasso-duplicate'));
  document.getElementById('btn-lasso-color-toggle')?.addEventListener('click', () => {
    lassoColorPopover?.classList.toggle('hidden');
  });
  document.querySelectorAll('.lasso-color-dot').forEach((dot) => {
    dot.addEventListener('click', () => {
      const color = dot.dataset.lassoColor;
      if (color) postToNative('lasso-color', { color });
      lassoColorPopover?.classList.add('hidden');
    });
  });
  document.getElementById('btn-lasso-delete')?.addEventListener('click', () => {
    lassoColorPopover?.classList.add('hidden');
    postToNative('lasso-delete');
  });
  document.getElementById('btn-lasso-to-text')?.addEventListener('click', () => {
    lassoColorPopover?.classList.add('hidden');
    postToNative('lasso-to-text');
  });
  document.getElementById('btn-lasso-new-page')?.addEventListener('click', () => {
    lassoColorPopover?.classList.add('hidden');
    postToNative('lasso-new-page');
  });
  document.getElementById('btn-lasso-cancel')?.addEventListener('click', () => {
    lassoColorPopover?.classList.add('hidden');
    postToNative('lasso-cancel');
  });

  document.getElementById('btn-snip-insert')?.addEventListener('click', () => postToNative('snip-insert'));
  document.getElementById('btn-snip-copy')?.addEventListener('click', () => postToNative('snip-copy'));
  document.getElementById('btn-snip-save')?.addEventListener('click', () => postToNative('snip-save'));
  document.getElementById('btn-snip-cancel')?.addEventListener('click', () => postToNative('snip-cancel'));

  document.getElementById('btn-smart-convert')?.addEventListener('click', () => postToNative('smart-convert'));
  document.getElementById('btn-smart-dismiss')?.addEventListener('click', () => postToNative('smart-dismiss'));

  document.getElementById('btn-recovery-restore')?.addEventListener('click', () => {
    recoveryPromptHandled = true;
    localStorage.removeItem('captnz_recovery_pending');
    document.getElementById('recovery-banner')?.classList.add('hidden');
    postToNative('recovery-restore');
  });
  document.getElementById('btn-recovery-dismiss')?.addEventListener('click', () => {
    recoveryPromptHandled = true;
    localStorage.removeItem('captnz_recovery_pending');
    document.getElementById('recovery-banner')?.classList.add('hidden');
    postToNative('recovery-dismiss');
  });

  window.chrome.webview.addEventListener('message', (ev) => {
    const msg = ev?.data;
    if (!msg || typeof msg !== 'object') return;

    if (msg.type === 'sync-state') {
      if (typeof msg.currentPageIndex === 'number' && typeof msg.pageCount === 'number') {
        navControls?.update(msg.currentPageIndex, msg.pageCount);
      }
      if (typeof msg.zoomScale === 'number') {
        orb?.setZoom(msg.zoomScale);
      }
      if (msg.background) {
        drawer?.setActiveBackground(msg.background);
      }
      if (msg.color) {
        orb?.setColor(msg.color);
      }
      if (msg.tool) {
        orb?.setTool(msg.tool);
      }
      if (typeof msg.lassoVisible === 'boolean') {
        lassoEl?.classList.toggle('hidden', !msg.lassoVisible);
        if (!msg.lassoVisible) {
          lassoColorPopover?.classList.add('hidden');
        } else if (msg.lassoBounds) {
          requestAnimationFrame(() => positionFloatingBarNearRect(lassoEl, msg.lassoBounds));
        }
      }
      if (typeof msg.snipVisible === 'boolean') {
        snipEl?.classList.toggle('hidden', !msg.snipVisible);
        if (msg.snipVisible && msg.snipBounds) {
          requestAnimationFrame(() => positionFloatingBarNearRect(snipEl, msg.snipBounds));
        }
      }
      if (typeof msg.smartChipVisible === 'boolean') {
        smartInkChipEl?.classList.toggle('hidden', !msg.smartChipVisible);
        if (msg.smartChipVisible && msg.smartChipBounds) {
          requestAnimationFrame(() => positionFloatingBarNearRect(smartInkChipEl, msg.smartChipBounds));
        }
      }
      if (typeof msg.recoveryVisible === 'boolean') {
        const showRecovery = msg.recoveryVisible && !recoveryPromptHandled;
        document.getElementById('recovery-banner')?.classList.toggle('hidden', !showRecovery);
      }
      if (msg.geometryState && typeof msg.geometryState === 'object') {
        for (const [toolName, active] of Object.entries(msg.geometryState)) {
          orb?.setGeometryToolState(toolName, Boolean(active));
        }
      }
      if (msg.smartInkLast) {
        orb?.setSmartInkLast(msg.smartInkLast);
      }
      if (typeof msg.touchLocked === 'boolean') {
        orb?.setTouchLocked(msg.touchLocked);
      }
      if (Array.isArray(msg.recentFiles)) {
        const listEl = document.getElementById('recent-files-list');
        const badgeEl = document.getElementById('recent-count-badge');
        if (badgeEl) badgeEl.textContent = String(msg.recentFiles.length);
        if (listEl) {
          listEl.innerHTML = '';
          if (msg.recentFiles.length === 0) {
            const empty = document.createElement('div');
            empty.className = 'recent-empty';
            empty.textContent = t('noRecentFiles');
            listEl.appendChild(empty);
          } else {
            for (const rf of msg.recentFiles) {
              const btn = document.createElement('button');
              btn.type = 'button';
              btn.className = 'recent-file-item';
              btn.textContent = rf.Name || rf.name || 'File';
              btn.onclick = () => {
                drawer?.close();
                postToNative('open-recent', { path: rf.Path || rf.path, kind: rf.Kind || rf.kind });
              };
              listEl.appendChild(btn);
            }
          }
        }
      }
      if (Array.isArray(msg.pages)) {
        drawer?.renderNativePages(msg.pages, msg.currentPageIndex ?? 0);
      }
    } else if (msg.type === 'show-toast') {
      showToast(msg.text || '', msg.duration || 2200);
    } else if (msg.type === 'close-orb') {
      orb?.close();
    } else if (msg.type === 'geometry-state') {
      orb?.setGeometryToolState(msg.tool, Boolean(msg.active));
    } else if (msg.type === 'run-tesseract-ocr') {
      (async () => {
        try {
          const { text, langCode } = await offlineOcr.recognizeImageDataUrl(msg.imageDataUrl, msg.lang || getLanguage());
          postToNative('tesseract-ocr-result', {
            requestId: msg.requestId,
            text: text || '',
            langCode: langCode || 'eng',
          });
        } catch (err) {
          postToNative('tesseract-ocr-result', {
            requestId: msg.requestId,
            text: '',
            error: err?.message || 'OCR failed',
          });
        }
      })();
    } else if (msg.type === 'update-available') {
      const banner = document.getElementById('apk-update-banner');
      const textEl = document.getElementById('apk-update-text');
      const linkEl = document.getElementById('btn-apk-download');
      const dismissEl = document.getElementById('btn-apk-dismiss');
      if (banner && textEl && linkEl && dismissEl) {
        textEl.textContent = `Update v${msg.version} available`;
        linkEl.textContent = 'Update Now';
        linkEl.href = '#';
        linkEl.onclick = (e) => {
          e.preventDefault();
          banner.classList.add('hidden');
          postToNative('install-update');
        };
        dismissEl.onclick = () => banner.classList.add('hidden');
        banner.classList.remove('hidden');
      }
    }
  });

  // Tell C# the HUD is ready for initial sync and sync saved language
  setTimeout(() => {
    postToNative('hud-ready');
    notifyNativeLanguage(getLanguage());
  }, 80);
}
