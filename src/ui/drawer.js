/**
 * Captnz Board — Slide Drawer Controller
 */

import { applyLanguage, t } from '../i18n/translations.js';
import { formatRelativeTime } from '../document/recentFiles.js';

export class SlideDrawer {
  constructor({
    onOpenCboard,
    onSaveCboard,
    onOpenPdf,
    onOpenPpt,
    onImportImage,
    onExportPdf,
    onShareBoard,
    onOpenRecent,
    onRemoveRecent,
    getRecentFiles,
    onBackgroundChange,
    onThemeToggle,
    onPalmToggle,
    onLanguageChange,
    onSelectPage,
    onDeletePage,
    onDuplicatePage,
    onClearPage,
    onNewBoard,
    onBeforeOpen,
    onRequestThumbnail,
  }) {
    this.drawer = document.getElementById('slide-drawer');
    this.backdrop = document.getElementById('drawer-backdrop');
    this.btnHamburger = document.getElementById('btn-hamburger');
    this.thumbList = document.getElementById('thumbnail-list');
    this.btnTheme = document.getElementById('btn-toggle-theme');
    this.btnPalm = document.getElementById('btn-toggle-palm');
    this.selectLang = document.getElementById('select-language');

    this.onSelectPage = onSelectPage;
    this.onDeletePage = onDeletePage;
    this.onDuplicatePage = onDuplicatePage;
    this.onLanguageChange = onLanguageChange;
    this.onBeforeOpen = onBeforeOpen;
    this.onRequestThumbnail = onRequestThumbnail;
    this.onOpenRecent = onOpenRecent;
    this.onRemoveRecent = onRemoveRecent;
    this.getRecentFiles = getRecentFiles;
    this.btnRecentToggle = document.getElementById('btn-toggle-recent');
    this.recentListEl = document.getElementById('recent-files-list');
    this.recentBadgeEl = document.getElementById('recent-count-badge');
    this._recentOpen = false;
    this._thumbObserver = null;
    this._renderVersion = 0;
    this._thumbQueue = [];
    this._thumbWorkerRunning = false;
    this.isOpen = false;
    this.drawer.inert = true;

    this.btnHamburger.addEventListener('click', () => this.toggle());
    document.getElementById('btn-close-drawer').addEventListener('click', () => this.close());
    this.backdrop.addEventListener('click', () => this.close());
    window.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && this.isOpen) this.close();
    });

    const drawerActions = [
      ['btn-open-cboard', onOpenCboard],
      ['btn-save-cboard', onSaveCboard],
      ['btn-open-pdf', onOpenPdf],
      ['btn-open-ppt', onOpenPpt],
      ['btn-import-img', onImportImage],
      ['btn-export-pdf', onExportPdf],
      ['btn-share-board', onShareBoard],
      ['btn-clear-page', onClearPage],
      ['btn-new-session', onNewBoard],
    ];
    for (const [id, handler] of drawerActions) {
      document.getElementById(id)?.addEventListener('click', () => {
        this.close();
        handler?.();
      });
    }

    // Background switcher
    document.querySelectorAll('#bg-switcher .bg-chip').forEach((btn) => {
      btn.addEventListener('click', () => {
        const bg = btn.dataset.bg;
        this.setActiveBackground(bg);
        onBackgroundChange?.(bg);
      });
    });

    // Dark / Light mode toggle
    this.btnTheme.addEventListener('click', () => {
      const next = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
      this.setTheme(next);
      onThemeToggle?.(next);
    });

    // Palm Eraser / Palm Reject toggle
    this.palmMode = 'eraser';
    this.btnPalm.addEventListener('click', () => {
      this.palmMode = this.palmMode === 'eraser' ? 'reject' : 'eraser';
      this.btnPalm.textContent = t(this.palmMode === 'eraser' ? 'palmEraser' : 'palmReject');
      onPalmToggle?.(this.palmMode);
    });

    // Language selector
    this.selectLang.addEventListener('change', (e) => {
      const lang = e.target.value;
      applyLanguage(lang);
      this._refreshDynamicLabels();
      this.renderRecentFiles();
      this.onLanguageChange?.(lang);
    });

    // Collapsible Open Recent list
    this.btnRecentToggle?.addEventListener('click', () => {
      this._recentOpen = !this._recentOpen;
      this.recentListEl?.classList.toggle('hidden', !this._recentOpen);
      this.btnRecentToggle.setAttribute('aria-expanded', String(this._recentOpen));
    });
    this.renderRecentFiles();
  }

  renderRecentFiles() {
    if (!this.recentListEl || !this.getRecentFiles) return;
    const items = this.getRecentFiles() || [];
    if (this.recentBadgeEl) {
      this.recentBadgeEl.textContent = String(items.length);
    }
    this.recentListEl.innerHTML = '';
    if (items.length === 0) {
      const empty = document.createElement('div');
      empty.className = 'recent-empty';
      empty.textContent = t('noRecentFiles');
      this.recentListEl.appendChild(empty);
      return;
    }

    for (const item of items) {
      const row = document.createElement('div');
      row.className = 'recent-item';
      row.tabIndex = 0;
      row.setAttribute('role', 'button');

      const badge = document.createElement('span');
      badge.className = `recent-type-badge type-${item.kind}`;
      badge.textContent = (item.kind || 'file').toUpperCase();

      const info = document.createElement('div');
      info.className = 'recent-info';
      const nameEl = document.createElement('span');
      nameEl.className = 'recent-name';
      nameEl.textContent = item.name;
      const timeEl = document.createElement('span');
      timeEl.className = 'recent-time';
      timeEl.textContent = formatRelativeTime(item.updatedAt);
      info.appendChild(nameEl);
      info.appendChild(timeEl);

      const rmBtn = document.createElement('button');
      rmBtn.type = 'button';
      rmBtn.className = 'recent-remove-btn';
      rmBtn.title = 'Remove';
      rmBtn.textContent = '✕';
      rmBtn.addEventListener('click', async (e) => {
        e.stopPropagation();
        await this.onRemoveRecent?.(item.id);
        this.renderRecentFiles();
      });

      row.appendChild(badge);
      row.appendChild(info);
      row.appendChild(rmBtn);

      const openItem = () => {
        this.close();
        this.onOpenRecent?.(item);
      };
      row.addEventListener('click', openItem);
      row.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
          e.preventDefault();
          openItem();
        }
      });

      this.recentListEl.appendChild(row);
    }
  }

  setTheme(theme) {
    document.documentElement.dataset.theme = theme;
    localStorage.setItem('captnz_theme', theme);
    this.btnTheme.textContent = t(theme === 'dark' ? 'darkMode' : 'lightMode');
  }

  setActiveBackground(bg) {
    document.querySelectorAll('#bg-switcher .bg-chip').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.bg === bg);
    });
  }

  _refreshDynamicLabels() {
    const theme = document.documentElement.dataset.theme || 'dark';
    this.btnTheme.textContent = t(theme === 'dark' ? 'darkMode' : 'lightMode');
    this.btnPalm.textContent = t(this.palmMode === 'eraser' ? 'palmEraser' : 'palmReject');
  }

  open() {
    this.onBeforeOpen?.();
    this.renderRecentFiles();
    this.isOpen = true;
    this.drawer.inert = false;
    this.drawer.classList.add('open');
    this.drawer.setAttribute('aria-hidden', 'false');
    this.backdrop.classList.remove('hidden');
  }

  close() {
    this.isOpen = false;
    if (this.drawer.contains(document.activeElement)) {
      document.activeElement?.blur?.();
      this.btnHamburger?.focus?.({ preventScroll: true });
    }
    this.drawer.classList.remove('open');
    this.drawer.inert = true;
    this.drawer.setAttribute('aria-hidden', 'true');
    this.backdrop.classList.add('hidden');
  }

  toggle() {
    if (this.isOpen) this.close();
    else this.open();
  }

  _createPageCard({ idx, title, typeTag = '', thumbnail = null, isActive = false, canDelete = true }) {
    const card = document.createElement('div');
    card.className = `thumb-card thumbnail-card${isActive ? ' active' : ''}`;
    card.tabIndex = 0;
    card.setAttribute('role', 'button');
    card.setAttribute('aria-label', title);
    card.dataset.pageIdx = String(idx);

    if (thumbnail) {
      const img = document.createElement('img');
      img.src = thumbnail;
      img.alt = title;
      img.loading = 'lazy';
      img.decoding = 'async';
      card.appendChild(img);
    }

    const topRow = document.createElement('div');
    topRow.className = 'thumb-top-row';

    const badge = document.createElement('span');
    badge.className = 'thumb-badge';
    badge.textContent = String(idx + 1);
    topRow.appendChild(badge);

    const actions = document.createElement('div');
    actions.className = 'thumb-actions';

    const dup = document.createElement('button');
    dup.type = 'button';
    dup.className = 'thumb-action-btn thumb-duplicate';
    dup.setAttribute('aria-label', t('duplicatePage'));
    dup.title = t('duplicatePage');
    dup.innerHTML =
      '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>';
    dup.addEventListener('pointerdown', (e) => e.stopPropagation());
    dup.addEventListener('click', (e) => {
      e.stopPropagation();
      this.onDuplicatePage?.(idx);
    });
    actions.appendChild(dup);

    if (canDelete) {
      const del = document.createElement('button');
      del.type = 'button';
      del.className = 'thumb-action-btn thumb-delete';
      del.setAttribute('aria-label', t('deletePage'));
      del.title = t('deletePage');
      del.innerHTML =
        '<svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round"><line x1="6" y1="6" x2="18" y2="18"/><line x1="18" y1="6" x2="6" y2="18"/></svg>';
      del.addEventListener('pointerdown', (e) => e.stopPropagation());
      del.addEventListener('click', (e) => {
        e.stopPropagation();
        this.onDeletePage?.(idx);
      });
      actions.appendChild(del);
    }

    topRow.appendChild(actions);
    card.appendChild(topRow);

    const footer = document.createElement('div');
    footer.className = 'thumb-footer';

    const titleEl = document.createElement('span');
    titleEl.className = 'thumb-title';
    titleEl.textContent = title;
    footer.appendChild(titleEl);

    if (typeTag) {
      const typeEl = document.createElement('span');
      typeEl.className = 'thumb-type';
      typeEl.textContent = typeTag;
      footer.appendChild(typeEl);
    }

    card.appendChild(footer);

    const selectCard = () => {
      this.onSelectPage?.(idx);
      this.close(); // Auto-hide drawer when tapping a slide
    };
    card.addEventListener('click', selectCard);
    card.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        selectCard();
      }
    });

    return card;
  }

  renderNativePages(nativePages, currentIndex) {
    this._renderVersion += 1;
    this._thumbObserver?.disconnect();
    this._thumbQueue = [];
    this.thumbList.innerHTML = '';

    const fragment = document.createDocumentFragment();
    let activeCardEl = null;

    nativePages.forEach((p, idx) => {
      const typeTag = p.type === 'pdf' ? 'PDF' : p.type === 'image' ? 'IMG' : '';
      const title = p.label || `Page ${idx + 1}`;
      const isActive = idx === currentIndex;
      const card = this._createPageCard({
        idx,
        title,
        typeTag,
        thumbnail: p.thumbnail || null,
        isActive,
        canDelete: nativePages.length > 1,
      });
      if (isActive) activeCardEl = card;
      fragment.appendChild(card);
    });

    this.thumbList.appendChild(fragment);
    if (activeCardEl) {
      activeCardEl.scrollIntoView({ block: 'nearest' });
    }
  }

  renderThumbnails(pages, currentIndex) {
    this._renderVersion += 1;
    const version = this._renderVersion;
    this._thumbObserver?.disconnect();
    this._thumbQueue = [];
    this.thumbList.innerHTML = '';

    const fragment = document.createDocumentFragment();
    let activeCardEl = null;

    const pendingCards = [];
    pages.forEach((page, idx) => {
      const title = page.type === 'pdf'
        ? `Slide ${page.pdfPageNum || idx + 1}`
        : page.type === 'image'
          ? `Image ${idx + 1}`
          : `Page ${idx + 1}`;
      const typeTag = page.type === 'pdf' ? 'PDF' : page.type === 'image' ? 'IMG' : '';
      const isActive = idx === currentIndex;

      const card = this._createPageCard({
        idx,
        title,
        typeTag,
        thumbnail: page.thumbnail || null,
        isActive,
        canDelete: pages.length > 1,
      });

      if (isActive) activeCardEl = card;

      if (!page.thumbnail && this.onRequestThumbnail) {
        pendingCards.push({ card, page, idx });
      }

      fragment.appendChild(card);
    });

    this.thumbList.appendChild(fragment);

    if (activeCardEl) {
      activeCardEl.scrollIntoView({ block: 'nearest' });
    }

    if (pendingCards.length > 0 && typeof IntersectionObserver !== 'undefined') {
      const cardMap = new Map(pendingCards.map((item) => [item.card, item]));
      this._thumbObserver = new IntersectionObserver(
        (entries) => {
          if (version !== this._renderVersion) return;
          for (const entry of entries) {
            if (!entry.isIntersecting) continue;
            const item = cardMap.get(entry.target);
            if (!item) continue;
            this._thumbObserver.unobserve(entry.target);
            cardMap.delete(entry.target);
            this._enqueueThumbnail(item, version);
          }
        },
        { root: this.thumbList, rootMargin: '240px 0px', threshold: 0.01 }
      );
      for (const { card } of pendingCards) {
        this._thumbObserver.observe(card);
      }
    }
  }

  _enqueueThumbnail(item, version) {
    this._thumbQueue.push({ ...item, version });
    if (!this._thumbWorkerRunning) {
      this._drainThumbnailQueue();
    }
  }

  async _drainThumbnailQueue() {
    this._thumbWorkerRunning = true;
    try {
      while (this._thumbQueue.length > 0) {
        const job = this._thumbQueue.shift();
        if (job.version !== this._renderVersion || !this.isOpen) continue;
        if (job.page.thumbnail) continue;
        try {
          const dataUrl = await this.onRequestThumbnail?.(job.page);
          if (job.version !== this._renderVersion || !dataUrl) continue;
          if (!job.card.querySelector('img')) {
            const img = document.createElement('img');
            img.src = dataUrl;
            img.alt = `Page ${job.idx + 1}`;
            img.decoding = 'async';
            job.card.prepend(img);
          }
        } catch {
          // Ignore cancelled/failed lazy thumbnail renders
        }
        await new Promise((r) => setTimeout(r, 0));
      }
    } finally {
      this._thumbWorkerRunning = false;
    }
  }
}
