/* ==========================================================================
   P2PRemote · Prototype interactions
   纯原生 JS，无构建依赖；所有页面共用。
   ========================================================================== */
(function () {
  'use strict';

  const $ = (sel, root = document) => root.querySelector(sel);
  const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
  const pad = (n) => String(n).padStart(2, '0');
  const esc = (str) => String(str).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  /* ---------- Icons used by dynamic content ---------- */
  const I = {
    check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg>',
    arrow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12h14M13 6l6 6-6 6"/></svg>',
    monitor: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="4" width="19" height="13" rx="2.5"/><path d="M8 21h8M12 17v4"/></svg>',
    eye: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/></svg>',
    terminal: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="4" width="19" height="16" rx="3"/><path d="m7 9 3.5 3L7 15M13 15h4"/></svg>',
    folderUp: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M3 8a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z"/><path d="M12 16v-5m-2.5 2.5L12 11l2.5 2.5"/></svg>',
    monitorOff: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 4l16 16"/><path d="M9 4h10.5a2 2 0 0 1 2 2v9.5M3 6.5A2.5 2.5 0 0 1 5.5 4M2.5 8v7a2.5 2.5 0 0 0 2.5 2.5h9"/><path d="M8 21h8M12 17.5V21"/></svg>',
    pin: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 17v5M5 3l14 0-2 7 3 3H4l3-3-2-7Z"/></svg>',
    info: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h.01"/></svg>',
    warn: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M10.3 4.2 2.7 17.4A1.8 1.8 0 0 0 4.3 20h15.4a1.8 1.8 0 0 0 1.6-2.6L13.7 4.2a2 2 0 0 0-3.4 0Z"/><path d="M12 9v4M12 16.5h.01"/></svg>',
    settings: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.9l.1.1a2 2 0 1 1-2.8 2.8l-.1-.1a1.7 1.7 0 0 0-1.9-.3 1.7 1.7 0 0 0-1 1.5V21a2 2 0 1 1-4 0v-.1a1.7 1.7 0 0 0-1.1-1.6 1.7 1.7 0 0 0-1.9.3l-.1.1a2 2 0 1 1-2.8-2.8l.1-.1a1.7 1.7 0 0 0 .3-1.9 1.7 1.7 0 0 0-1.5-1H3a2 2 0 1 1 0-4h.1a1.7 1.7 0 0 0 1.6-1.1 1.7 1.7 0 0 0-.3-1.9l-.1-.1a2 2 0 1 1 2.8-2.8l.1.1a1.7 1.7 0 0 0 1.9.3h.1a1.7 1.7 0 0 0 1-1.5V3a2 2 0 1 1 4 0v.1a1.7 1.7 0 0 0 1 1.5 1.7 1.7 0 0 0 1.9-.3l.1-.1a2 2 0 1 1 2.8 2.8l-.1.1a1.7 1.7 0 0 0-.3 1.9v.1a1.7 1.7 0 0 0 1.5 1H21a2 2 0 1 1 0 4h-.1a1.7 1.7 0 0 0-1.5 1Z"/></svg>',
    shield: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 4.5 6v5.6c0 4.4 3.1 7.9 7.5 9.4 4.4-1.5 7.5-5 7.5-9.4V6L12 3Z"/><path d="m9 12 2.2 2.2L15.2 10"/></svg>',
    info2: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 10.5V16M12 7.5h.01"/></svg>',
    copy: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="8" y="8" width="12" height="12" rx="2.5"/><path d="M16 8V6.5A2.5 2.5 0 0 0 13.5 4h-7A2.5 2.5 0 0 0 4 6.5v7A2.5 2.5 0 0 0 6.5 16H8"/></svg>',
    edit: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 20h4.2L19 9.2a2 2 0 0 0 0-2.8l-1.4-1.4a2 2 0 0 0-2.8 0L4 15.8V20Z"/><path d="m13.5 6.5 4 4"/></svg>',
    more: '<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="5" cy="12" r="1.6"/><circle cx="12" cy="12" r="1.6"/><circle cx="19" cy="12" r="1.6"/></svg>',
    moreV: '<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="12" cy="5" r="1.7"/><circle cx="12" cy="12" r="1.7"/><circle cx="12" cy="19" r="1.7"/></svg>',
    trash: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 7h16M9 7V5h6v2M6.5 7l.8 12.2A2 2 0 0 0 9.3 21h5.4a2 2 0 0 0 2-1.8L17.5 7"/><path d="M10 11v6M14 11v6"/></svg>',
    wake: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v8M8 5.5a8 8 0 1 0 8 0"/></svg>',
    user: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="8" r="4"/><path d="M4 21a8 8 0 0 1 16 0"/></svg>'
  };

  /* ---------- Toasts ---------- */
  let toastStack;
  function toast(message, type = 'success', duration = 2600) {
    if (!toastStack) {
      toastStack = document.createElement('div');
      toastStack.className = 'toast-stack';
      document.body.appendChild(toastStack);
    }
    const iconMap = { success: I.check, info: I.info2, warn: I.warn };
    if (type === 'warn' && message.includes('不可用')) {
      // allow warn icon without forcing class
    }
    const el = document.createElement('div');
    el.className = 'toast' + (type === 'info' ? ' toast--info' : type === 'warn' ? ' toast--warn' : '');
    el.setAttribute('role', 'status');
    el.innerHTML = (iconMap[type] || I.check) + '<span>' + esc(message) + '</span>';
    toastStack.appendChild(el);
    window.setTimeout(() => {
      el.classList.add('is-leaving');
      window.setTimeout(() => el.remove(), 220);
    }, duration);
  }
  window.P2P = { toast };

  /* ---------- Popovers / account menu ---------- */
  function closePopovers(except) {
    $$('.popover').forEach((p) => {
      if (p !== except) p.hidden = true;
    });
  }
  $$('[data-popover]').forEach((btn) => {
    btn.addEventListener('click', (e) => {
      e.stopPropagation();
      const target = document.getElementById(btn.dataset.popover);
      if (!target) return;
      const willOpen = target.hidden;
      closePopovers(target);
      target.hidden = !willOpen;
      btn.setAttribute('aria-expanded', String(willOpen));
    });
  });
  document.addEventListener('click', (e) => {
    if (!e.target.closest('.popover') && !e.target.closest('[data-popover]')) closePopovers();
  });

  /* ---------- Generic modal / drawer ---------- */
  function openOverlay(el) {
    if (!el) return;
    el.hidden = false;
    const focusEl = el.querySelector('[autofocus], input, textarea, select');
    window.setTimeout(() => { if (focusEl) focusEl.focus(); }, 80);
  }
  function closeOverlay(el) {
    if (el) el.hidden = true;
  }
  document.addEventListener('click', (e) => {
    const opener = e.target.closest('[data-open-modal]');
    if (opener) {
      e.preventDefault();
      openOverlay(document.getElementById(opener.dataset.openModal));
      return;
    }
    const closer = e.target.closest('[data-close-modal]');
    if (closer) {
      const overlay = closer.closest('.overlay, .modal, .drawer');
      closeOverlay(overlay);
      return;
    }
    if (e.target.classList.contains('overlay') && e.target.hasAttribute('data-backdrop-close')) {
      closeOverlay(e.target);
    }
  });
  document.addEventListener('keydown', (e) => {
    if (e.key !== 'Escape') return;
    $$('.overlay').forEach((ov) => { if (!ov.hidden) closeOverlay(ov); });
    closePopovers();
    const ctx = $('.ctx-menu');
    if (ctx) ctx.remove();
  });

  /* ---------- Generic sidebar collapse ---------- */
  $$('[data-collapse]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const group = btn.closest('.side-group');
      if (!group) return;
      const collapsed = group.classList.toggle('is-collapsed');
      btn.setAttribute('aria-expanded', String(!collapsed));
    });
  });

  /* ---------- Generic switches ---------- */
  $$('.switch[role="switch"]:not([data-no-auto])').forEach((sw) => {
    sw.addEventListener('click', () => {
      if (sw.disabled) return;
      const next = sw.getAttribute('aria-checked') !== 'true';
      sw.setAttribute('aria-checked', String(next));
      const onMsg = sw.dataset.switchOn;
      const offMsg = sw.dataset.switchOff;
      if (onMsg || offMsg) toast(next ? (onMsg || '已开启') : (offMsg || '已关闭'), next ? 'success' : 'info', 2100);
    });
  });

  /* ---------- Password visibility toggle ---------- */
  $$('[data-toggle-password]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const input = document.getElementById(btn.dataset.togglePassword);
      if (!input) return;
      const show = input.type === 'password';
      input.type = show ? 'text' : 'password';
      btn.setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
      btn.innerHTML = show
        ? '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/><path d="M4 4l16 16"/></svg>'
        : '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/></svg>';
    });
  });

  /* ---------- Generic toast triggers & copy ---------- */
  document.addEventListener('click', (e) => {
    const t = e.target.closest('[data-toast]');
    if (t) {
      toast(t.dataset.toast, t.dataset.toastType || 'info');
    }
    const copy = e.target.closest('[data-copy]');
    if (copy) {
      const text = copy.dataset.copy;
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(() => toast('已复制：' + text)).catch(() => toast('已复制：' + text));
      } else {
        toast('已复制：' + text);
      }
    }
  });

  /* ======================================================================
     LOGIN
     ====================================================================== */
  const page = document.body.dataset.page;
  if (page === 'login') {
    const form = $('#login-form');
    const account = $('#login-account');
    const password = $('#login-password');
    const demoNote = $('#login-demo');
    const submitBtn = $('#login-submit');
    const accountField = account ? account.closest('.field') : null;
    const passwordField = password ? password.closest('.field') : null;

    [account, password].forEach((input) => {
      if (!input) return;
      input.addEventListener('input', () => {
        const field = input.closest('.field');
        if (field) field.classList.remove('is-error');
        if (demoNote) demoNote.classList.add('is-hidden');
      });
    });

    if (form) {
      form.addEventListener('submit', (e) => {
        e.preventDefault();
        let ok = true;
        const accVal = account.value.trim();
        if (!accVal) {
          accountField.classList.add('is-error');
          $('#login-account-error').textContent = '请输入手机号、邮箱或账号';
          ok = false;
        }
        if (password.value.length < 6) {
          passwordField.classList.add('is-error');
          $('#login-password-error').textContent = password.value.length === 0 ? '请输入登录密码' : '密码至少 6 位，请重新输入';
          ok = false;
        }
        if (!ok) {
          const firstErr = form.querySelector('.field.is-error input');
          if (firstErr) firstErr.focus();
          return;
        }
        submitBtn.classList.add('is-loading');
        submitBtn.setAttribute('aria-busy', 'true');
        window.setTimeout(() => {
          window.location.href = 'devices.html';
        }, 720);
      });
    }
  }

  /* ======================================================================
     DEVICES
     ====================================================================== */
  if (page === 'devices') {
    const devices = {
      home: {
        key: 'home', name: '家里电脑', online: true,
        spec: 'Windows 11 · 2560 × 1600', img: 'assets/img/wallpaper-home.jpg',
        res: '2560 × 1600', lat: '14 ms', last: '今天 20:42', id: '924 018 573'
      },
      company: {
        key: 'company', name: '公司电脑', online: true,
        spec: 'Windows 11 · 3840 × 2160', img: 'assets/img/wallpaper-company.jpg',
        res: '3840 × 2160', lat: '22 ms', last: '昨天 18:10', id: '318 045 926'
      },
      studio: {
        key: 'studio', name: '工作室主机', online: true,
        spec: 'Windows 11 · 2560 × 1440', img: 'assets/img/wallpaper-studio.jpg',
        res: '2560 × 1440', lat: '9 ms', last: '今天 19:26', id: '507 882 314'
      },
      study: {
        key: 'study', name: '书房电脑', online: false,
        spec: 'Windows 10 · 1920 × 1080', img: 'assets/img/wallpaper-study.jpg',
        res: '1920 × 1080', lat: '—', last: '2 小时前在线', id: '662 091 478'
      }
    };
    let currentKey = 'home';

    const heroCard = $('#hero-card');
    const heroImg = $('#hero-img');
    const heroTitle = $('#hero-title');
    const heroStatus = $('#hero-status');
    const heroSpec = $('#hero-spec');
    const heroNet = $('#hero-net');
    const heroCta = $('#hero-cta');
    const heroOfflineNote = $('#hero-offline-note');
    const heroStrip = $('#hero-strip');
    const heroGrid = $('#device-grid');
    const gridCount = $('#grid-count');
    const sideButtons = $$('.side-item[data-device-id]');
    const filterBtns = $$('[data-filter]');
    const chipVirtual = $('#chip-virtual');
    const chipMonitor = $('#chip-monitor');
    let activeFilter = 'all';
    let ctxMenu = null;

    function gridCardHTML(card, dev) {
      const statusChip = dev.online
        ? '<span class="glass-chip"><span class="dot"></span>在线</span>'
        : '<span class="glass-chip"><span class="dot" style="background:#b6c0ca;box-shadow:none"></span>离线</span>';
      const cta = dev.online
        ? `<a class="device-card__cta" href="remote.html?device=${dev.key}&immersive=1" data-card-cta>进入桌面 ${I.arrow}</a>`
        : `<span class="device-card__cta">离线 · 暂不可用</span>`;
      card.classList.toggle('is-offline', !dev.online);
      card.dataset.online = String(dev.online);
      card.dataset.deviceKey = dev.key;
      card.innerHTML = `
        <img class="device-card__img" src="${dev.img}" alt="${esc(dev.name)} 的桌面壁纸">
        <div class="device-card__body">
          <div class="device-card__top">
            ${statusChip}
            <button class="icon-btn icon-btn--glass icon-btn--sm card-more" type="button" aria-label="${esc(dev.name)} 更多操作" data-card-more>${I.more}</button>
          </div>
          <div>
            <div class="device-card__name">${esc(dev.name)}</div>
            <div class="device-card__sub"><span>${esc(dev.spec)}</span><span class="sep"></span><span>${dev.online ? '直连 ' + dev.lat : dev.last}</span></div>
          </div>
        </div>
        ${cta}`;
      const img = card.querySelector('.device-card__img');
      if (img) img.style.objectPosition = '50% 45%';
    }

    function applyFilter() {
      const cards = $$('.device-card', heroGrid);
      cards.forEach((card) => {
        const show = activeFilter === 'all' || (activeFilter === 'online' && card.dataset.online === 'true') || (activeFilter === 'offline' && card.dataset.online === 'false');
        card.hidden = !show;
      });
      if (gridCount) gridCount.textContent = String(cards.length);
    }

    function resetHeroFeatures() {
      const virtualBtn = heroStrip.querySelector('[data-feature-toggle="virtual"]');
      const monitorBtn = heroStrip.querySelector('[data-feature-toggle="monitor"]');
      if (virtualBtn) { virtualBtn.classList.remove('is-on'); virtualBtn.setAttribute('aria-pressed', 'false'); }
      if (monitorBtn) { monitorBtn.classList.remove('is-on'); monitorBtn.setAttribute('aria-pressed', 'false'); }
      if (chipVirtual) chipVirtual.hidden = true;
      if (chipMonitor) chipMonitor.hidden = true;
    }

    function updateStripForDevice(dev) {
      $$('.strip-btn', heroStrip).forEach((btn) => {
        if (btn.dataset.allowOffline === 'true') return;
        btn.disabled = !dev.online;
        btn.setAttribute('aria-disabled', String(!dev.online));
      });
      resetHeroFeatures();
    }

    function paintHero(dev) {
      heroCard.dataset.deviceKey = dev.key;
      heroImg.src = dev.img;
      heroImg.alt = dev.name + ' 的桌面壁纸';
      heroTitle.textContent = dev.name;
      heroSpec.textContent = dev.spec;
      heroStatus.className = 'status-pill ' + (dev.online ? 'status-pill--online' : 'status-pill--offline');
      heroStatus.innerHTML = '<span class="status-pill__dot"></span>' + (dev.online ? '在线' : '离线');
      heroNet.innerHTML = dev.online
        ? '<span class="dot"></span>P2P 直连 · ' + dev.lat
        : '<span class="dot" style="background:#b6c0ca;box-shadow:none"></span>' + dev.last;
      heroOfflineNote.querySelector('[data-offline-text]').textContent = '设备离线 · ' + dev.last;
      heroCta.href = 'remote.html?device=' + dev.key + '&immersive=1';
      heroCard.classList.toggle('is-offline', !dev.online);
      updateStripForDevice(dev);
      applyFilter();
    }

    function setSidebarActive(key) {
      sideButtons.forEach((btn) => btn.classList.toggle('is-active', btn.dataset.deviceId === key));
    }

    function selectDevice(key) {
      if (!devices[key] || key === currentKey) return;
      const oldDev = devices[currentKey];
      const newDev = devices[key];
      const gridCard = heroGrid.querySelector('.device-card[data-device-key="' + key + '"]');
      const sideBtn = sideButtons.find((b) => b.dataset.deviceId === key);
      // If selecting from a sidebar item that is not in grid (should not happen), find current card
      if (gridCard) {
        gridCard.style.transition = 'opacity .16s ease';
        gridCard.style.opacity = '.55';
      }
      heroCard.classList.add('is-switching');
      window.setTimeout(() => {
        if (gridCard) {
          gridCard.style.opacity = '';
          gridCard.style.transition = '';
          gridCard.dataset.deviceKey = oldDev.key;
          gridCard.classList.toggle('is-offline', !oldDev.online);
          gridCard.dataset.online = String(oldDev.online);
          gridCard.outerHTML = '';
          const tmp = document.createElement('div');
          tmp.innerHTML = '<article class="device-card"></article>';
          const fresh = tmp.firstElementChild;
          gridCardHTML(fresh, oldDev);
          heroGrid.appendChild(fresh);
          // preserve original order: move new card to start (index 0) for consistency
          heroGrid.insertBefore(fresh, heroGrid.firstElementChild);
        }
        currentKey = key;
        paintHero(newDev);
        setSidebarActive(key);
        heroCard.classList.remove('is-switching');
        if (sideBtn) {
          sideBtn.scrollIntoView({ block: 'nearest' });
        }
      }, 110);
    }

    // Sidebar device buttons
    sideButtons.forEach((btn) => {
      btn.addEventListener('click', () => {
        const key = btn.dataset.deviceId;
        if (key === 'all') {
          setSidebarActive('all');
          activeFilter = 'all';
          filterBtns.forEach((b) => b.classList.toggle('is-active', b.dataset.filter === 'all'));
          applyFilter();
          const sec = $('#devices-section');
          if (sec) sec.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
          toast('已显示全部 4 台设备', 'info', 1800);
          return;
        }
        selectDevice(key);
      });
    });

    // Keyboard selection for device cards
    heroGrid.addEventListener('keydown', (e) => {
      if (e.key !== 'Enter' && e.key !== ' ') return;
      const card = e.target.closest('.device-card');
      if (!card || e.target.closest('button, a')) return;
      e.preventDefault();
      selectDevice(card.dataset.deviceKey);
    });

    // Grid interactions
    heroGrid.addEventListener('click', (e) => {
      const moreBtn = e.target.closest('[data-card-more]');
      if (moreBtn) {
        e.stopPropagation();
        const card = moreBtn.closest('.device-card');
        openCardMenu(card, moreBtn);
        return;
      }
      if (e.target.closest('[data-card-cta]')) {
        e.stopPropagation();
        return;
      }
      const cta = e.target.closest('.device-card__cta');
      if (cta) {
        e.stopPropagation();
        const card = cta.closest('.device-card');
        const dev = devices[card.dataset.deviceKey];
        if (dev && !dev.online) toast('设备离线，无法发起远控', 'warn', 2000);
        return;
      }
      const card = e.target.closest('.device-card');
      if (card) selectDevice(card.dataset.deviceKey);
    });

    function closeCardMenu() {
      if (ctxMenu) { ctxMenu.remove(); ctxMenu = null; }
      document.removeEventListener('click', onDocClickForMenu, true);
      window.removeEventListener('resize', closeCardMenu);
      window.removeEventListener('scroll', closeCardMenu, true);
    }
    function onDocClickForMenu(e) {
      if (ctxMenu && !ctxMenu.contains(e.target)) closeCardMenu();
    }
    function openCardMenu(card, anchor) {
      closeCardMenu();
      const dev = devices[card.dataset.deviceKey];
      if (!dev) return;
      ctxMenu = document.createElement('div');
      ctxMenu.className = 'ctx-menu';
      ctxMenu.setAttribute('role', 'menu');
      const items = dev.online ? [
        { icon: I.monitor, label: '远程控制', action: () => { window.location.href = 'remote.html?device=' + dev.key + '&immersive=1'; } },
        { icon: I.eye, label: '远程观看', action: () => { window.location.href = 'remote.html?device=' + dev.key + '&mode=view&immersive=1'; } },
        { icon: I.terminal, label: '远程命令行', action: () => { selectDevice(dev.key); window.setTimeout(openTerminal, 200); } },
        { icon: I.edit, label: '重命名设备', action: () => toast('重命名设备：输入新名称后同步到账号', 'info') },
        { sep: true },
        { icon: I.trash, label: '移除设备', danger: true, action: () => toast('已从「我的设备」移除 ' + dev.name + '（演示）', 'info') }
      ] : [
        { icon: I.wake, label: '远程唤醒', meta: '需 WOL', action: () => toast('已发送 Wake-on-LAN 唤醒包（演示）', 'info') },
        { icon: I.info2, label: '设备详情', action: () => toast(dev.name + ' · ' + dev.id + ' · ' + dev.spec, 'info') },
        { icon: I.edit, label: '重命名设备', action: () => toast('重命名设备：输入新名称后同步到账号', 'info') },
        { sep: true },
        { icon: I.trash, label: '移除设备', danger: true, action: () => toast('已从「我的设备」移除 ' + dev.name + '（演示）', 'info') }
      ];
      items.forEach((it) => {
        if (it.sep) {
          const sep = document.createElement('div');
          sep.className = 'menu-sep';
          ctxMenu.appendChild(sep);
          return;
        }
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'menu-item' + (it.danger ? ' menu-item--danger' : '');
        b.setAttribute('role', 'menuitem');
        b.innerHTML = it.icon + '<span>' + esc(it.label) + '</span>' + (it.meta ? '<span class="menu-item__meta">' + esc(it.meta) + '</span>' : '');
        b.addEventListener('click', (ev) => { ev.stopPropagation(); closeCardMenu(); it.action(); });
        ctxMenu.appendChild(b);
      });
      document.body.appendChild(ctxMenu);
      const r = anchor.getBoundingClientRect();
      const mw = ctxMenu.offsetWidth;
      const mh = ctxMenu.offsetHeight;
      let left = r.right - mw;
      let top = r.bottom + 6;
      if (left < 12) left = 12;
      if (left + mw > window.innerWidth - 12) left = window.innerWidth - mw - 12;
      if (top + mh > window.innerHeight - 12) top = r.top - mh - 6;
      ctxMenu.style.left = left + 'px';
      ctxMenu.style.top = top + 'px';
      window.setTimeout(() => {
        document.addEventListener('click', onDocClickForMenu, true);
        window.addEventListener('resize', closeCardMenu);
        window.addEventListener('scroll', closeCardMenu, true);
      }, 0);
    }

    // Filters
    filterBtns.forEach((btn) => {
      btn.addEventListener('click', () => {
        activeFilter = btn.dataset.filter;
        filterBtns.forEach((b) => b.classList.toggle('is-active', b === btn));
        applyFilter();
      });
    });

    // Hero strip: view / terminal / files / toggles
    heroStrip.addEventListener('click', (e) => {
      const btn = e.target.closest('.strip-btn');
      if (!btn || btn.disabled) return;
      const dev = devices[currentKey];
      const action = btn.dataset.action;
      if (action === 'control') {
        window.location.href = 'remote.html?device=' + dev.key + '&immersive=1';
        return;
      }
      if (action === 'view') {
        window.location.href = 'remote.html?device=' + dev.key + '&mode=view&immersive=1';
        return;
      }
      if (action === 'terminal') { openTerminal(); return; }
      if (action === 'files') { openFiles(); return; }
      if (action === 'toggle') {
        const kind = btn.dataset.feature;
        const next = btn.getAttribute('aria-pressed') !== 'true';
        btn.setAttribute('aria-pressed', String(next));
        btn.classList.toggle('is-on', next);
        if (kind === 'virtual') {
          if (chipVirtual) chipVirtual.hidden = !next;
          const icon = btn.querySelector('svg');
          toast(next ? '已创建虚拟屏 1 · 可在控制中心切换显示屏' : '已关闭虚拟屏', next ? 'success' : 'info', 2400);
        }
        if (kind === 'monitor') {
          if (chipMonitor) chipMonitor.hidden = !next;
          toast(next ? '已关闭被控端物理屏幕，远控画面与虚拟屏保持不变' : '已恢复被控端屏幕显示', next ? 'success' : 'info', 2800);
        }
      }
    });

    // Hero CTA: show a short connecting feedback before navigation
    heroCta.addEventListener('click', (e) => {
      const dev = devices[currentKey];
      if (!dev.online) { e.preventDefault(); return; }
      e.preventDefault();
      if (heroCard.classList.contains('is-connecting')) return;
      heroCard.classList.add('is-connecting');
      const label = heroCta.innerHTML;
      heroCta.innerHTML = '<span class="cta-spinner"></span><span>正在建立 P2P 直连…</span>';
      window.setTimeout(() => {
        window.location.href = 'remote.html?device=' + dev.key + '&immersive=1';
      }, 680);
      window.setTimeout(() => {
        if (heroCard.isConnected) return;
        heroCta.innerHTML = label;
        heroCard.classList.remove('is-connecting');
      }, 5000);
    });

    // ---- Assist modal ----
    const assistOverlay = $('#assist-modal');
    const assistForm = $('#assist-form');
    const assistCode = $('#assist-code');
    const assistPass = $('#assist-password');
    const assistModeBtns = $$('[data-assist-mode]');
    let assistMode = 'control';

    if (assistCode) {
      assistCode.addEventListener('input', () => {
        const digits = assistCode.value.replace(/\D/g, '').slice(0, 9);
        assistCode.value = digits.replace(/(\d{3})(?=\d)/g, '$1 ').trim();
        assistCode.closest('.field').classList.remove('is-error');
        assistCode.closest('.field').classList.toggle('is-valid', digits.length === 9);
        assistForm.querySelector('[data-assist-submit]').disabled = !(digits.length === 9 && assistPass.value.trim().length >= 6);
      });
      assistPass.addEventListener('input', () => {
        assistPass.closest('.field').classList.remove('is-error');
        const digits = assistCode.value.replace(/\D/g, '');
        assistForm.querySelector('[data-assist-submit]').disabled = !(digits.length === 9 && assistPass.value.trim().length >= 6);
      });
    }
    assistModeBtns.forEach((btn) => {
      btn.addEventListener('click', () => {
        assistMode = btn.dataset.assistMode;
        assistModeBtns.forEach((b) => b.classList.toggle('is-active', b === btn));
      });
    });
    const assistDemo = $('#assist-demo');
    if (assistDemo) {
      assistDemo.addEventListener('click', () => {
        assistCode.value = '924 018 573';
        assistPass.value = '482917';
        assistCode.dispatchEvent(new Event('input'));
        assistPass.dispatchEvent(new Event('input'));
        toast('已填入演示设备码与临时密码', 'info', 1800);
      });
    }
    if (assistForm) {
      assistForm.addEventListener('submit', (e) => {
        e.preventDefault();
        const digits = assistCode.value.replace(/\D/g, '');
        let ok = true;
        if (digits.length !== 9) {
          assistCode.closest('.field').classList.add('is-error');
          $('#assist-code-error').textContent = '请输入完整的 9 位设备码';
          ok = false;
        }
        if (assistPass.value.trim().length < 6) {
          assistPass.closest('.field').classList.add('is-error');
          $('#assist-password-error').textContent = '请输入 6 位临时密码';
          ok = false;
        }
        if (!ok) return;
        const submit = assistForm.querySelector('[data-assist-submit]');
        submit.classList.add('is-loading');
        submit.setAttribute('aria-busy', 'true');
        window.setTimeout(() => {
          window.location.href = 'remote.html?assist=1&mode=' + assistMode + '&immersive=1';
        }, 760);
      });
    }
    if (new URLSearchParams(location.search).get('assist') === '1' && assistOverlay) {
      openOverlay(assistOverlay);
    }

    // ---- Terminal modal ----
    const terminalOverlay = $('#terminal-modal');
    const termBody = $('#term-body');
    const termInput = $('#term-input');
    const termPrompt = $('#term-prompt');
    const termTabs = $$('.term-tab');
    let termShell = 'ps';
    function termScroll() { if (termBody) termBody.scrollTop = termBody.scrollHeight; }
    function termPrint(html) {
      if (!termBody) return;
      const div = document.createElement('div');
      div.className = 'term-line';
      div.innerHTML = html;
      termBody.appendChild(div);
      termScroll();
    }
    function promptText() {
      return termShell === 'ps' ? 'PS C:\\Users\\lin>' : 'C:\\Users\\lin>';
    }
    function runTermCommand(cmd) {
      const c = cmd.trim();
      if (!c) return;
      termPrint('<span class="term-prompt">' + esc(promptText()) + '</span> <span class="term-cmd">' + esc(c) + '</span>');
      const lower = c.toLowerCase();
      if (lower === 'cls' || lower === 'clear') {
        termBody.innerHTML = '';
        return;
      }
      if (lower.includes('ipconfig')) {
        termPrint('<span class="term-muted">Windows IP 配置（被控端 · 演示数据）</span>');
        termPrint('以太网适配器 以太网:');
        termPrint('   IPv4 地址 . . . . . . . . . . . . : 192.168.31.86');
        termPrint('   子网掩码  . . . . . . . . . . . . : 255.255.255.0');
        termPrint('   默认网关. . . . . . . . . . . . . : 192.168.31.1');
      } else if (lower.includes('nvidia-smi') || lower.includes('gpu')) {
        termPrint('<span class="term-muted">NVIDIA GeForce RTX 4070 SUPER · 驱动 566.36</span>');
        termPrint('GPU  温度 46°C   利用率 12%   显存 1280MiB / 12282MiB');
        termPrint('<span class="term-muted">NVENC AV1 / H.264 可用 · 硬编优先</span>');
      } else if (lower.includes('systeminfo') || lower.includes('ver')) {
        termPrint('主机名:        HOME-PC');
        termPrint('OS 名称:       Microsoft Windows 11 专业版 24H2');
        termPrint('分辨率:        2560 x 1600 @ 60Hz');
        termPrint('P2PRemote:     0.2.0 · ARQ 信道已连接 (14ms)');
      } else if (lower === 'dir' || lower === 'ls') {
        termPrint('    目录: C:\\Users\\lin');
        termPrint('<span class="term-muted">d----  2026/12/25  20:42</span>  Desktop');
        termPrint('<span class="term-muted">d----  2026/12/25  19:08</span>  Documents');
        termPrint('<span class="term-muted">-a---  2026/12/24  23:16</span>  weekly-report.md');
      } else if (lower === 'whoami') {
        termPrint('home-pc\\lin');
      } else {
        termPrint('<span class="term-muted">已通过 ARQ 信道转发到被控端 · 演示环境不执行真实命令</span>');
      }
      termPrint('&nbsp;');
    }
    function openTerminal() {
      if (!terminalOverlay) return;
      const dev = devices[currentKey];
      const title = $('#term-device');
      if (title) title.textContent = dev.name;
      if (termInput) termInput.value = '';
      openOverlay(terminalOverlay);
      termScroll();
      window.setTimeout(() => { if (termInput) termInput.focus(); }, 120);
    }
    if (termInput) {
      termInput.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
          e.preventDefault();
          const val = termInput.value;
          if (val.trim()) runTermCommand(val);
          termInput.value = '';
        }
      });
      $$('[data-term-cmd]').forEach((b) => {
        b.addEventListener('click', () => {
          termInput.value = b.dataset.termCmd;
          termInput.focus();
        });
      });
      termTabs.forEach((tab) => {
        tab.addEventListener('click', () => {
          termShell = tab.dataset.termShell;
          termTabs.forEach((t) => {
            t.classList.toggle('is-active', t === tab);
            t.setAttribute('aria-selected', String(t === tab));
          });
          if (termPrompt) termPrompt.textContent = promptText();
          termPrint('<span class="term-muted">已切换终端：' + (termShell === 'ps' ? 'Windows PowerShell' : '命令提示符') + '</span>');
        });
      });
    }
    $$('#terminal-modal [data-close-modal]').forEach((b) => b.addEventListener('click', () => closeOverlay(terminalOverlay)));

    // ---- File transfer drawer ----
    const filesOverlay = $('#files-drawer-overlay');
    const fileList = $('#file-list');
    const uploadZone = $('#upload-zone');
    let demoFileCount = 0;
    function openFiles() {
      if (!filesOverlay) return;
      const dev = devices[currentKey];
      const title = $('#files-device');
      if (title) title.textContent = dev.name;
      openOverlay(filesOverlay);
    }
    function addDemoFile() {
      if (!fileList) return;
      demoFileCount += 1;
      const names = ['项目排期_12月.xlsx', '设计稿_终版.fig', '会议纪要.md', '录屏素材_02.mp4'];
      const name = names[(demoFileCount - 1) % names.length];
      const row = document.createElement('div');
      row.className = 'file-item';
      row.innerHTML = `
        <div class="file-icon file-icon--img">${demoFileCount}</div>
        <div class="file-meta">
          <div class="file-name">${name}</div>
          <div class="file-sub"><span>正在上传到被控端</span><span>·</span><span class="tnum">0%</span></div>
          <div class="progress"><div class="progress__bar" style="width:0%"></div></div>
        </div>
        <div class="file-state">上传中</div>`;
      fileList.prepend(row);
      const bar = row.querySelector('.progress__bar');
      const pct = row.querySelector('.file-sub .tnum');
      const state = row.querySelector('.file-state');
      let p = 0;
      const timer = window.setInterval(() => {
        p = Math.min(100, p + Math.round(8 + Math.random() * 16));
        bar.style.width = p + '%';
        pct.textContent = p + '%';
        if (p >= 100) {
          window.clearInterval(timer);
          row.querySelector('.file-sub').innerHTML = '<span>上传完成</span><span>·</span><span>2.8 MB</span>';
          state.className = 'file-state file-state--done';
          state.innerHTML = I.check + '完成';
          toast('文件已上传到 ' + devices[currentKey].name, 'success', 2200);
        }
      }, 260);
      toast('开始上传：' + name, 'info', 1800);
    }
    if (uploadZone) {
      uploadZone.addEventListener('click', addDemoFile);
      uploadZone.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); addDemoFile(); } });
    }
    const fileAddBtn = $('#file-add-btn');
    if (fileAddBtn) fileAddBtn.addEventListener('click', addDemoFile);
    $$('#files-drawer-overlay [data-close-modal]').forEach((b) => b.addEventListener('click', () => closeOverlay(filesOverlay)));

    // Initial sync of strip states and sidebar (keep DOM state as authored)
    updateStripForDevice(devices[currentKey]);
    setSidebarActive('home');
  }

  /* ======================================================================
     SETTINGS
     ====================================================================== */
  if (page === 'settings') {
    const tabs = $$('[role="tab"]');
    const panels = $$('[data-tab-panel]');
    function activateTab(name) {
      tabs.forEach((t) => {
        const on = t.dataset.tab === name;
        t.classList.toggle('is-active', on);
        t.setAttribute('aria-selected', String(on));
        t.tabIndex = on ? 0 : -1;
      });
      panels.forEach((p) => { p.hidden = p.dataset.tabPanel !== name; });
    }
    tabs.forEach((tab) => {
      tab.addEventListener('click', () => {
        activateTab(tab.dataset.tab);
        if (history.replaceState) history.replaceState(null, '', tab.dataset.tab === 'display' ? '#display' : '#' + tab.dataset.tab);
      });
      tab.addEventListener('keydown', (e) => {
        const idx = tabs.indexOf(tab);
        if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
          e.preventDefault();
          const next = tabs[(idx + (e.key === 'ArrowRight' ? 1 : -1) + tabs.length) % tabs.length];
          next.focus();
          next.click();
        }
      });
    });
    const initialTab = location.hash.replace('#', '');
    if (['display', 'security', 'shortcuts', 'about'].includes(initialTab)) activateTab(initialTab);

    // ---- Display settings state ----
    const DEFAULTS = { res: 'auto', scale: 'fit', fps: '60', quality: 'high' };
    const state = Object.assign({}, DEFAULTS);

    const resMeta = {
      auto: { label: '2560 × 1600', meta: '2560 × 1600 · 自适应', short: '2560×1600', aspect: '16 / 10', is4k: false },
      '1080': { label: '1920 × 1080', meta: '1920 × 1080', short: '1920×1080', aspect: '16 / 9', is4k: false },
      '1600': { label: '2560 × 1600', meta: '2560 × 1600', short: '2560×1600', aspect: '16 / 10', is4k: false },
      '2160': { label: '3840 × 2160', meta: '3840 × 2160 · 4K', short: '3840×2160', aspect: '16 / 9', is4k: true }
    };
    const scaleMeta = {
      fit: { name: '适应窗口', tag: '适应', factor: 1.02 },
      '100': { name: '100%', tag: '100%', factor: 1.08 },
      '125': { name: '125%', tag: '125%', factor: 1.24 },
      '150': { name: '150%', tag: '150%', factor: 1.40 },
      '200': { name: '200%', tag: '200%', factor: 1.66 }
    };
    const qualityMeta = {
      auto: { name: '自动', detail: '自动 · 自适应码率', bitrate: '约 10–14 Mbps' },
      flow: { name: '流畅', detail: '流畅 · H.264 低码率', bitrate: '约 4.8 Mbps' },
      high: { name: '高清', detail: '高清 · H.264 高码率', bitrate: '约 12.4 Mbps' },
      true: { name: '真彩', detail: '真彩 · 4:4:4 采样', bitrate: '约 18.6 Mbps' }
    };
    const pvRemote = $('#pv-remote');
    const pvChipRes = $('#pv-chip-res');
    const pvScaleTag = $('#pv-scale-tag');
    const setText = (id, text) => { const el = document.getElementById(id); if (el) el.textContent = text; };

    function renderPreview() {
      const r = resMeta[state.res];
      const s = scaleMeta[state.scale];
      const q = qualityMeta[state.quality];
      if (pvRemote) {
        pvRemote.style.setProperty('--pv-aspect', r.aspect);
        pvRemote.style.setProperty('--pv-scale', String(s.factor));
        pvRemote.dataset.quality = q.name;
      }
      setText('pv-chip-res', r.short);
      setText('pv-scale-tag', s.tag);
      setText('pv-resolution', r.meta);
      setText('pv-scale', s.name);
      setText('pv-fps', state.fps + ' fps');
      setText('pv-quality', q.detail);
      setText('pv-bitrate', q.bitrate);
      setText('pv-codec', state.res === '2160' ? '硬编优先 · HEVC / H.264' : '硬编优先 · Media Foundation');

      // 4K limits 120fps
      const fps120 = $('.choice[data-choice-group="fps"][data-value="120"]');
      const warn = $('#fps-4k-warn');
      if (fps120) {
        fps120.disabled = r.is4k;
        fps120.title = r.is4k ? '4K 分辨率下最高 60 fps' : '';
        if (r.is4k && state.fps === '120') {
          state.fps = '60';
          $$('.choice[data-choice-group="fps"]').forEach((b) => b.classList.toggle('is-active', b.dataset.value === '60'));
          setText('pv-fps', '60 fps');
          toast('4K 下最高支持 60 fps，已自动切换为 60 fps', 'warn', 2600);
        }
      }
      if (warn) warn.hidden = !r.is4k;
    }

    $$('.res-tile').forEach((tile) => {
      tile.addEventListener('click', () => {
        state.res = tile.dataset.res;
        $$('.res-tile').forEach((t) => {
          const on = t === tile;
          t.classList.toggle('is-active', on);
          t.setAttribute('aria-checked', String(on));
        });
        renderPreview();
      });
    });
    $$('.choice[data-choice-group]').forEach((btn) => {
      btn.addEventListener('click', () => {
        if (btn.disabled) return;
        const group = btn.dataset.choiceGroup;
        state[group] = btn.dataset.value;
        $$('.choice[data-choice-group="' + group + '"]').forEach((b) => b.classList.toggle('is-active', b === btn));
        renderPreview();
      });
    });
    $$('.seg__btn[data-scale]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.scale = btn.dataset.scale;
        $$('.seg__btn[data-scale]').forEach((b) => b.classList.toggle('is-active', b === btn));
        renderPreview();
      });
    });

    const applyBtn = $('#apply-display');
    if (applyBtn) {
      applyBtn.addEventListener('click', () => {
        if (applyBtn.classList.contains('is-loading')) return;
        applyBtn.classList.add('is-loading');
        window.setTimeout(() => {
          applyBtn.classList.remove('is-loading');
          const r = resMeta[state.res];
          toast('显示设置已应用：' + r.label + ' · ' + scaleMeta[state.scale].name + ' · ' + state.fps + ' fps', 'success', 3000);
        }, 780);
      });
    }
    const resetBtn = $('#reset-display');
    if (resetBtn) {
      resetBtn.addEventListener('click', () => {
        Object.assign(state, DEFAULTS);
        $$('.res-tile').forEach((t) => {
          const on = t.dataset.res === state.res;
          t.classList.toggle('is-active', on);
          t.setAttribute('aria-checked', String(on));
        });
        $$('.choice[data-choice-group]').forEach((b) => {
          b.classList.toggle('is-active', b.dataset.value === state[b.dataset.choiceGroup]);
        });
        $$('.seg__btn[data-scale]').forEach((b) => {
          b.classList.toggle('is-active', b.dataset.scale === state.scale);
        });
        renderPreview();
        toast('已恢复推荐设置', 'info', 2000);
      });
    }
    // seed active states from DOM defaults
    renderPreview();

    // ---- Temp password regenerate ----
    const passText = $('#temp-password-text');
    const passRefresh = $('#refresh-temp-password');
    if (passRefresh && passText) {
      passRefresh.addEventListener('click', () => {
        const n = String(Math.floor(100000 + Math.random() * 900000));
        passText.textContent = n.slice(0, 3) + ' ' + n.slice(3);
        passRefresh.style.transform = 'rotate(180deg)';
        window.setTimeout(() => { passRefresh.style.transform = ''; }, 260);
        toast('已生成新的临时密码，旧密码立即失效', 'success', 2400);
      });
    }

    // ---- Shortcut edit placeholders ----
    $$('.sc-edit').forEach((btn) => {
      btn.addEventListener('click', () => {
        toast('快捷键录制：按下新的组合键并保存（原型占位）', 'info', 2400);
      });
    });

    // ---- Check updates ----
    const updateBtn = $('#check-update');
    if (updateBtn) {
      updateBtn.addEventListener('click', () => {
        if (updateBtn.classList.contains('is-loading')) return;
        updateBtn.classList.add('is-loading');
        window.setTimeout(() => {
          updateBtn.classList.remove('is-loading');
          toast('当前已是最新版本：0.2.0 (M2c)', 'success', 2600);
        }, 900);
      });
    }
  }

  /* ======================================================================
     REMOTE WINDOW
     ====================================================================== */
  if (page === 'remote') {
    const params = new URLSearchParams(location.search);
    const mode = params.get('mode') === 'view' ? 'view' : 'control';
    const assist = params.get('assist') === '1';
    const immersive = params.get('immersive') === '1';
    const rw = $('#remote-window');
    const trigger = $('#cc-trigger');
    const panel = $('#cc-panel');
    const topbar = $('#remote-topbar');
    const pinBtn = $('#rt-pin');
    const reveal = $('#remote-reveal');
    const netPill = $('#remote-net');
    let uiPinned = !immersive;
    let panelOpen = !immersive;
    let currentSub = null;
    let hideTimer = null;

    // Mode / device copy
    if (assist) {
      const n = $('#rt-name');
      if (n) n.textContent = '远程协助 · 924 018 573';
    }
    if (mode === 'view') {
      rw.classList.add('is-view');
      const pill = $('#mode-pill');
      if (pill) {
        pill.classList.add('mode-pill--view');
        pill.innerHTML = '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/></svg><span>仅观看</span><span class="mode-pill__sep"></span><span>只读模式</span>';
      }
      const disc = $('#disconnect-text');
      if (disc) disc.textContent = '结束观看';
      const exit = $('#exit-label');
      if (exit) exit.textContent = '结束观看';
    }

    // ---- Topbar visibility / auto-hide ----
    function showUI() {
      rw.classList.add('ui-visible');
      clearHideTimer();
      if (!uiPinned) scheduleHide(2200);
    }
    function clearHideTimer() {
      if (hideTimer) { window.clearTimeout(hideTimer); hideTimer = null; }
    }
    function scheduleHide(delay) {
      clearHideTimer();
      if (uiPinned || panelOpen) return;
      hideTimer = window.setTimeout(() => {
        if (uiPinned || panelOpen) return;
        if (rw.matches(':hover') && lastPointerY <= 26) return;
        rw.classList.remove('ui-visible');
      }, delay);
    }
    let lastPointerY = 999;
    rw.addEventListener('mousemove', (e) => {
      lastPointerY = e.clientY;
      const rect = rw.getBoundingClientRect();
      const y = e.clientY - rect.top;
      if (y <= 28) {
        showUI();
      } else if (!rw.classList.contains('ui-visible')) {
        // ignore movement in body when hidden
      } else if (uiPinned || panelOpen) {
        showUI();
      } else {
        scheduleHide(1600);
      }
    });
    rw.addEventListener('mouseleave', () => {
      if (uiPinned || panelOpen) return;
      scheduleHide(500);
    });
    if (reveal) {
      reveal.addEventListener('mouseenter', showUI);
      reveal.addEventListener('click', showUI);
    }
    // On load
    rw.classList.add('ui-visible');
    if (!uiPinned) scheduleHide(2200);

    // ---- Pin ----
    if (pinBtn) {
      const syncPin = () => {
        pinBtn.classList.toggle('is-on', uiPinned);
        pinBtn.setAttribute('aria-pressed', String(uiPinned));
        pinBtn.title = uiPinned ? '取消固定工具栏' : '固定工具栏';
      };
      syncPin();
      pinBtn.addEventListener('click', () => {
        uiPinned = !uiPinned;
        syncPin();
        showUI();
        toast(uiPinned ? '工具栏已固定，将始终显示' : '工具栏已取消固定，移出顶部后自动隐藏', 'info', 2000);
      });
    }

    // ---- Panel & submenus ----
    function closeAllSubs() {
      $$('.cc-sub', panel).forEach((s) => s.classList.remove('is-open'));
      $$('.cc-item[data-sub-target]', panel).forEach((it) => it.classList.remove('is-open'));
      currentSub = null;
    }
    function openSub(name, item) {
      $$('.cc-sub', panel).forEach((s) => s.classList.toggle('is-open', s.dataset.sub === name));
      $$('.cc-item[data-sub-target]', panel).forEach((it) => it.classList.toggle('is-open', it === item));
      currentSub = name;
      const sub = panel.querySelector('.cc-sub[data-sub="' + name + '"]');
      if (sub && item) {
        const top = Math.max(6, item.offsetTop - 6);
        sub.style.setProperty('--sub-top', top + 'px');
      }
    }
    function openPanel(subName) {
      panelOpen = true;
      panel.classList.remove('is-closed');
      panel.classList.add('is-open');
      panel.setAttribute('aria-hidden', 'false');
      if (trigger) {
        trigger.classList.add('is-active');
        trigger.setAttribute('aria-expanded', 'true');
      }
      const name = subName || 'quality';
      const item = panel.querySelector('.cc-item[data-sub-target="' + name + '"]');
      if (item && !currentSub) openSub(name, item);
      showUI();
    }
    function closePanel() {
      panelOpen = false;
      panel.classList.remove('is-open');
      panel.classList.add('is-closed');
      panel.setAttribute('aria-hidden', 'true');
      closeAllSubs();
      if (trigger) {
        trigger.classList.remove('is-active');
        trigger.setAttribute('aria-expanded', 'false');
      }
      if (!uiPinned) scheduleHide(1300);
    }
    if (trigger) {
      trigger.addEventListener('click', (e) => {
        e.stopPropagation();
        if (panelOpen) closePanel(); else openPanel();
      });
    }
    $$('.cc-item[data-sub-target]', panel).forEach((item) => {
      const target = item.dataset.subTarget;
      item.addEventListener('click', (e) => {
        e.stopPropagation();
        if (currentSub === target) {
          closeAllSubs();
        } else {
          openSub(target, item);
        }
        showUI();
      });
      item.addEventListener('mouseenter', () => {
        if (!panelOpen) return;
        window.clearTimeout(item._hoverT);
        item._hoverT = window.setTimeout(() => {
          if (panelOpen && currentSub !== target) openSub(target, item);
        }, 70);
      });
    });
    panel.addEventListener('click', (e) => {
      e.stopPropagation();
      showUI();
    });
    document.addEventListener('click', (e) => {
      if (!panelOpen) return;
      if (e.target.closest('#cc-panel') || e.target.closest('#cc-trigger')) return;
      closePanel();
    });
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && panelOpen) { closePanel(); }
    });

    // ---- Quality controls (shared with settings semantics) ----
    const state = { res: 'auto', scale: 'fit', fps: '60', quality: 'high', mouse: 'remote' };
    const resMeta = {
      auto: { short: '2560×1600', full: '自适应 · 2560×1600', toast: '分辨率已切换为自适应（2560 × 1600）', is4k: false },
      '1080': { short: '1920×1080', full: '1920 × 1080', toast: '分辨率已切换为 1920 × 1080', is4k: false },
      '1600': { short: '2560×1600', full: '2560 × 1600', toast: '分辨率已切换为 2560 × 1600', is4k: false },
      '2160': { short: '3840×2160', full: '3840 × 2160 · 4K', toast: '分辨率已切换为 3840 × 2160 (4K)', is4k: true }
    };
    const scaleMeta = { fit: '适应窗口', '100': '100%', '125': '125%', '150': '150%', '200': '200%' };
    const qualityMeta = { auto: ['自动', '自动 · 自适应码率'], flow: ['流畅', '流畅 · 低码率'], high: ['高清', '高清 · 高码率'], 'true': ['真彩', '真彩 · 4:4:4'] };
    function syncQualityUI() {
      const r = resMeta[state.res];
      const set = (id, text) => { const el = document.getElementById(id); if (el) el.textContent = text; };
      set('cc-res-value', r.full);
      set('cc-scale-value', scaleMeta[state.scale]);
      set('cc-fps-value', state.fps + ' fps');
      set('cc-quality-value', qualityMeta[state.quality][1]);
      set('rt-res', state.fps + 'fps');
      set('rt-net-fps', state.fps + 'fps');
      // 4K limit
      const f120 = panel.querySelector('.cc-opt[data-cc-group="fps"][data-value="120"]');
      const warn = $('#cc-fps-warn');
      if (f120) {
        f120.disabled = r.is4k;
        if (r.is4k && state.fps === '120') {
          state.fps = '60';
          panel.querySelectorAll('.cc-opt[data-cc-group="fps"]').forEach((b) => b.classList.toggle('is-active', b.dataset.value === '60'));
          set('cc-fps-value', '60 fps');
          set('rt-res', '60fps');
          set('rt-net-fps', '60fps');
          toast('4K 下最高支持 60 fps，已自动切换为 60 fps', 'warn', 2500);
        }
      }
      if (warn) warn.hidden = !r.is4k;
    }
    $$('.cc-opt[data-cc-group]', panel).forEach((btn) => {
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        if (btn.disabled) return;
        if (mode === 'view' && btn.dataset.ccGroup !== 'scale') {
          toast('仅观看模式下不可修改画质参数', 'warn', 2000);
          return;
        }
        const group = btn.dataset.ccGroup;
        state[group] = btn.dataset.value;
        $$('.cc-opt[data-cc-group="' + group + '"]', panel).forEach((b) => b.classList.toggle('is-active', b === btn));
        syncQualityUI();
        if (group === 'res') toast(resMeta[state.res].toast, 'success', 2000);
        if (group === 'scale') toast('画面缩放已切换为「' + scaleMeta[state.scale] + '」', 'success', 1900);
        if (group === 'fps') toast('帧率上限已设为 ' + state.fps + ' fps', 'success', 1900);
        if (group === 'quality') toast('画质模式已切换为「' + qualityMeta[state.quality][0] + '」', 'success', 1900);
        if (group === 'mouse') {
          const names = { local: '本地指针', remote: '远程指针', touch: '触控模式' };
          set('cc-mouse-value', names[state.mouse] || '远程指针');
          toast('鼠标模式已切换为「' + (names[state.mouse] || '远程指针') + '」', 'success', 1900);
        }
      });
    });
    syncQualityUI();

    // ---- Display submenu screens & toggles ----
    $$('.cc-screen', panel).forEach((btn) => {
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        $$('.cc-screen', panel).forEach((b) => b.classList.toggle('is-active', b === btn));
        const label = btn.dataset.screenLabel || '显示屏 1';
        toast('已切换到 ' + label, 'success', 1800);
      });
    });
    const virtualSwitch = $('#cc-virtual-switch');
    if (virtualSwitch) {
      virtualSwitch.addEventListener('click', (e) => {
        e.stopPropagation();
        const next = virtualSwitch.getAttribute('aria-checked') !== 'true';
        virtualSwitch.setAttribute('aria-checked', String(next));
        const screen2 = panel.querySelector('.cc-screen[data-screen="2"]');
        if (screen2) screen2.hidden = !next;
        toast(next ? '已创建虚拟屏 1 · 与物理屏幕内容独立' : '已关闭虚拟屏 1', next ? 'success' : 'info', 2300);
      });
    }
    const monitorToggle = $('#cc-monitor-switch');
    function setMonitorOff(next, silent) {
      if (monitorToggle) monitorToggle.setAttribute('aria-checked', String(next));
      const badge = $('#net-monitor-off');
      if (badge) badge.hidden = !next;
      if (!silent) toast(next ? '已关闭被控端物理屏幕，远控画面与虚拟屏保持不变' : '已恢复被控端屏幕显示', next ? 'success' : 'info', 2500);
    }
    if (monitorToggle) {
      monitorToggle.addEventListener('click', (e) => {
        e.stopPropagation();
        const next = monitorToggle.getAttribute('aria-checked') !== 'true';
        setMonitorOff(next, false);
      });
    }

    // ---- Network pill visibility toggle ----
    const netSwitch = $('#cc-net-switch');
    if (netSwitch) {
      netSwitch.addEventListener('click', (e) => {
        e.stopPropagation();
        const next = netSwitch.getAttribute('aria-checked') !== 'true';
        netSwitch.setAttribute('aria-checked', String(next));
        if (netPill) netPill.hidden = !next;
        toast(next ? '已显示网络状态悬浮条' : '已隐藏网络状态悬浮条', 'info', 1900);
      });
    }

    // ---- Tool actions ----
    $$('[data-cc-tool]', panel).forEach((btn) => {
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        const tool = btn.dataset.ccTool;
        if (mode === 'view') {
          toast('仅观看模式下不可使用「' + tool + '」', 'warn', 2000);
          return;
        }
        if (tool === 'file') toast('正在打开文件传输面板…', 'info', 1800);
        if (tool === 'terminal') toast('正在打开远程命令行…', 'info', 1800);
        if (tool === 'screenshot') toast('已截取远程屏幕并保存到本机', 'success', 2000);
      });
    });

    // ---- Fullscreen / pin / close / disconnect ----
    async function toggleFullscreen() {
      try {
        if (!document.fullscreenElement) {
          await rw.requestFullscreen();
        } else {
          await document.exitFullscreen();
        }
      } catch (err) {
        toast('当前预览环境不支持全屏，桌面端将进入全屏远控', 'info', 2200);
      }
    }
    $$('[data-action="fullscreen"]').forEach((b) => b.addEventListener('click', (e) => { e.stopPropagation(); toggleFullscreen(); }));
    const closeBtn = $('#rt-close');
    if (closeBtn) closeBtn.addEventListener('click', () => { window.location.href = 'devices.html'; });
    const disconnectBtn = $('#disconnect-btn');
    if (disconnectBtn) disconnectBtn.addEventListener('click', () => { window.location.href = 'devices.html'; });

    // ---- Init panel ----
    if (panel) {
      panel.classList.add(panelOpen ? 'is-open' : 'is-closed');
      panel.classList.remove(panelOpen ? 'is-closed' : 'is-open');
      panel.setAttribute('aria-hidden', String(!panelOpen));
    }
    if (trigger) {
      trigger.classList.toggle('is-active', panelOpen);
      trigger.setAttribute('aria-expanded', String(panelOpen));
    }
    if (panelOpen) {
      window.requestAnimationFrame(() => {
        const qItem = panel.querySelector('.cc-item[data-sub-target="quality"]');
        if (qItem) openSub('quality', qItem);
      });
    }
  }
})();
