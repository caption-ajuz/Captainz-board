/**
 * Captnz Board — Native Windows Ink (WPF + WebView2) Transparent HUD Bridge
 * Tracks visible HTML HUD bounding boxes for Win32 SetWindowRgn hit-test pass-through
 * and forwards all UI controls to the native InkCanvas / PdfImport / SmartInk / Share engines.
 */

export const isNativeWpf = typeof window !== 'undefined' && Boolean(window.chrome?.webview);

export function postToNative(type, payload = {}) {
  if (!isNativeWpf) return;
  try {
    window.chrome.webview.postMessage({ type, ...payload });
  } catch {
    // Ignore if webview is tearing down
  }
}

function isElementVisible(el) {
  if (!el) return false;
  if (el.classList.contains('hidden')) return false;
  const style = window.getComputedStyle(el);
  if (style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
  return true;
}

export function collectHudRects() {
  const rects = [];
  const addEl = (el) => {
    if (!isElementVisible(el)) return;
    const r = el.getBoundingClientRect();
    if (r.width <= 1 || r.height <= 1) return;
    rects.push({
      x: Math.floor(r.left),
      y: Math.floor(r.top),
      w: Math.ceil(r.width),
      h: Math.ceil(r.height),
    });
  };

  // Fullscreen modal backdrops cover the entire viewport when open
  for (const id of ['periodic-modal-backdrop', 'share-modal-backdrop', 'update-modal-backdrop', 'drawer-backdrop']) {
    const el = document.getElementById(id);
    if (isElementVisible(el)) {
      rects.push({ x: 0, y: 0, w: window.innerWidth, h: window.innerHeight });
      return rects;
    }
  }

  addEl(document.getElementById('btn-hamburger'));
  const drawer = document.getElementById('slide-drawer');
  if (drawer?.classList.contains('open')) addEl(drawer);

  addEl(document.getElementById('nav-prev-dock'));
  addEl(document.getElementById('nav-next-dock'));

  const orbPanel = document.getElementById('orb-panel');
  if (isElementVisible(orbPanel)) {
    addEl(orbPanel);
  }
  addEl(document.getElementById('btn-orb-toggle'));

  addEl(document.getElementById('lasso-actions'));
  addEl(document.getElementById('smart-ink-chip'));
  addEl(document.getElementById('recovery-banner'));
  addEl(document.getElementById('apk-update-banner'));
  addEl(document.getElementById('toast'));

  return rects;
}

export function initHudRectTracker() {
  if (!isNativeWpf) return;
  document.documentElement.classList.add('native-hud-mode');

  let rafPending = false;
  let lastJson = '';

  const sendNow = () => {
    rafPending = false;
    const rects = collectHudRects();
    const dpr = window.devicePixelRatio || 1;
    const json = JSON.stringify({ rects, dpr });
    if (json === lastJson) return;
    lastJson = json;
    postToNative('hud-rects', { rects, dpr });
  };

  const scheduleSend = () => {
    if (rafPending) return;
    rafPending = true;
    requestAnimationFrame(sendNow);
  };

  const mo = new MutationObserver(scheduleSend);
  mo.observe(document.body, {
    subtree: true,
    attributes: true,
    attributeFilter: ['class', 'style', 'hidden'],
    childList: true,
  });

  const ro = new ResizeObserver(scheduleSend);
  for (const id of [
    'btn-hamburger',
    'slide-drawer',
    'nav-prev-dock',
    'nav-next-dock',
    'toolbox-orb-dock',
    'orb-panel',
    'lasso-actions',
    'smart-ink-chip',
    'recovery-banner',
    'toast',
  ]) {
    const el = document.getElementById(id);
    if (el) ro.observe(el);
  }

  window.addEventListener('resize', scheduleSend);
  window.addEventListener('transitionend', scheduleSend);
  document.addEventListener('pointermove', (e) => {
    if (e.buttons > 0) scheduleSend();
  });
  document.addEventListener('pointerup', scheduleSend);

  setTimeout(sendNow, 50);
  setTimeout(sendNow, 250);
  return scheduleSend;
}
