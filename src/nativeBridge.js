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

export function notifyNativeLanguage(lang) {
  postToNative('set-language', { lang });
}

function isElementVisible(el) {
  if (!el) return false;
  if (el.classList.contains('hidden')) return false;
  const style = window.getComputedStyle(el);
  if (style.display === 'none' || style.visibility === 'hidden') return false;
  return true;
}

export function collectHudRects() {
  const rects = [];
  const dpr = window.devicePixelRatio || 1;
  const addEl = (el) => {
    if (!isElementVisible(el)) return;
    const r = el.getBoundingClientRect();
    const left = Math.floor(r.left * dpr);
    const top = Math.floor(r.top * dpr);
    const right = Math.ceil(r.right * dpr);
    const bottom = Math.ceil(r.bottom * dpr);
    const w = right - left;
    const h = bottom - top;
    if (w <= 1 || h <= 1) return;
    rects.push({
      left,
      top,
      right,
      bottom,
      x: left,
      y: top,
      w,
      h,
    });
  };

  // Fullscreen modal backdrops cover the entire viewport when open
  for (const id of ['periodic-modal-backdrop', 'share-modal-backdrop', 'update-modal-backdrop', 'drawer-backdrop']) {
    const el = document.getElementById(id);
    if (isElementVisible(el)) {
      const right = Math.ceil(window.innerWidth * dpr);
      const bottom = Math.ceil(window.innerHeight * dpr);
      rects.push({ left: 0, top: 0, right, bottom, x: 0, y: 0, w: right, h: bottom });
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
  addEl(document.getElementById('snip-actions'));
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
  mo.observe(document.documentElement, {
    subtree: true,
    attributes: true,
    attributeFilter: ['class', 'style', 'hidden', 'dir', 'lang'],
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
    'snip-actions',
    'smart-ink-chip',
    'recovery-banner',
    'toast',
  ]) {
    const el = document.getElementById(id);
    if (el) ro.observe(el);
  }

  window.addEventListener('resize', scheduleSend);
  window.addEventListener('transitionend', sendNow);
  window.addEventListener('animationend', sendNow);
  document.addEventListener('pointermove', (e) => {
    if (e.buttons > 0) scheduleSend();
  });
  document.addEventListener('pointerup', scheduleSend);

  // Re-send hud-rects after orb toggle, hamburger, or modal triggers update DOM state
  for (const id of ['btn-orb-toggle', 'btn-hamburger']) {
    document.getElementById(id)?.addEventListener('click', () => {
      requestAnimationFrame(sendNow);
      setTimeout(sendNow, 60);
      setTimeout(sendNow, 250);
      setTimeout(sendNow, 320);
    });
  }

  setTimeout(sendNow, 50);
  setTimeout(sendNow, 250);
  return scheduleSend;
}
