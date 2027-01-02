'use strict';

/* ==========================================================================
   P2PRemote UI v2 · 原型交互（无依赖，Chrome / Edge 直接打开）
   说明：原型中的连接耗时、对端确认、命令回显、传输进度为本地模拟；
   真实客户端以 WPF 现有服务与协议为准，不伪造成功状态。
   ========================================================================== */

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
const ico = (name, cls = '') => `<svg class="ico${cls ? ' ' + cls : ''}"><use href="#i-${name}"></use></svg>`;
const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const wait = (ms) => new Promise((r) => setTimeout(r, ms));

/* file:// 直接打开时 history.pushState 可能被浏览器拒绝，降级为改 location.hash */
function setUrlHash(hash, mode = 'push') {
  try {
    if (mode === 'replace') history.replaceState(null, '', hash);
    else if (location.hash !== hash) history.pushState(null, '', hash);
  } catch (_) {
    if (mode === 'push' && location.hash !== hash) {
      try { location.hash = hash; } catch (__) { /* 忽略：界面仍由 applyRoute 直接驱动 */ }
    }
  }
}

/* ------------------------------ 静态演示数据 ------------------------------ */
const WALLPAPERS = {
  home: 'assets/img/wallpapers/wallpaper-home.jpg',
  company: 'assets/img/wallpapers/wallpaper-company.jpg',
  studio: 'assets/img/wallpapers/wallpaper-studio.jpg',
  cabin: 'assets/img/wallpapers/wallpaper-cabin.jpg',
};

const DEVICES = {
  local: {
    id: 'local', name: '本机', local: true, status: 'online', spec: 'Windows 11 · 2560 × 1600',
    wallpaper: 'home', native: '2560 × 1600', routeLabel: 'LAN 直连', latency: '4 ms', fallbackLetter: '本',
    palette: ['#0b1e4a', '#1f5bff', '#7ba7ff'],
  },
  home: {
    id: 'home', name: '家里电脑', status: 'online', spec: 'Windows 11 · 2560 × 1600',
    wallpaper: 'home', native: '2560 × 1600', routeLabel: 'P2P 直连', latency: '14 ms', routeText: 'P2P 直连 · 14 ms',
    fallbackLetter: '家', palette: ['#0b1e4a', '#1f5bff', '#7ba7ff'],
  },
  company: {
    id: 'company', name: '公司电脑', status: 'online', spec: 'Windows 11 · 3840 × 2160',
    wallpaper: 'company', native: '3840 × 2160', routeLabel: 'P2P 直连', latency: '22 ms', routeText: 'P2P 直连 · 22 ms',
    fallbackLetter: '公', palette: ['#0a193f', '#2a53d6', '#7f9dff'],
  },
  studio: {
    id: 'studio', name: '工作室主机', status: 'online', spec: 'Windows 11 · 1920 × 1080',
    wallpaper: null, native: '1920 × 1080', routeLabel: 'LAN 直连', latency: '4 ms', routeText: 'LAN 直连 · 4 ms',
    fallbackLetter: '工', palette: ['#0a2547', '#1670c8', '#74b9ff'],
  },
  study: {
    id: 'study', name: '书房电脑', status: 'offline', spec: 'Windows 11 · 2560 × 1440',
    wallpaper: 'cabin', native: '2560 × 1440', routeLabel: '离线', latency: '', lastOnline: '2 小时前在线',
    fallbackLetter: '书', palette: ['#1c2a3a', '#435b75', '#93a9be'],
  },
};
const DEVICE_ORDER = ['local', 'home', 'company', 'studio', 'study'];
const DEVICE_FLAGS = {
  home: { virtual: false, displayOff: false },
  company: { virtual: false, displayOff: false },
  studio: { virtual: false, displayOff: false },
  study: { virtual: false, displayOff: false },
};

const CONNECT_CODES = { '482119605': 'home', '924018573': 'company' };

const QUALITY_LABEL = { auto: '自动', smooth: '流畅', hd: '高清', true: '真彩' };
const ZOOM_LABEL = { fit: '适应窗口', '100': '100%', '125': '125%', '150': '150%', '200': '200%' };
const RES_LABEL = { adaptive: '自适应', '1080p': '1920 × 1080', '1600p': '2560 × 1600', '4k': '3840 × 2160' };
const RES_CHIP = { adaptive: '自适应', '1080p': '1920×1080', '1600p': '2560×1600', '4k': '3840×2160' };

const HISTORY = [
  { id: 1, name: '林知远', initial: '林', target: '公司电脑', code: '482 119 605', time: '今天 21:06', mode: '远程控制', modeKey: 'control', duration: '08:12', route: 'P2P 直连 · 12 ms', state: 'done', stateText: '已结束' },
  { id: 2, name: '周予安', initial: '周', target: '工作室主机', code: '663 704 118', time: '昨天 19:42', mode: '远程观看', modeKey: 'view', duration: '02:05', route: '中继转发 · 86 ms', state: 'done', stateText: '已结束' },
  { id: 3, name: '陈默', initial: '陈', target: '书房电脑', code: '205 998 341', time: '12 月 24 日 10:20', mode: '远程控制', modeKey: 'control', duration: '14:38', route: 'LAN 直连 · 4 ms', state: 'done', stateText: '已结束' },
  { id: 4, name: '许知夏', initial: '许', target: '家里电脑', code: '482 119 605', time: '12 月 23 日 21:15', mode: '远程控制', modeKey: 'control', duration: '—', route: '未接通 · 对方拒绝', state: 'missed', stateText: '未接通' },
  { id: 5, name: '跨账号协助', initial: '协', target: '公司电脑', code: '924 018 573', time: '12 月 22 日 09:36', mode: '远程观看', modeKey: 'view', duration: '06:41', route: 'P2P 直连 · 24 ms', state: 'done', stateText: '已结束' },
];

/* ------------------------------ 运行状态 ------------------------------ */
const state = {
  view: null, lastView: null,
  selectedDevice: 'home',
  filter: 'all',
  hostActive: false,
  remote: {
    deviceId: 'home', mode: 'control', pinned: true, connected: false, connecting: false, ending: false,
    ccOpen: false, activeSub: 'quality', monitor: 'main',
    virtual: false, displayOff: false,
    res: 'adaptive', zoom: 'fit', fps: 60, quality: 'hd',
    sound: true, muteHost: false, privacy: false, lockInput: false, clipboard: true,
    sendShortcuts: true, mouseMode: 'remote', showNetwork: true, hideBall: false,
    fullscreen: false, weak: false, overlay: null, routeLabel: 'P2P 直连', latency: '14 ms',
    autoHideTimer: null, connectTimers: [],
  },
  settings: {
    tab: 'display', res: 'adaptive', zoom: 'fit', fps: 60, quality: 'hd', hw: true,
  },
  connect: {
    mode: 'control', code: '', password: '', remember: true,
    submitting: false, flow: 0, targetDevice: 'home', timers: [],
  },
  host: { policy: 'ask', passwordVisible: true, password: 'p2p-2026' },
  lock: { paused: false, seconds: 12 * 60 + 48, timer: null },
  historyFilter: 'all',
  files: null,
  ports: null,
  term: { initialized: false, busy: false, history: [], historyIndex: -1 },
  modal: { open: false, action: null, onClose: null, type: null, shortcutAction: null, shortcutKeys: [] },
};

/* ------------------------------ 通用 UI 辅助 ------------------------------ */
function toast(msg, type = 'info', ms = 2600) {
  const host = $('#toastHost');
  const icons = { success: 'check', info: 'info', warn: 'warning', danger: 'warning' };
  const el = document.createElement('div');
  el.className = `toast toast--${type}`;
  el.setAttribute('role', 'status');
  el.innerHTML = `<span class="toast-ico">${ico(icons[type] || 'info')}</span><span>${esc(msg)}</span>`;
  host.appendChild(el);
  while (host.children.length > 3) host.firstElementChild.remove();
  setTimeout(() => {
    el.classList.add('is-out');
    setTimeout(() => el.remove(), 220);
  }, ms);
}

function copyText(text, okMsg) {
  const fallback = () => {
    try {
      const ta = document.createElement('textarea');
      ta.value = text; ta.style.position = 'fixed'; ta.style.opacity = '0';
      document.body.appendChild(ta); ta.select(); document.execCommand('copy'); ta.remove();
    } catch (_) { /* 原型演示：剪贴板不可用时忽略 */ }
  };
  if (navigator.clipboard && navigator.clipboard.writeText) {
    navigator.clipboard.writeText(text).catch(fallback);
  } else fallback();
  toast(okMsg || `已复制：${text}`, 'success', 2000);
}

function setPalette(el, palette) {
  if (!palette) return;
  el.style.setProperty('--fb1', palette[0]);
  el.style.setProperty('--fb2', palette[1]);
  el.style.setProperty('--fb3', palette[2]);
}

function closeShellTransients() {
  $('#accountPop').classList.remove('is-open'); $('#accountPop').setAttribute('aria-hidden', 'true');
  $('#notifyPop').classList.remove('is-open'); $('#notifyPop').setAttribute('aria-hidden', 'true');
  closeCtxMenu();
}

/* 点击高光（按钮点击反馈第二段：释放后 flash） */
document.addEventListener('click', (e) => {
  const btn = e.target.closest('.btn, .icon-btn, .rt-icon-btn');
  if (!btn || btn.disabled) return;
  btn.classList.remove('is-clicked');
  void btn.offsetWidth;
  btn.classList.add('is-clicked');
  setTimeout(() => btn.classList.remove('is-clicked'), 380);
});

/* ==========================================================================
   路由
   ========================================================================== */
function normalizeRoute(route) {
  return route === 'settings:update' ? 'settings/update' : route;
}
function routeToHash(route) { return '#' + normalizeRoute(route); }

function parseHash() {
  const raw = decodeURIComponent((location.hash || '#devices').replace(/^#\/?/, ''));
  const [mainRaw, subRaw] = raw.split('/');
  const main = mainRaw || 'devices';
  if (main === 'settings') {
    const tab = ['display', 'security', 'shortcuts', 'about', 'update'].includes(subRaw) ? subRaw : 'display';
    return { view: 'settings', tab, overlay: null, routeKey: 'settings' };
  }
  if (main === 'remote') {
    const overlay = ['files', 'ports', 'terminal'].includes(subRaw) ? subRaw : null;
    return { view: 'remote', overlay, routeKey: overlay ? `remote/${overlay}` : 'remote' };
  }
  if (['devices', 'host', 'connect', 'locked'].includes(main)) return { view: main, overlay: null, routeKey: main };
  return { view: 'devices', overlay: null, routeKey: 'devices' };
}

function navigate(route, opts = {}) {
  const norm = normalizeRoute(route);
  const hash = '#' + norm;
  setUrlHash(hash, 'push');
  applyRoute(parseHash(), opts);
}

window.addEventListener('popstate', () => applyRoute(parseHash(), {}));

function updateDock(routeKey) {
  $$('#protoDock [data-route]').forEach((b) => b.classList.toggle('is-active', b.dataset.route === routeKey));
}

function updateCrumb(r) {
  const map = {
    devices: '设备', host: '本机被控', connect: '远程协助 / 设备码连接', settings: '设置',
    remote: '', locked: '',
  };
  $('#titlebarCrumb').textContent = map[r.view] || '';
}

function applyRoute(r, opts = {}) {
  if (r.view === 'settings' && !r.tab) r.tab = 'display';
  const prev = state.lastView;
  const app = $('#appWindow');
  const wasRemote = prev === 'remote';
  state.view = r.view;
  state.lastView = r.view;
  app.dataset.view = r.view;

  $$('#content > .view').forEach((v) => v.classList.toggle('is-active', v.dataset.view === r.view));
  $('#view-remote').setAttribute('aria-hidden', String(r.view !== 'remote'));
  $('#view-locked').setAttribute('aria-hidden', String(r.view !== 'locked'));

  if (prev === 'locked' && r.view !== 'locked') stopLockTimer();
  if (prev === 'remote' && r.view !== 'remote') cleanupRemoteSession();
  if (prev === 'connect' && r.view !== 'connect') resetConnectFlow(false);
  $('#view-locked').classList.remove('is-leaving');

  if (r.view === 'remote') {
    if (!wasRemote) {
      if (opts.connect) {
        setupRemote(opts.deviceId || state.selectedDevice, opts.mode || 'control', { pinned: false, connected: false });
        startConnecting();
      } else {
        setupRemote(opts.deviceId || state.selectedDevice, opts.mode || 'control', {
          pinned: opts.pinned !== undefined ? opts.pinned : true,
          connected: true,
        });
      }
    }
    syncOverlay(r.overlay);
    updateRemoteUI();
    if (wasRemote) resetAutoHide();
  } else if (r.view === 'locked') {
    startLockView();
  } else {
    if (r.view === 'devices') { renderHero(); renderGrid(); }
    if (r.view === 'host') renderHostUI();
    if (r.view === 'settings') activateSettingsTab(r.tab, false);
    if (r.view === 'connect') renderConnectForm();
  }

  updateShellNav(r);
  updateDock(r.routeKey);
  updateCrumb(r);
  closeShellTransients();

  if (r.view === 'settings') requestAnimationFrame(positionSettingsInk);
}

function updateShellNav(r) {
  $$('.side-device, .side-row').forEach((el) => el.classList.remove('is-active'));
  if (r.view === 'devices') {
    const el = $(`.side-device[data-device="${state.selectedDevice}"]`);
    if (el) el.classList.add('is-active');
  } else if (r.view === 'host') {
    const el = $('#sideHost'); if (el) el.classList.add('is-active');
  } else if (r.view === 'connect') {
    const el = $('#sideConnect'); if (el) el.classList.add('is-active');
  } else if (r.view === 'settings') {
    const el = $('#sideSettings'); if (el) el.classList.add('is-active');
  }
}

/* ==========================================================================
   侧边栏 & 账号 / 通知 / 记录抽屉
   ========================================================================== */
function renderSidebarDevices() {
  const host = $('#sideDeviceList');
  host.innerHTML = DEVICE_ORDER.map((id) => {
    const d = DEVICES[id];
    const offline = d.status === 'offline';
    const dotCls = offline ? '' : 'online';
    const icon = d.local ? 'desktop' : 'monitor';
    const flag = d.local ? '<span class="dev-flag dev-flag--local">本机</span>' : '';
    return `<button class="side-device${offline ? ' is-offline' : ''}" data-device="${d.id}">
      <i class="dot dev-dot ${dotCls}"></i>
      <span class="dev-ico">${ico(icon)}</span>
      <span class="dev-name">${esc(d.name)}</span>${flag}
    </button>`;
  }).join('');
  $('#sideDeviceList').addEventListener('click', (e) => {
    const btn = e.target.closest('.side-device');
    if (!btn) return;
    const id = btn.dataset.device;
    if (id === 'local') { navigate('host'); return; }
    selectDevice(id);
    navigate('devices');
  });
}

function setupSidebar() {
  $('#sideGroupToggle').addEventListener('click', () => {
    const body = $('#sideDeviceList');
    const collapsed = body.classList.toggle('is-collapsed');
    $('#sideGroupToggle').setAttribute('aria-expanded', String(!collapsed));
  });
  $('#sideAllDevices').addEventListener('click', () => {
    state.filter = 'all'; syncFilterUI(); selectDevice(state.selectedDevice, false); navigate('devices'); renderGrid();
    toast('已显示全部 4 台设备', 'info', 2000);
  });
  $('#sideHost').addEventListener('click', () => navigate('host'));
  $('#sideConnect').addEventListener('click', () => navigate('connect'));
  $('#sideFavorites').addEventListener('click', () => {
    state.filter = 'all'; syncFilterUI();
    navigate('devices', { forcePush: false });
    selectDevice('company', false); renderGrid();
    toast('已定位到收藏设备：公司电脑', 'info', 2200);
  });
  $('#sideHistory').addEventListener('click', openHistoryDrawer);
  $('#sideSettings').addEventListener('click', () => navigate('settings'));

  // 账号 & 通知
  $('#btnAccount').addEventListener('click', (e) => {
    e.stopPropagation();
    const pop = $('#accountPop'); const open = !pop.classList.contains('is-open');
    pop.classList.toggle('is-open', open); pop.setAttribute('aria-hidden', String(!open));
    $('#notifyPop').classList.remove('is-open');
  });
  $('#btnNotify').addEventListener('click', (e) => {
    e.stopPropagation();
    const pop = $('#notifyPop'); const open = !pop.classList.contains('is-open');
    pop.classList.toggle('is-open', open); pop.setAttribute('aria-hidden', String(!open));
    $('#accountPop').classList.remove('is-open');
  });
  $('#btnReadAll').addEventListener('click', () => {
    $$('#notifyList .notify-item').forEach((el) => el.classList.remove('is-unread'));
    $('#btnNotify').classList.add('is-read');
    toast('通知已全部标为已读', 'success', 1800);
  });
  $('#notifyList').addEventListener('click', (e) => {
    const item = e.target.closest('.notify-item'); if (!item) return;
    item.classList.remove('is-unread');
    if (!$$('#notifyList .is-unread').length) $('#btnNotify').classList.add('is-read');
  });
  $('#accountPop').addEventListener('click', (e) => {
    if (e.target.closest('[data-nav]')) {
      $('#accountPop').classList.remove('is-open');
    }
  });

  // 窗口按钮
  $$('.win-btn').forEach((b) => b.addEventListener('click', () => {
    const map = { min: '已最小化到托盘 · 被控端保持在线（原型）', max: '窗口已最大化（原型）', close: '关闭窗口后仍在托盘运行，被控端保持在线（原型）' };
    toast(map[b.dataset.win] || '窗口操作（原型）', 'info', 2200);
  }));
  $('#btnRefresh').addEventListener('click', (e) => {
    const btn = $('#btnRefresh');
    btn.style.pointerEvents = 'none';
    $('svg', btn).style.animation = 'spin .7s linear';
    setTimeout(() => {
      $('svg', btn).style.animation = '';
      btn.style.pointerEvents = '';
      toast('设备列表已刷新 · 4 台设备在线', 'success', 2000);
    }, 720);
  });
}

/* 连接记录抽屉 */
function renderHistory() {
  const list = HISTORY.filter((h) => state.historyFilter === 'all' || h.state === state.historyFilter);
  const host = $('#historyList');
  if (!list.length) {
    host.innerHTML = `<li class="queue-empty">${ico('history')}暂无连接记录</li>`;
    return;
  }
  host.innerHTML = list.map((h) => {
    const av = h.id % 3 === 1 ? '' : h.id % 3 === 2 ? ' avatar--violet' : ' avatar--teal';
    const stateCls = h.state === 'missed' ? 'h-tag--warn' : 'h-tag--green';
    const modeCls = h.modeKey === 'view' ? 'h-tag--brand' : '';
    return `<li class="history-item">
      <span class="avatar avatar--sm${av}">${esc(h.initial)}</span>
      <div class="history-main">
        <b>${esc(h.name)} · ${esc(h.target)}</b>
        <p>${esc(h.time)} · ${esc(h.mode)} · ${esc(h.duration === '—' ? '未接通' : '时长 ' + h.duration)}</p>
        <div class="h-tags">
          <span class="h-tag ${modeCls}">${h.modeKey === 'view' ? '仅观看' : '控制'}</span>
          <span class="h-tag ${stateCls}">${esc(h.stateText)}</span>
          <span class="h-tag">${esc(h.route)}</span>
        </div>
      </div>
      <div class="history-side">
        <em>${esc(h.code)}</em>
        <button class="history-reconnect" data-reconnect="${h.id}">${h.state === 'missed' ? '重试' : '重新连接'}</button>
      </div>
    </li>`;
  }).join('');
}
function openHistoryDrawer() {
  state.historyFilter = 'all';
  $$('#historyFilter button').forEach((b) => b.classList.toggle('is-active', b.dataset.history === 'all'));
  renderHistory();
  const layer = $('#drawerLayer');
  layer.classList.add('is-open'); layer.setAttribute('aria-hidden', 'false');
}
function closeHistoryDrawer() {
  const layer = $('#drawerLayer');
  layer.classList.remove('is-open'); layer.setAttribute('aria-hidden', 'true');
}

/* ==========================================================================
   设备列表
   ========================================================================== */
let heroSwitchTimer = null;

function selectDevice(id, animate = true) {
  if (!DEVICES[id] || id === 'local' || id === state.selectedDevice) return;
  state.selectedDevice = id;
  const apply = () => {
    renderHero();
    renderGrid();
    updateShellNav({ view: 'devices' });
  };
  if (!animate) { apply(); return; }
  clearTimeout(heroSwitchTimer);
  const card = $('#heroCard');
  card.classList.add('is-switching');
  heroSwitchTimer = setTimeout(() => {
    apply();
    requestAnimationFrame(() => card.classList.remove('is-switching'));
  }, 110);
}

function syncFilterUI() {
  $$('#deviceFilter button').forEach((b) => {
    const active = b.dataset.filter === state.filter;
    b.classList.toggle('is-active', active); b.setAttribute('aria-selected', String(active));
  });
}

function renderHero() {
  const d = DEVICES[state.selectedDevice] || DEVICES.home;
  const offline = d.status === 'offline';
  const flags = DEVICE_FLAGS[d.id] || { virtual: false, displayOff: false };
  const card = $('#heroCard');
  const capsule = $('#heroStatusCapsule');
  const img = $('#heroImg');
  const fb = $('#heroFallback');

  card.classList.toggle('is-offline', offline);
  card.classList.toggle('is-fallback', !d.wallpaper);
  setPalette(card, d.palette);
  setPalette(fb, d.palette);
  $('#heroFallbackLetter').textContent = d.fallbackLetter || d.name.slice(0, 1);
  if (d.wallpaper && WALLPAPERS[d.wallpaper]) {
    img.src = WALLPAPERS[d.wallpaper];
    img.alt = `${d.name} 桌面壁纸`;
  } else {
    img.removeAttribute('src'); img.alt = '';
  }

  capsule.classList.toggle('capsule--online', !offline);
  capsule.classList.toggle('capsule--offline', offline);
  $('#heroStatusText').textContent = offline ? '离线' : '在线';
  $('#heroName').textContent = d.name;
  $('#heroSpec').textContent = d.spec;
  const route = $('#heroRoute');
  route.classList.toggle('is-lan', !offline && d.routeLabel === 'LAN 直连');
  route.innerHTML = offline
    ? `<i class="dot"></i><span>${esc(d.routeText || d.lastOnline || '离线')}</span>`
    : `<i class="dot online"></i><span>${esc(d.routeText)}</span>`;

  const cta = $('#heroCta');
  cta.classList.remove('is-loading');
  $('#heroCtaText').textContent = offline ? `设备离线 · ${d.lastOnline || '暂不可用'}` : '进入桌面';
  cta.setAttribute('aria-disabled', String(offline));
  cta.tabIndex = offline ? -1 : 0;

  // 功能条开关与角标
  const badges = [];
  if (!offline && flags.virtual) badges.push(`<span class="hero-badge">${ico('virtual')}虚拟屏 1 · 已创建</span>`);
  if (!offline && flags.displayOff) badges.push(`<span class="hero-badge hero-badge--warn">${ico('display-off')}物理屏幕已关闭 · 画面保持</span>`);
  $('#heroBadges').innerHTML = badges.join('');

  $$('#heroStrip .strip-item').forEach((btn) => {
    const t = btn.dataset.toggle;
    if (!t) return;
    const on = !offline && !!flags[t];
    btn.classList.toggle('is-on', on);
    btn.setAttribute('aria-checked', String(on));
  });
}

function deviceCardHTML(id, index) {
  const d = DEVICES[id];
  const offline = d.status === 'offline';
  const media = d.wallpaper && WALLPAPERS[d.wallpaper]
    ? `<img class="device-card__img" src="${WALLPAPERS[d.wallpaper]}" alt="" draggable="false">`
    : `<div class="device-card__fb" style="--fb1:${d.palette[0]};--fb2:${d.palette[1]};--fb3:${d.palette[2]}">${ico('monitor')}</div>`;
  const meta = offline ? `${d.spec} · ${d.lastOnline}` : `${d.spec} · ${d.routeText}`;
  return `<article class="device-card${offline ? ' is-offline' : ''}" data-id="${d.id}" tabindex="0" role="button" aria-label="${esc(d.name)}，${offline ? '离线' : '在线'}，点击切换主卡" style="--i:${index}">
    ${media}
    <div class="device-card__scrim"></div>
    <div class="device-card__top">
      <span class="capsule card-capsule ${offline ? 'capsule--offline' : 'capsule--online'}"><i class="dot ${offline ? '' : 'online'}"></i>${offline ? '离线' : '在线'}</span>
      <button class="card-more" data-more="${d.id}" aria-label="${esc(d.name)} 更多操作">${ico('more')}</button>
    </div>
    <div class="device-card__bottom">
      <div class="card-name">${esc(d.name)}</div>
      <div class="card-meta">${esc(meta)}</div>
    </div>
    <button class="card-cta" data-enter="${d.id}" tabindex="${offline ? '-1' : '0'}">${offline ? '离线 · 暂不可用' : `进入桌面 ${ico('arrow-right')}`}</button>
  </article>`;
}

function renderGrid() {
  const others = DEVICE_ORDER.filter((id) => id !== 'local' && id !== state.selectedDevice);
  const filtered = others.filter((id) => {
    if (state.filter === 'all') return true;
    return state.filter === 'online' ? DEVICES[id].status === 'online' : DEVICES[id].status === 'offline';
  });
  $('#otherCount').textContent = String(filtered.length);
  const grid = $('#deviceGrid');
  if (!filtered.length) {
    grid.innerHTML = `<div class="device-grid__empty">没有符合条件的设备</div>`;
    return;
  }
  grid.innerHTML = filtered.map((id, i) => deviceCardHTML(id, i)).join('');
}

function bindDevicePage() {
  $('#heroCta').addEventListener('click', () => {
    const d = DEVICES[state.selectedDevice];
    if (!d || d.status === 'offline' || $('#heroCta').classList.contains('is-loading')) return;
    enterRemoteWithConnect(d.id, 'control');
  });
  $('#heroStrip').addEventListener('click', (e) => {
    const btn = e.target.closest('.strip-item'); if (!btn) return;
    const d = DEVICES[state.selectedDevice];
    if (!d || d.status === 'offline') return;
    if (btn.dataset.action === 'control') enterRemoteWithConnect(d.id, 'control');
    else if (btn.dataset.action === 'view') enterRemoteWithConnect(d.id, 'view');
    else if (btn.dataset.action === 'terminal') navigate('remote/terminal', { deviceId: d.id });
    else if (btn.dataset.action === 'files') navigate('remote/files', { deviceId: d.id });
    else if (btn.dataset.toggle) toggleDeviceFlag(d.id, btn.dataset.toggle);
  });
  $('#localStrip').addEventListener('click', () => navigate('host'));
  $('#localStrip').addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); navigate('host'); } });

  $('#deviceFilter').addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-filter]'); if (!btn) return;
    state.filter = btn.dataset.filter; syncFilterUI(); renderGrid();
  });

  const grid = $('#deviceGrid');
  grid.addEventListener('click', (e) => {
    const more = e.target.closest('[data-more]');
    if (more) { e.stopPropagation(); openCtxMenu(more.dataset.more, more); return; }
    const enter = e.target.closest('[data-enter]');
    if (enter) {
      const id = enter.dataset.enter;
      if (DEVICES[id].status === 'offline') return;
      enterRemoteWithConnect(id, 'control');
      return;
    }
    const card = e.target.closest('.device-card'); if (!card) return;
    selectDevice(card.dataset.id);
  });
  grid.addEventListener('keydown', (e) => {
    if (e.key !== 'Enter' && e.key !== ' ') return;
    const card = e.target.closest('.device-card'); if (!card || e.target.closest('button')) return;
    e.preventDefault(); selectDevice(card.dataset.id);
  });

  $('#btnConnectPage').addEventListener('click', () => navigate('connect'));
  $('#btnCrossConnect').addEventListener('click', () => navigate('connect'));
  $('#heroMore').addEventListener('click', (e) => openCtxMenu(state.selectedDevice, e.currentTarget));
}

function toggleDeviceFlag(id, key) {
  const flags = DEVICE_FLAGS[id]; if (!flags) return;
  flags[key] = !flags[key];
  if (key === 'virtual') toast(flags.virtual ? '已创建虚拟屏 1 · 可在控制中心切换显示屏' : '已移除虚拟屏 1', 'success');
  else toast(flags.displayOff ? '已关闭被控端物理屏幕，远控画面与虚拟屏保持不变' : '已重新点亮被控端物理屏幕', flags.displayOff ? 'warn' : 'success');
  if (state.view === 'devices') renderHero();
  if (state.remote.deviceId === id && state.view === 'remote' && state.remote.connected) {
    state.remote[key] = flags[key];
    if (key === 'virtual' && !flags.virtual && state.remote.monitor === 'virtual') state.remote.monitor = 'main';
    updateRemoteUI();
    if (state.remote.ccOpen) renderSub(state.remote.activeSub, false);
  }
}

/* 设备卡上下文菜单 */
let ctxEl = null;
function closeCtxMenu() { if (ctxEl) { ctxEl.remove(); ctxEl = null; } }
function openCtxMenu(id, anchor) {
  closeCtxMenu();
  const d = DEVICES[id]; if (!d) return;
  const offline = d.status === 'offline';
  const app = $('#appWindow').getBoundingClientRect();
  const r = anchor.getBoundingClientRect();
  const menu = document.createElement('div');
  menu.className = 'ctx-menu';
  menu.innerHTML = `
    <button class="ctx-item" data-ctx="control" ${offline ? 'disabled' : ''}>${ico('monitor')}远程控制</button>
    <button class="ctx-item" data-ctx="view" ${offline ? 'disabled' : ''}>${ico('eye')}远程观看</button>
    <div class="ctx-sep"></div>
    <button class="ctx-item" data-ctx="ops">${ico('edit')}设备操作</button>
    <button class="ctx-item" data-ctx="fav">${ico('star')}收藏设备</button>
    <div class="ctx-sep"></div>
    <button class="ctx-item ctx-item--danger" data-ctx="remove">${ico('trash')}从列表移除</button>`;
  const left = Math.min(Math.max(8, r.right - app.left - 176), app.width - 186);
  const top = Math.min(r.bottom - app.top + 6, app.height - 236);
  menu.style.left = left + 'px'; menu.style.top = top + 'px';
  menu.addEventListener('click', (e) => {
    const item = e.target.closest('[data-ctx]'); if (!item) return;
    const act = item.dataset.ctx;
    closeCtxMenu();
    if (act === 'control') { selectDevice(id, false); enterRemoteWithConnect(id, 'control'); }
    else if (act === 'view') { selectDevice(id, false); enterRemoteWithConnect(id, 'view'); }
    else if (act === 'ops') toast(`设备操作 · ${d.name}（重命名 / 备注，原型沿用现有弹窗）`, 'info');
    else if (act === 'fav') toast(`已收藏 ${d.name}`, 'success', 1800);
    else if (act === 'remove') toast(`从列表移除 ${d.name} 需二次确认（原型不实际删除）`, 'warn', 2600);
  });
  $('#appWindow').appendChild(menu);
  ctxEl = menu;
}

function enterRemoteWithConnect(deviceId, mode) {
  navigate('remote', { connect: true, deviceId, mode });
}

/* ==========================================================================
   远控窗口
   ========================================================================== */
const remoteEl = () => $('#view-remote');
const ccWrap = () => $('#ccWrap');
const ccTrigger = () => $('#btnControlCenter');

function setupRemote(deviceId, mode, { pinned = true, connected = true } = {}) {
  const d = DEVICES[deviceId] || DEVICES.home;
  const id = d.local ? 'home' : d.id;
  const target = DEVICES[id];
  const r = state.remote;
  clearAutoHide();
  clearConnectTimers();
  const flags = DEVICE_FLAGS[id] || { virtual: false, displayOff: false };

  Object.assign(r, {
    deviceId: id, mode: mode === 'view' ? 'view' : 'control', pinned, connected,
    connecting: false, ending: false, ccOpen: false, activeSub: 'quality', monitor: 'main',
    virtual: !!flags.virtual, displayOff: !!flags.displayOff,
    res: 'adaptive', zoom: 'fit', fps: 60, quality: 'hd',
    sound: true, muteHost: false, privacy: false, lockInput: false, clipboard: true,
    sendShortcuts: true, mouseMode: 'remote', showNetwork: true, hideBall: false, weak: false, overlay: null,
    routeLabel: target.routeLabel || 'P2P 直连', latency: target.latency || '14 ms',
  });
  $('#appWindow').dataset.remoteMode = r.mode;

  const view = remoteEl();
  view.classList.remove('chrome-hidden', 'is-connecting', 'is-ending', 'hide-ball');
  $('#remoteConnecting').hidden = true;
  $('#remoteEnding').hidden = true;
  ccWrap().classList.remove('is-open'); ccWrap().setAttribute('aria-hidden', 'true');
  ccTrigger().setAttribute('aria-expanded', 'false');
  closeModeMenu();

  // 场景壁纸：有壁纸用同源壁纸，无壁纸用确定性品牌渐变
  const sw = $('#sceneWallpaper');
  sw.classList.toggle('is-fallback', !target.wallpaper);
  sw.style.backgroundImage = target.wallpaper && WALLPAPERS[target.wallpaper] ? `url("${WALLPAPERS[target.wallpaper]}")` : 'none';
  setPalette(sw, target.palette);

  // 文案统一注入
  $('#rtDeviceName').textContent = target.name;
  $('#rtRoute').textContent = target.routeLabel;
  $('#rtLatency').textContent = target.latency;
  $('#netRoute').textContent = target.routeLabel;
  $('#netLatency').textContent = target.latency;
  $('#filesRemoteName').textContent = target.name;
  $('#filesDeviceLine').textContent = `与 ${target.name} 之间 · 分片重传 / 断点续传 / SHA-256 校验`;
  $('#termDeviceLine').textContent = `${target.name} · PowerShell 7.4 · UTF-8`;
  $('#termLatency').textContent = `${target.routeLabel} · ${target.latency}`;
  $('#connectingDevice').textContent = `正在连接 ${target.name}…`;

  if (state.files) { /* 列表内容不随目标重写，保留统一演示目录 */ }
}

function clearConnectTimers() {
  (state.remote.connectTimers || []).forEach(clearTimeout);
  state.remote.connectTimers = [];
}
function clearAutoHide() {
  if (state.remote.autoHideTimer) { clearTimeout(state.remote.autoHideTimer); state.remote.autoHideTimer = null; }
}

function startConnecting() {
  const r = state.remote;
  const view = remoteEl();
  const steps = $$('#connectingSteps li');
  clearConnectTimers();
  r.connected = false; r.connecting = true;
  view.classList.add('is-connecting');
  view.classList.remove('chrome-hidden');
  $('#remoteConnecting').hidden = false;
  $('#remoteEnding').hidden = true;
  $('#connRoute').hidden = true;
  steps[0].className = 'is-done'; steps[0].querySelector('span').innerHTML = ico('check');
  steps[1].className = 'is-active'; steps[1].querySelector('span').innerHTML = `<span class="spinner"></span>`;
  steps[2].className = ''; steps[2].querySelector('span').innerHTML = '';
  updateRemoteUI();

  r.connectTimers.push(setTimeout(() => {
    if (state.view !== 'remote' || !r.connecting) return;
    steps[1].className = 'is-done'; steps[1].querySelector('span').innerHTML = ico('check');
    steps[2].className = 'is-active'; steps[2].querySelector('span').innerHTML = `<span class="spinner"></span>`;
    $('#connRoute').hidden = false;
    $('#connRoute').innerHTML = `已选择 <b>${esc(r.routeLabel)}</b> · ${esc(r.latency)}`;
    if (r.routeLabel === 'LAN 直连') $('#connectingSteps').classList.add('is-lan');
  }, 720));

  r.connectTimers.push(setTimeout(() => finishConnecting(), 1380));
}

function finishConnecting() {
  const r = state.remote;
  clearConnectTimers();
  r.connecting = false; r.connected = true;
  remoteEl().classList.remove('is-connecting');
  $('#remoteConnecting').hidden = true;
  updateRemoteUI();
  toast(`已连接 · ${r.routeLabel} · ${r.latency}`, 'success', 2400);
  resetAutoHide();
}

function cancelConnecting() {
  clearConnectTimers();
  state.remote.connecting = false; state.remote.connected = false;
  remoteEl().classList.remove('is-connecting');
  $('#remoteConnecting').hidden = true;
  navigate('devices');
  toast('已取消连接', 'info', 1800);
}

function cleanupRemoteSession() {
  clearAutoHide(); clearConnectTimers();
  state.remote.ccOpen = false; state.remote.connected = false; state.remote.connecting = false; state.remote.ending = false; state.remote.overlay = null;
  ccWrap().classList.remove('is-open'); ccWrap().setAttribute('aria-hidden', 'true');
  ccTrigger().setAttribute('aria-expanded', 'false');
  closeModeMenu();
  const view = remoteEl();
  view.classList.remove('chrome-hidden', 'is-connecting', 'is-ending', 'hide-ball');
  $('#remoteConnecting').hidden = true; $('#remoteEnding').hidden = true;
  $$('.workbench-layer').forEach((l) => { l.classList.remove('is-open'); l.setAttribute('aria-hidden', 'true'); });
}

function endRemote() {
  const r = state.remote;
  if (r.ending) return;
  r.ending = true;
  clearAutoHide(); clearConnectTimers();
  r.ccOpen = false; ccWrap().classList.remove('is-open'); ccWrap().setAttribute('aria-hidden', 'true'); ccTrigger().setAttribute('aria-expanded', 'false');
  closeModeMenu();
  r.overlay = null;
  $$('.workbench-layer').forEach((l) => { l.classList.remove('is-open'); l.setAttribute('aria-hidden', 'true'); });
  remoteEl().classList.add('is-ending');
  $('#remoteEnding').hidden = false;
  setTimeout(() => {
    const did = r.deviceId;
    if (r.displayOff && DEVICE_FLAGS[did]) DEVICE_FLAGS[did].displayOff = false;
    r.displayOff = false; r.ending = false;
    cleanupRemoteSession();
    navigate('devices');
    toast('已结束远控', 'info', 2200);
  }, 280);
}

function resetAutoHide() {
  clearAutoHide();
  const r = state.remote;
  if (state.view !== 'remote' || !r.connected || r.connecting || r.ending || r.overlay || r.ccOpen || r.pinned) return;
  state.remote.autoHideTimer = setTimeout(() => {
    if (state.view !== 'remote' || !state.remote.connected || state.remote.ccOpen || state.remote.overlay || state.remote.pinned) return;
    closeModeMenu();
    remoteEl().classList.add('chrome-hidden');
  }, 2200);
}
function revealRemoteChrome() {
  remoteEl().classList.remove('chrome-hidden');
  resetAutoHide();
}

function remoteResInfo() {
  const r = state.remote; const d = DEVICES[r.deviceId] || DEVICES.home;
  if (r.monitor === 'virtual') return { label: '1920 × 1080', chip: '1920×1080', key: '1080p' };
  if (r.res === 'adaptive') {
    const key = d.id === 'company' ? '4k' : d.id === 'studio' ? '1080p' : '1600p';
    return { label: d.native, chip: d.native.replace(/\s/g, ''), key };
  }
  return { label: RES_LABEL[r.res], chip: RES_CHIP[r.res], key: r.res === 'adaptive' ? '1600p' : r.res };
}
function remoteBitrate() {
  const r = state.remote;
  const res = remoteResInfo();
  const base = { '1080p': 7.8, '1600p': 12.4, '4k': 27.6 }[res.key] || 12.4;
  const qf = { auto: 0.9, smooth: 0.46, hd: 1, true: 1.62 }[r.quality] || 1;
  const ff = { 30: 0.62, 60: 1, 120: 1.72 }[r.fps] || 1;
  return (base * qf * ff).toFixed(1);
}

function updateRemoteUI() {
  const r = state.remote;
  const res = remoteResInfo();
  const bitrate = remoteBitrate();
  const view = remoteEl();
  view.dataset.mode = r.mode;
  $('#appWindow').dataset.remoteMode = r.mode;

  $('#rtRoute').textContent = r.routeLabel;
  $('#rtLatency').textContent = r.latency;
  $('#netRoute').textContent = r.routeLabel;
  $('#netLatency').textContent = r.latency;
  $('#rtResChip').textContent = res.chip;
  $('#rtFpsChip').textContent = `${r.fps}fps`;
  $('#netBitrate').textContent = `${bitrate} Mbps`;
  $('#netFps').textContent = `${r.fps}fps`;
  $('#networkCapsule').classList.toggle('is-weak', !!r.weak);
  $('#networkCapsule').style.display = r.showNetwork ? '' : 'none';
  $('#netOffChip').hidden = !r.displayOff;
  $('#netVirtualChip').hidden = !r.virtual;

  const vBtn = $('#rtBtnVirtual'); vBtn.classList.toggle('is-on', r.virtual); vBtn.setAttribute('aria-pressed', String(r.virtual));
  const dBtn = $('#rtBtnDisplayOff'); dBtn.classList.toggle('is-on', r.displayOff); dBtn.setAttribute('aria-pressed', String(r.displayOff));
  const pBtn = $('#rtBtnPin'); pBtn.classList.toggle('is-pinned', r.pinned); pBtn.setAttribute('aria-pressed', String(r.pinned));
  view.classList.toggle('hide-ball', !!(r.hideBall && r.fullscreen));
  view.classList.toggle('is-fullscreen', !!r.fullscreen);

  const modeView = r.mode === 'view';
  $('#sessionModeText').textContent = modeView ? '仅观看 · 只读模式' : '林知远 · 鼠标控制';
  $('#sessionModeIcon').innerHTML = `<use href="#i-${modeView ? 'eye' : 'mouse'}"></use>`;
  $('#sessionDisconnectBtn').textContent = modeView ? '结束观看' : '断开';
  $$('#modeMenu .mode-option').forEach((b) => {
    const on = b.dataset.remoteMode === r.mode;
    b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on));
  });

  const d = DEVICES[r.deviceId] || DEVICES.home;
  $('#ccSumDisplay').textContent = r.monitor === 'virtual' ? '虚拟屏 1 · 1920×1080' : `显示屏 1 · ${d.native.replace(/\s/g, '')}`;
  $('#ccSumQuality').textContent = `${QUALITY_LABEL[r.quality]} · ${r.fps} fps`;
  $('#ccSumSound').textContent = !r.sound ? '已关闭' : r.muteHost ? '被控端静音' : '已开启';
  $('#ccSumSecurity').textContent = r.privacy ? '隐私屏开启' : r.lockInput ? '键鼠已锁定' : r.clipboard ? '按默认' : '剪贴板关';
  $('#ccSumPeripheral').textContent = modeView ? '仅观看' : ({ remote: '远程鼠标', local: '本地鼠标', touch: '触控' }[r.mouseMode] || '远程鼠标');
  $('#ccSumTools').textContent = '文件 · 终端 · 端口';
  $('#ccSumMore').textContent = '2 项';
}

/* 控制中心 */
function openCC(sub) {
  const r = state.remote;
  r.ccOpen = true; closeModeMenu(); clearAutoHide();
  ccWrap().classList.add('is-open'); ccWrap().setAttribute('aria-hidden', 'false');
  ccTrigger().setAttribute('aria-expanded', 'true');
  renderSub(sub || r.activeSub || 'quality', false);
}
function closeCC(silent = false) {
  if (!state.remote.ccOpen) return;
  state.remote.ccOpen = false;
  ccWrap().classList.remove('is-open'); ccWrap().setAttribute('aria-hidden', 'true');
  ccTrigger().setAttribute('aria-expanded', 'false');
  if (!silent) resetAutoHide();
}

function renderSub(key, animate = true) {
  const r = state.remote;
  r.activeSub = key;
  $$('#ccMenu .cc-item[data-sub]').forEach((b) => {
    const on = b.dataset.sub === key;
    b.classList.toggle('is-active', on); b.classList.toggle('is-open', on);
  });
  const map = { display: subDisplay, quality: subQuality, sound: subSound, security: subSecurity, peripheral: subPeripheral, tools: subTools, more: subMore };
  $('#ccSubInner').innerHTML = (map[key] || subQuality)();
  const sub = $('#ccSub');
  const item = $(`#ccMenu .cc-item[data-sub="${key}"]`);
  if (item) sub.style.marginTop = Math.max(0, item.offsetTop - 6) + 'px';
  if (animate) {
    sub.classList.remove('is-switching'); void sub.offsetWidth; sub.classList.add('is-switching');
    setTimeout(() => sub.classList.remove('is-switching'), 230);
  }
}

function toggleLabel(key) { return ({ virtual: '虚拟屏', displayOff: '关闭被控显示器', sound: '声音传输', muteHost: '被控端静音', privacy: '隐私屏', lockInput: '锁定被控端键鼠', clipboard: '剪贴板同步', showNetwork: '显示网络状态', hideBall: '全屏隐藏会话胶囊' }[key] || key); }

function toggleRemoteFeature(key) {
  const r = state.remote;
  if (r.mode === 'view' && (key === 'lockInput' || key === 'sendShortcuts')) {
    toast('仅观看模式下不可用，切换为远程控制后再操作', 'warn', 2400); return false;
  }
  if (key === 'showNetwork') {
    r.showNetwork = !r.showNetwork; updateRemoteUI();
    toast(`网络状态已${r.showNetwork ? '显示' : '隐藏'}`, 'info', 1800); return true;
  }
  if (key === 'hideBall') {
    r.hideBall = !r.hideBall; updateRemoteUI();
    toast(r.hideBall ? '全屏时将隐藏左上角会话胶囊' : '全屏时保留会话胶囊', 'info', 2000); return true;
  }
  r[key] = !r[key];
  if (key === 'virtual') {
    DEVICE_FLAGS[r.deviceId].virtual = r.virtual;
    if (!r.virtual && r.monitor === 'virtual') r.monitor = 'main';
    toast(r.virtual ? '已创建虚拟屏 1 · 可在显示屏菜单切换' : '已移除虚拟屏 1' + (r.monitor === 'main' ? '，画面已回到显示屏 1' : ''), r.virtual ? 'success' : 'info');
  } else if (key === 'displayOff') {
    DEVICE_FLAGS[r.deviceId].displayOff = r.displayOff;
    toast(r.displayOff ? '已关闭被控端物理屏幕，远控画面与虚拟屏保持不变' : '已重新点亮被控端物理屏幕', r.displayOff ? 'warn' : 'success');
  } else if (key === 'sound') {
    toast(r.sound ? '声音传输已开启 · 信道 6' : '声音传输已关闭', r.sound ? 'success' : 'info', 2000);
  } else if (key === 'muteHost') {
    toast(r.muteHost ? '已将被控端本地静音，本机仍可收听' : '已取消被控端本地静音', 'info', 2000);
  } else if (key === 'privacy') {
    toast(r.privacy ? '隐私屏已开启（尽力而为）· 远端画面可能受影响，需在被控端本地解锁' : '隐私屏已关闭', r.privacy ? 'warn' : 'info', 3000);
  } else if (key === 'lockInput') {
    toast(r.lockInput ? '已锁定被控端键鼠 · 会话结束自动释放' : '已释放被控端键鼠', r.lockInput ? 'success' : 'info', 2200);
  } else if (key === 'clipboard') {
    toast(r.clipboard ? '剪贴板同步已开启 · 信道 3' : '剪贴板同步已关闭', 'info', 2200);
  } else {
    toast(`${toggleLabel(key)}已${r[key] ? '开启' : '关闭'}`, 'info', 1800);
  }
  if (state.view === 'remote') updateRemoteUI();
  return true;
}

const swHTML = (key, on, label) => `<button class="switch${on ? ' is-on' : ''}" data-cc-toggle="${key}" role="switch" aria-checked="${on}" aria-label="${label}"></button>`;

function subDisplay() {
  const r = state.remote;
  const d = DEVICES[r.deviceId];
  const virtualRow = r.virtual ? `<button class="sub-monitor${r.monitor === 'virtual' ? ' is-active' : ''}" data-monitor="virtual"><span class="sub-monitor-ico">${ico('virtual')}</span><div><b>虚拟屏 1</b><small>1920 × 1080 · 由 IddCx 虚拟显示驱动创建</small></div>${r.monitor === 'virtual' ? '<em>当前画面</em>' : ''}</button>` : '';
  return `<div class="cc-sub-head"><span class="cc-sub-title">显示屏与显示控制</span><span class="cc-sub-meta">${r.monitor === 'virtual' ? '虚拟屏 1' : '显示屏 1'}</span></div>
    <button class="sub-monitor${r.monitor === 'main' ? ' is-active' : ''}" data-monitor="main"><span class="sub-monitor-ico">${ico('monitor')}</span><div><b>显示屏 1</b><small>${esc(d.native)} · 物理显示器</small></div>${r.monitor === 'main' ? '<em>当前画面</em>' : ''}</button>
    ${virtualRow}
    <div style="height:6px"></div>
    <div class="sub-toggle"><div><b>虚拟屏</b><small>${r.virtual ? '虚拟屏 1 已创建，可在上方切换' : '创建独立虚拟显示屏，物理屏幕不受影响'}</small></div>${swHTML('virtual', r.virtual, '虚拟屏')}</div>
    <div class="sub-toggle"><div><b>关闭被控显示器</b><small>仅关闭物理屏幕，画面、虚拟屏与声音持续输出</small></div>${swHTML('displayOff', r.displayOff, '关闭被控显示器')}</div>
    <p class="sub-note">切换后由被控端对应显示器采集，分辨率与缩放状态随之更新；切换失败自动回退到原显示屏。</p>`;
}

function subQuality() {
  const r = state.remote;
  const res = remoteResInfo();
  const fourK = r.res === '4k' && r.monitor !== 'virtual';
  const resOptions = [['adaptive', '自适应'], ['1080p', '1920 × 1080'], ['1600p', '2560 × 1600'], ['4k', '3840 × 2160 (4K)']];
  const fpsDisabled = fourK;
  return `<div class="cc-sub-head"><span class="cc-sub-title">画质与显示</span><span class="cc-sub-meta">${esc(res.label)} · ${r.fps} fps</span></div>
    <div class="sub-label"><span>分辨率</span><span class="sub-val">被控端输出 · 临时模式</span></div>
    <div class="sub-grid-2">
      ${resOptions.map(([v, l]) => `<button class="sub-choice${r.res === v ? ' is-active' : ''}" data-res="${v}">${l}</button>`).join('')}
    </div>
    <div class="sub-label"><span>缩放</span><span class="sub-val">${ZOOM_LABEL[r.zoom]}</span></div>
    <div class="sub-seg">
      ${['fit', '100', '125', '150', '200'].map((v) => `<button class="${r.zoom === v ? 'is-active' : ''}" data-zoom="${v}">${ZOOM_LABEL[v]}</button>`).join('')}
    </div>
    <div class="sub-label"><span>帧率</span><span class="sub-val">${r.fps} fps</span></div>
    <div class="sub-seg">
      <button class="${r.fps === 30 ? 'is-active' : ''}" data-fps="30">30</button>
      <button class="${r.fps === 60 ? 'is-active' : ''}" data-fps="60">60</button>
      <button class="${r.fps === 120 ? 'is-active' : ''}" data-fps="120" ${fpsDisabled ? 'disabled' : ''}>120</button>
    </div>
    ${fourK ? `<p class="sub-note" style="color:#9a6b00">4K 分辨率下最高支持 60 fps，120 fps 已禁用。</p>` : ''}
    <div class="sub-label"><span>画质模式</span><span class="sub-val">本次会话生效</span></div>
    <div class="sub-seg">
      ${[['auto', '自动'], ['smooth', '流畅'], ['hd', '高清'], ['true', '真彩']].map(([v, l]) => `<button class="${r.quality === v ? 'is-active' : ''}" data-quality="${v}">${l}</button>`).join('')}
    </div>
    <div class="sub-footer"><button class="link-btn" data-cc-link="settings">全部显示设置 ${ico('arrow-right')}</button><span>本次会话生效</span></div>`;
}

function subSound() {
  const r = state.remote;
  return `<div class="cc-sub-head"><span class="cc-sub-title">声音</span><span class="cc-sub-meta">信道 6 · PCM 48kHz</span></div>
    <div class="sub-label"><span>被控端输出</span><span class="sub-val">约 20ms 分帧</span></div>
    <div class="sub-toggle"><div><b>声音传输</b><small>把被控端系统声音实时传到本机（WASAPI 采集）</small></div>${swHTML('sound', r.sound, '声音传输')}</div>
    <div class="sub-toggle"><div><b>被控端静音</b><small>仅在被控端本地静音，不影响本机收听；会话结束自动还原</small></div>${swHTML('muteHost', r.muteHost, '被控端静音')}</div>
    <p class="sub-note">音频经 ARQ 信道 6 传输，需被控端开启「允许音频采集」；关闭声音传输不影响画面与输入。</p>`;
}

function subSecurity() {
  const r = state.remote; const view = r.mode === 'view';
  return `<div class="cc-sub-head"><span class="cc-sub-title">安全</span><span class="cc-sub-meta">本次会话</span></div>
    ${view ? `<div class="sub-view-note">${ico('eye')}<span>仅观看模式下控制类安全项不可用；可切换为「远程控制」后操作。</span></div>` : ''}
    <div class="sub-toggle ${view ? 'sub-disabled' : ''}"><div><b>隐私屏</b><small>尽力而为：锁定被控端工作站或关闭显示器；无法远程自动解锁</small></div>${swHTML('privacy', r.privacy, '隐私屏')}</div>
    <div class="sub-toggle ${view ? 'sub-disabled' : ''}"><div><b>锁定被控端键鼠</b><small>忽略本机键鼠输入；心跳中断或会话结束自动释放</small></div>${swHTML('lockInput', r.lockInput, '锁定被控端键鼠')}</div>
    <div class="sub-toggle"><div><b>剪贴板同步</b><small>双向同步文本与 PNG（≤1MiB / ≤8MiB），不落盘、不记日志</small></div>${swHTML('clipboard', r.clipboard, '剪贴板同步')}</div>
    ${r.privacy ? `<div class="sub-warn">${ico('warning')}<span>隐私屏开启后被控端画面可能变黑，需要本地解锁；请确认对方可以配合恢复。</span></div>` : ''}
    <p class="sub-note">隐私屏为尽力而为策略；剪贴板同步受被控端 Off / Ask / Allow 策略约束，登录或安全桌面下隔离。</p>`;
}

function subPeripheral() {
  const r = state.remote; const view = r.mode === 'view';
  return `<div class="cc-sub-head"><span class="cc-sub-title">外设</span><span class="cc-sub-meta">信道 2 · SendInput</span></div>
    ${view ? `<div class="sub-view-note">${ico('eye')}<span>仅观看模式下键鼠注入已暂停；切换为远程控制后可操作。</span></div>` : ''}
    <div class="sub-toggle ${view ? 'sub-disabled' : ''}"><div><b>发送快捷键到被控端</b><small>Ctrl / Alt / Win 组合键直接传给被控端；关闭后仅发送普通字符与 Shift</small></div>${swHTML('sendShortcuts', r.sendShortcuts, '发送快捷键到被控端')}</div>
    <div class="sub-label"><span>鼠标模式</span><span class="sub-val">${view ? '只读' : '控制模式下生效'}</span></div>
    <div class="sub-seg ${view ? 'sub-disabled' : ''}">
      <button class="${r.mouseMode === 'remote' ? 'is-active' : ''}" data-mouse="remote">远程</button>
      <button class="${r.mouseMode === 'local' ? 'is-active' : ''}" data-mouse="local">本地</button>
      <button class="${r.mouseMode === 'touch' ? 'is-active' : ''}" data-mouse="touch">触控</button>
    </div>
    <p class="sub-note">远程：事件直接注入被控端；本地：暂停注入并释放按键；触控：单指触摸映射为左键按下 / 拖动 / 抬起。</p>
    <div class="sub-link-row"><button class="link-btn" data-cc-link="shortcuts">快捷键说明 ${ico('arrow-right')}</button><span class="sub-val">Ctrl+Alt+Del 由被控端服务发送</span></div>`;
}

function subTools() {
  return `<div class="cc-sub-head"><span class="cc-sub-title">工具</span><span class="cc-sub-meta">经 ARQ 加密信道</span></div>
    <button class="sub-tool" data-tool="files"><span class="sub-tool-ico">${ico('folder')}</span><div><b>文件传输</b><small>双栏浏览 · 断点续传 · 覆盖确认</small></div><span class="ch-tag">信道 5</span></button>
    <button class="sub-tool" data-tool="terminal"><span class="sub-tool-ico">${ico('terminal')}</span><div><b>远程命令行</b><small>PowerShell / cmd · Off/Ask/Allow 准入</small></div><span class="ch-tag">信道 4</span></button>
    <button class="sub-tool" data-tool="ports"><span class="sub-tool-ico">${ico('port')}</span><div><b>端口映射</b><small>本机 TCP → 加密隧道 → 被控端目标</small></div><span class="ch-tag">信道 7</span></button>
    <button class="sub-tool" data-tool="screenshot"><span class="sub-tool-ico">${ico('camera')}</span><div><b>截取远程屏幕</b><small>保存当前解码帧为 PNG</small></div><kbd class="ch-tag" style="font-family:var(--font-mono)">Ctrl+Alt+S</kbd></button>
    <p class="sub-note">工具面板在远控窗口内以工作台形式打开；关闭工作台不会结束远控会话。</p>`;
}

function subMore() {
  const r = state.remote;
  return `<div class="cc-sub-head"><span class="cc-sub-title">更多</span><span class="cc-sub-meta">界面与状态</span></div>
    <div class="sub-toggle"><div><b>显示网络状态</b><small>在左下角显示链路、延迟、码率与帧率</small></div>${swHTML('showNetwork', r.showNetwork, '显示网络状态')}</div>
    <div class="sub-toggle"><div><b>全屏状态隐藏悬浮球</b><small>全屏时收起左上角会话胶囊，仅保留顶部唤出热区</small></div>${swHTML('hideBall', r.hideBall, '全屏状态隐藏悬浮球')}</div>
    <p class="sub-note">结束远控后，被控端会自动恢复物理屏幕与输入状态；工具栏「固定」可关闭 2.2 秒自动隐藏。</p>`;
}

function handleCCSubClick(e) {
  const btn = e.target.closest('button'); if (!btn) return;
  const r = state.remote; const view = r.mode === 'view';

  if (btn.dataset.monitor) {
    r.monitor = btn.dataset.monitor === 'virtual' ? 'virtual' : 'main';
    updateRemoteUI(); renderSub('display', false);
    toast(r.monitor === 'virtual' ? '已切换到虚拟屏 1 · 1920 × 1080' : '已切换到显示屏 1', 'info', 2000);
    return;
  }
  if (btn.dataset.ccToggle) {
    const ok = toggleRemoteFeature(btn.dataset.ccToggle);
    if (ok) { renderSub(r.activeSub, false); if (r.activeSub === 'security' || r.activeSub === 'peripheral') updateRemoteUI(); }
    return;
  }
  if (btn.dataset.res) {
    const v = btn.dataset.res; r.res = v;
    if (v === '4k' && r.fps === 120) { r.fps = 60; toast('4K 分辨率下最高 60 fps，帧率已自动调整为 60 fps', 'warn', 2800); }
    updateRemoteUI(); renderSub('quality', false);
    toast(`分辨率已切换为 ${RES_LABEL[v]} · 下一关键帧生效`, 'info', 2000);
    return;
  }
  if (btn.dataset.zoom) {
    r.zoom = btn.dataset.zoom; updateRemoteUI(); renderSub('quality', false);
    toast(`缩放：${ZOOM_LABEL[r.zoom]}${r.zoom === 'fit' ? ' · 仅本机适应窗口' : ' · 被控端缩放档位，会话结束还原'}`, 'info', 2000);
    return;
  }
  if (btn.dataset.fps) {
    if (btn.disabled) return;
    r.fps = Number(btn.dataset.fps); updateRemoteUI(); renderSub('quality', false);
    toast(`帧率上限：${r.fps} fps`, 'info', 1800);
    return;
  }
  if (btn.dataset.quality) {
    r.quality = btn.dataset.quality; updateRemoteUI(); renderSub('quality', false);
    toast(`画质模式：${QUALITY_LABEL[r.quality]}`, 'info', 1800);
    return;
  }
  if (btn.dataset.mouse) {
    if (view) { toast('仅观看模式下不可用，切换为远程控制后再操作', 'warn', 2200); return; }
    r.mouseMode = btn.dataset.mouse; updateRemoteUI(); renderSub('peripheral', false);
    toast(`鼠标模式：${{ remote: '远程', local: '本地', touch: '触控' }[r.mouseMode]}`, 'info', 1800);
    return;
  }
  if (btn.dataset.ccLink) {
    if (btn.dataset.ccLink === 'settings') { closeCC(true); navigate('settings/display'); toast('已打开显示设置', 'info', 1800); }
    else if (btn.dataset.ccLink === 'shortcuts') openShortcutsModal();
    return;
  }
  if (btn.dataset.tool) {
    const t = btn.dataset.tool;
    if (t === 'screenshot') { toast('已截取当前画面并保存为 PNG（原型演示）', 'success', 2200); return; }
    if (['files', 'terminal', 'ports'].includes(t)) navigate(`remote/${t}`);
  }
}

function openModeMenu() {
  const menu = $('#modeMenu');
  if (state.remote.ccOpen) closeCC(true);
  menu.classList.add('is-open'); menu.setAttribute('aria-hidden', 'false');
  $('#sessionModeBtn').setAttribute('aria-expanded', 'true');
  clearAutoHide();
}
function closeModeMenu() {
  const menu = $('#modeMenu');
  if (!menu.classList.contains('is-open')) return;
  menu.classList.remove('is-open'); menu.setAttribute('aria-hidden', 'true');
  $('#sessionModeBtn').setAttribute('aria-expanded', 'false');
}
function setRemoteMode(mode) {
  const r = state.remote;
  closeModeMenu();
  if (r.mode === mode) return;
  r.mode = mode === 'view' ? 'view' : 'control';
  updateRemoteUI();
  if (r.ccOpen) renderSub(r.activeSub, false);
  toast(r.mode === 'view' ? '已切换为仅观看 · 键鼠输入已暂停' : '已切换为远程控制 · 点击画面捕获键鼠', r.mode === 'view' ? 'info' : 'success', 2200);
  resetAutoHide();
}

function setPinned(pinned) {
  const r = state.remote; r.pinned = pinned;
  updateRemoteUI();
  if (pinned) { clearAutoHide(); remoteEl().classList.remove('chrome-hidden'); toast('工具栏已固定 · 不再自动隐藏', 'info', 1800); }
  else { resetAutoHide(); toast('工具栏将在 2.2 秒无操作后自动隐藏 · 移至顶部唤出', 'info', 2400); }
}

async function toggleFullscreen() {
  const app = $('#appWindow');
  try {
    if (!document.fullscreenElement) { await app.requestFullscreen(); }
    else { await document.exitFullscreen(); }
  } catch (_) {
    toast('浏览器未允许全屏（原型）；客户端调用系统全屏', 'info', 2200);
  }
}

function bindRemote() {
  const view = remoteEl();

  $('#sessionModeBtn').addEventListener('click', (e) => {
    e.stopPropagation();
    if ($('#modeMenu').classList.contains('is-open')) { closeModeMenu(); resetAutoHide(); } else openModeMenu();
  });
  $('#modeMenu').addEventListener('click', (e) => {
    const b = e.target.closest('[data-remote-mode]'); if (!b) return;
    setRemoteMode(b.dataset.remoteMode);
  });
  $('#sessionDisconnectBtn').addEventListener('click', endRemote);

  // 顶部
  $('#btnControlCenter').addEventListener('click', (e) => {
    e.stopPropagation();
    if (state.remote.ccOpen) closeCC(); else openCC(state.remote.activeSub || 'quality');
  });
  $('#ccMenu').addEventListener('click', (e) => {
    const item = e.target.closest('.cc-item'); if (!item) return;
    if (item.dataset.sub) { renderSub(item.dataset.sub, true); return; }
    const act = item.dataset.ccAction;
    if (act === 'fullscreen') { closeCC(true); toggleFullscreen(); resetAutoHide(); }
    else if (act === 'exit') endRemote();
  });
  $('#ccSub').addEventListener('click', handleCCSubClick);

  $('#rtBtnFiles').addEventListener('click', () => navigate('remote/files'));
  $('#rtBtnTerminal').addEventListener('click', () => navigate('remote/terminal'));
  $('#rtBtnVirtual').addEventListener('click', () => { toggleRemoteFeature('virtual'); if (state.remote.ccOpen) renderSub(state.remote.activeSub, false); });
  $('#rtBtnDisplayOff').addEventListener('click', () => { toggleRemoteFeature('displayOff'); if (state.remote.ccOpen) renderSub(state.remote.activeSub, false); });
  $('#rtBtnQuality').addEventListener('click', (e) => {
    e.stopPropagation();
    if (state.remote.ccOpen && state.remote.activeSub === 'quality') closeCC(); else openCC('quality');
  });
  $('#rtBtnPin').addEventListener('click', () => setPinned(!state.remote.pinned));
  $('#rtBtnFull').addEventListener('click', () => { toggleFullscreen(); });
  $('#rtBtnMin').addEventListener('click', () => toast('已最小化到托盘 · 会话保持（原型）', 'info', 2000));
  $('#rtBtnClose').addEventListener('click', endRemote);
  $('#btnCancelConnecting').addEventListener('click', cancelConnecting);

  // 自动隐藏 / 唤出
  view.addEventListener('mousemove', (e) => {
    const r = state.remote;
    if (state.view !== 'remote' || !r.connected || r.overlay || r.connecting || r.ending) return;
    const rect = view.getBoundingClientRect();
    if (view.classList.contains('chrome-hidden')) {
      if (e.clientY - rect.top <= 30) revealRemoteChrome();
    } else {
      resetAutoHide();
    }
  });
  $('#remoteReveal').addEventListener('mouseenter', () => { if (state.remote.connected) revealRemoteChrome(); });
  $('#remoteReveal').addEventListener('click', revealRemoteChrome);

  // 点击空白关闭控制中心 / 模式菜单
  view.addEventListener('click', (e) => {
    if (!e.target.closest('#ccWrap') && !e.target.closest('#btnControlCenter') && !e.target.closest('#rtBtnQuality')) {
      if (state.remote.ccOpen) closeCC();
    }
    if (!e.target.closest('#modeMenu') && !e.target.closest('#sessionModeBtn')) {
      if ($('#modeMenu').classList.contains('is-open')) { closeModeMenu(); resetAutoHide(); }
    }
  });

  document.addEventListener('fullscreenchange', () => {
    state.remote.fullscreen = !!document.fullscreenElement;
    updateRemoteUI();
  });

  // 工作台关闭 / 遮罩
  $$('.workbench-layer').forEach((layer) => {
    layer.addEventListener('click', (e) => {
      if (e.target === layer || e.target.closest('[data-close-panel]')) navigate('remote');
    });
  });

  bindFilesPanel();
  bindPortsPanel();
  bindTerminal();
}

/* ==========================================================================
   工作台：同步打开/关闭
   ========================================================================== */
function syncOverlay(target) {
  const layers = { files: $('#wbFiles'), ports: $('#wbPorts'), terminal: $('#wbTerminal') };
  Object.entries(layers).forEach(([k, el]) => {
    const open = k === target;
    el.classList.toggle('is-open', open);
    el.setAttribute('aria-hidden', String(!open));
  });
  state.remote.overlay = target;
  clearAutoHide();
  closeCC(true); closeModeMenu();
  if (target === 'files') { renderFileLists(); renderQueue(); }
  else if (target === 'ports') { resetPortForm(); renderPorts(); }
  else if (target === 'terminal') {
    initTerminal();
    setTimeout(() => { const inp = $('#termInput'); if (inp) inp.focus({ preventScroll: true }); scrollTermBottom(); }, 80);
  }
  if (!target) resetAutoHide();
}

/* ------------------------------ 文件传输 ------------------------------ */
function defaultFilesState() {
  return {
    remotePath: '文档 › 项目资料',
    localPath: '下载 › P2PRemote',
    activePane: 'local',
    selected: { remote: null, local: '发布说明_v2.md' },
    remote: [
      { name: '文档', type: 'folder', size: '—', time: '昨天 18:20' },
      { name: '下载', type: 'folder', size: '—', time: '今天 09:12' },
      { name: '项目资料', type: 'folder', size: '—', time: '今天 10:05' },
      { name: '设计规范_v2.pdf', type: 'pdf', size: '4.8 MB', time: '今天 09:40' },
      { name: '架构图.png', type: 'image', size: '1.2 MB', time: '昨天 16:32' },
      { name: '会议纪要.docx', type: 'doc', size: '86 KB', time: '12-30 15:08' },
      { name: '发布计划.md', type: 'doc', size: '18 KB', time: '12-29 11:45' },
    ],
    local: [
      { name: '发布说明_v2.md', type: 'doc', size: '12 KB', time: '今天 10:24' },
      { name: '设计规范_v2.pdf', type: 'pdf', size: '4.8 MB', time: '今天 09:40' },
      { name: 'P2PRemote_0.3.0_x64.exe', type: 'exe', size: '86.4 MB', time: '昨天 21:16' },
      { name: '截图_2026-12-26.zip', type: 'zip', size: '24.8 MB', time: '昨天 20:02' },
      { name: '项目资料', type: 'folder', size: '—', time: '12-28 14:20' },
      { name: '交付清单.md', type: 'doc', size: '6 KB', time: '12-27 17:40' },
    ],
    queue: [
      { id: 'q-seed-1', name: '设计规范_v2.pdf', type: 'pdf', dir: 'upload', target: '被控端 · 文档 / 项目资料', progress: 38, rate: 0.34, status: 'transferring', size: '4.8 MB' },
      { id: 'q-seed-2', name: '截图_2026-12-26.zip', type: 'zip', dir: 'download', target: '本机 · 下载 / P2PRemote', progress: 100, rate: 0, status: 'done', size: '24.8 MB' },
    ],
    seq: 3,
  };
}

function fileIcon(type) {
  return ({ folder: 'folder', doc: 'file-text', pdf: 'file-text', image: 'image', zip: 'archive', exe: 'floppy' }[type] || 'file');
}
function fileIcoClass(type) { return ({ folder: 'file-ico--folder', doc: 'file-ico--doc', pdf: 'file-ico--doc', image: 'file-ico--img', zip: 'file-ico--zip', exe: 'file-ico--exe' }[type] || ''); }

function renderFileLists() {
  const f = state.files || (state.files = defaultFilesState());
  const rowHTML = (file, pane, idx) => {
    const selected = f.selected[pane] === file.name;
    const isFolder = file.type === 'folder';
    return `<li class="file-row${selected ? ' is-selected' : ''}" data-pane="${pane}" data-name="${esc(file.name)}" data-idx="${idx}">
      <span class="file-check">${ico('check')}</span>
      <span class="file-name"><span class="file-ico ${fileIcoClass(file.type)}">${ico(fileIcon(file.type))}</span><span>${esc(file.name)}</span></span>
      <span class="file-size">${esc(file.size)}</span>
      <span class="file-time">${esc(isFolder ? file.time : file.time)}</span>
    </li>`;
  };
  $('#remoteFileList').innerHTML = f.remote.map((x, i) => rowHTML(x, 'remote', i)).join('');
  $('#localFileList').innerHTML = f.local.map((x, i) => rowHTML(x, 'local', i)).join('');
  $('#remoteFileCount').textContent = `${f.remote.length} 项`;
  $('#localFileCount').textContent = `${f.local.length} 项`;
  updateFileActions();
}

function updateFileActions() {
  const f = state.files;
  $('#btnUploadFile').disabled = !f.selected.local;
  $('#btnDownloadFile').disabled = !f.selected.remote;
}

function bindFilesPanel() {
  const paneClick = (e) => {
    const row = e.target.closest('.file-row'); if (!row) return;
    const f = state.files; const pane = row.dataset.pane; const name = row.dataset.name;
    f.selected[pane] = f.selected[pane] === name ? null : name;
    f.activePane = pane;
    renderFileLists();
  };
  $('#remoteFileList').addEventListener('click', paneClick);
  $('#localFileList').addEventListener('click', paneClick);

  $('#btnUploadFile').addEventListener('click', () => startTransfer('upload'));
  $('#btnDownloadFile').addEventListener('click', () => startTransfer('download'));

  $('#btnClearDone').addEventListener('click', () => {
    const f = state.files; f.queue = f.queue.filter((q) => q.status !== 'done');
    renderQueue(); toast('已清除完成的传输记录', 'info', 1800);
  });
  $('#btnPauseAll').addEventListener('click', () => {
    const f = state.files;
    const active = f.queue.filter((q) => q.status === 'transferring');
    if (active.length) {
      active.forEach((q) => { q.status = 'paused'; });
      toast('已暂停全部传输', 'info', 1800);
    } else {
      f.queue.filter((q) => q.status === 'paused').forEach((q) => { q.status = 'transferring'; });
      toast('已继续全部传输', 'info', 1800);
    }
    renderQueue();
  });

  $('#queueList').addEventListener('click', (e) => {
    const btn = e.target.closest('button'); if (!btn) return;
    const li = btn.closest('.queue-item'); if (!li) return;
    const item = state.files.queue.find((q) => q.id === li.dataset.id); if (!item) return;
    if (btn.hasAttribute('data-q-pause')) {
      if (item.status === 'done') return;
      item.status = item.status === 'paused' ? 'transferring' : 'paused';
      renderQueue();
    } else if (btn.hasAttribute('data-q-cancel')) {
      state.files.queue = state.files.queue.filter((q) => q.id !== item.id);
      renderQueue(); toast('已取消传输', 'info', 1600);
    }
  });
}

function startTransfer(dir) {
  const f = state.files;
  const name = dir === 'upload' ? f.selected.local : f.selected.remote;
  if (!name) return;
  const list = dir === 'upload' ? f.local : f.remote;
  const targetList = dir === 'upload' ? f.remote : f.local;
  const file = list.find((x) => x.name === name); if (!file || file.type === 'folder') {
    if (file && file.type === 'folder') toast('目录传输暂未在原型中模拟（正式版支持文件夹递归）', 'info', 2200);
    return;
  }
  const exists = targetList.some((x) => x.name === name);
  const proceed = () => addTransfer(dir, file);
  if (exists) {
    const where = dir === 'upload' ? '被控端' : '本机';
    showConfirm({
      title: '覆盖已存在的文件？',
      desc: `${where}目录中已存在同名文件「${name}」。继续将覆盖原有内容，覆盖过程支持断点续传。`,
      detail: `源文件：${file.size} · ${file.time}`,
      confirmText: dir === 'upload' ? '覆盖并上传' : '覆盖并下载',
      tone: 'warn', icon: 'warning', onConfirm: proceed,
    });
  } else proceed();
}

function addTransfer(dir, file) {
  const f = state.files;
  const item = {
    id: 'q-' + (f.seq++), name: file.name, type: file.type, dir,
    target: dir === 'upload' ? `被控端 · ${f.remotePath.replace(' › ', ' / ')}` : `本机 · ${f.localPath.replace(' › ', ' / ')}`,
    progress: 0, rate: 1.45, status: 'transferring', size: file.size,
  };
  f.queue.unshift(item);
  renderQueue();
  toast(dir === 'upload' ? `开始上传：${file.name}` : `开始下载：${file.name}`, 'info', 1800);
}

let queueTick = null;
function queueTickFn() {
  const f = state.files; if (!f || !state.remote.overlay) return;
  let changed = false; let completed = null;
  f.queue.forEach((q) => {
    if (q.status !== 'transferring') return;
    q.progress = Math.min(100, q.progress + q.rate);
    changed = true;
    if (q.progress >= 100) {
      q.status = 'done'; q.progress = 100; completed = q;
    }
  });
  if (!changed) return;
  if (completed) {
    // 完成后写入目标列表（若不存在）
    const f2 = state.files;
    const targetList = completed.dir === 'upload' ? f2.remote : f2.local;
    if (!targetList.some((x) => x.name === completed.name)) {
      const srcList = completed.dir === 'upload' ? f2.local : f2.remote;
      const src = srcList.find((x) => x.name === completed.name);
      targetList.unshift({ name: completed.name, type: completed.type, size: src ? src.size : completed.size, time: '刚刚' });
    }
    renderQueue();
    renderFileLists();
    if (state.view === 'remote' && state.remote.overlay === 'files') toast(`传输完成 · ${completed.name}`, 'success', 2200);
    return;
  }
  // 只更新动态字段，避免每 tick 重建 DOM
  f.queue.forEach((q) => {
    const li = $(`.queue-item[data-id="${q.id}"]`);
    if (!li) return;
    const bar = $('.q-progress i', li); if (bar) bar.style.width = q.progress.toFixed(1) + '%';
    const statB = $('.q-stat b', li); if (statB) statB.textContent = `${Math.floor(q.progress)}%`;
  });
  updateQueueSummary();
}

function renderQueue() {
  const f = state.files; if (!f) return;
  const list = $('#queueList');
  $('#queueCount').textContent = String(f.queue.length);
  if (!f.queue.length) {
    list.innerHTML = `<li class="queue-empty">${ico('swap')}暂无传输任务 · 选择文件后点击中间箭头开始传输</li>`;
  } else {
    list.innerHTML = f.queue.map((q) => {
      const st = q.status;
      const icon = q.dir === 'upload' ? 'arrow-up' : 'arrow-down';
      const statMain = st === 'done' ? '已完成' : st === 'paused' ? '已暂停' : `${Math.floor(q.progress)}%`;
      const statSub = st === 'done' ? `${q.size} · 校验通过` : st === 'paused' ? `${Math.floor(q.progress)}% · 已暂停` : `${q.dir === 'upload' ? '↑' : '↓'} ${q.rate >= 1 ? '9.6' : '6.8'} MB/s · 剩余 ${Math.max(1, Math.ceil((100 - q.progress) / (q.rate * 5.5)))} 秒`;
      return `<li class="queue-item is-${st}" data-id="${q.id}">
        <span class="q-ico q-ico--${q.dir}">${ico(icon)}</span>
        <div class="q-main">
          <div class="q-line"><b>${esc(q.name)}</b><span class="q-dir">${q.dir === 'upload' ? '↑' : '↓'} ${esc(q.target)}</span></div>
          <div class="q-progress"><i style="width:${q.progress}%"></i></div>
        </div>
        <span class="q-stat"><b>${statMain}</b><small>${statSub}</small></span>
        <div class="q-btns">
          <button class="q-btn" data-q-pause aria-label="${st === 'paused' ? '继续' : '暂停'}">${ico(st === 'paused' ? 'play' : 'pause')}</button>
          <button class="q-btn" data-q-cancel aria-label="取消">${ico('close')}</button>
        </div>
      </li>`;
    }).join('');
  }
  const hasActive = f.queue.some((q) => q.status === 'transferring');
  const hasPaused = f.queue.some((q) => q.status === 'paused');
  $('#btnPauseAll').textContent = hasActive ? '全部暂停' : hasPaused ? '全部继续' : '全部暂停';
  $('#btnPauseAll').disabled = !hasActive && !hasPaused;
  $('#btnClearDone').disabled = !f.queue.some((q) => q.status === 'done');
  updateQueueSummary();
}

function updateQueueSummary() {
  const f = state.files; if (!f) return;
  const active = f.queue.filter((q) => q.status === 'transferring');
  const paused = f.queue.filter((q) => q.status === 'paused');
  const done = f.queue.filter((q) => q.status === 'done');
  let text;
  if (active.length) {
    const dir = active[0].dir === 'upload' ? '↑' : '↓';
    text = `${active.length} 个任务进行中 · ${dir} 6.8 MB/s`;
  } else if (paused.length) text = `${paused.length} 个任务已暂停`;
  else if (done.length) text = `${done.length} 个任务已完成`;
  else text = '暂无任务';
  $('#queueSummary').textContent = text;
}

/* ------------------------------ 端口映射 ------------------------------ */
function defaultPortsState() {
  return [
    { id: 'p1', localPort: '3389', targetHost: '127.0.0.1', targetPort: '3389', status: 'active', traffic: '1.4 MB' },
    { id: 'p2', localPort: '8080', targetHost: '127.0.0.1', targetPort: '80', status: 'active', traffic: '396 KB' },
    { id: 'p3', localPort: '3306', targetHost: '127.0.0.1', targetPort: '3306', status: 'stopped', traffic: '0 B' },
  ];
}
function renderPorts() {
  const ports = state.ports || (state.ports = defaultPortsState());
  const host = $('#portList');
  if (!ports.length) {
    host.innerHTML = `<li class="port-empty">${ico('port')}还没有端口映射 · 填写上方目标端口即可建立第一条隧道</li>`;
  } else {
    host.innerHTML = ports.map((p, i) => {
      const stText = p.status === 'active' ? '监听中' : p.status === 'connecting' ? '建立隧道中…' : '已停止';
      const dot = p.status === 'active' ? '<i class="dot online"></i>' : p.status === 'connecting' ? '<span class="spinner"></span>' : '<i class="dot"></i>';
      return `<li class="port-item${p.entering ? ' is-entering' : ''}" data-id="${p.id}">
        <span class="port-addr">${ico('port')}127.0.0.1:${esc(p.localPort)}</span>
        <span class="port-target"><i>→</i>${esc(p.targetHost)}:${esc(p.targetPort)}</span>
        <span class="port-status is-${p.status}">${dot}${stText}</span>
        <span class="port-traffic">${esc(p.traffic)}</span>
        <div class="port-actions">
          <button class="switch${p.status !== 'stopped' ? ' is-on' : ''}" data-port-toggle="${p.id}" role="switch" aria-checked="${p.status !== 'stopped'}" aria-label="启用映射 ${esc(p.localPort)}"></button>
          <button class="port-del" data-port-del="${p.id}" aria-label="移除映射">${ico('trash')}</button>
        </div>
      </li>`;
    }).join('');
  }
  ports.forEach((p) => { p.entering = false; });
  updatePortSummary();
}
function updatePortSummary() {
  const ports = state.ports || [];
  $('#portActiveCount').textContent = String(ports.filter((p) => p.status === 'active').length);
  $('#portTotalCount').textContent = String(ports.length);
}

function resetPortForm() {
  $('#portFormError').textContent = '';
  $('#newLocalPort').value = ''; $('#newTargetHost').value = '127.0.0.1'; $('#newTargetPort').value = '';
  $$('#portForm .endpoint-box').forEach((b) => b.classList.remove('has-error'));
}
function portFormError(msg, box) {
  $('#portFormError').textContent = msg;
  if (box) { box.classList.add('has-error'); const inp = $('input', box); if (inp) inp.focus(); }
}

function bindPortsPanel() {
  const form = $('#portForm');
  form.addEventListener('input', (e) => {
    const box = e.target.closest('.endpoint-box'); if (box) box.classList.remove('has-error');
    $('#portFormError').textContent = e.target.id === 'newTargetHost' ? '' : $('#portFormError').textContent;
  });
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    const ports = state.ports || (state.ports = defaultPortsState());
    const localInput = $('#newLocalPort'); const targetInput = $('#newTargetPort'); const hostInput = $('#newTargetHost');
    const localBox = localInput.closest('.endpoint-box'); const targetBox = targetInput.closest('.endpoint-box');
    const localRaw = localInput.value.trim(); const targetRaw = targetInput.value.trim(); const host = hostInput.value.trim() || '127.0.0.1';
    $('#portFormError').textContent = ''; $$('#portForm .endpoint-box').forEach((b) => b.classList.remove('has-error'));
    if (ports.length >= 16) { portFormError('本会话最多 16 条端口映射，请先移除不用的映射'); return; }
    if (!/^\d{1,5}$/.test(targetRaw) || Number(targetRaw) < 1 || Number(targetRaw) > 65535) { portFormError('请输入 1–65535 之间的目标端口，例如 3389', targetBox); return; }
    if (!['127.0.0.1', 'localhost'].includes(host)) {
      portFormError('默认仅允许回环目标；非回环地址需先在「设置 → 被控与安全」授权白名单', targetBox); return;
    }
    let localPort = localRaw;
    if (!localPort) {
      let n = 3390;
      while (ports.some((p) => p.localPort === String(n))) n++;
      localPort = String(n);
    } else if (!/^\d{1,5}$/.test(localPort) || Number(localPort) < 1024 || Number(localPort) > 65535) {
      portFormError('本机监听端口需在 1024–65535 之间，留空会自动分配', localBox); return;
    }
    if (ports.some((p) => p.localPort === localPort)) { portFormError(`本机端口 ${localPort} 已被现有映射占用，请更换端口或留空自动分配`, localBox); return; }

    const targetPort = targetRaw;
    const id = 'p-' + Date.now();
    const item = { id, localPort, targetHost: host, targetPort, status: 'connecting', traffic: '0 B', entering: true };
    ports.unshift(item);
    resetPortForm(); renderPorts();
    toast('正在建立加密隧道…', 'info', 1200);
    setTimeout(() => {
      const cur = (state.ports || []).find((p) => p.id === id);
      if (!cur) return;
      cur.status = 'active';
      if (state.view === 'remote' && state.remote.overlay === 'ports') {
        renderPorts();
        toast(`映射已建立 · 127.0.0.1:${localPort} → ${host}:${targetPort}`, 'success', 2400);
      }
    }, 820);
  });

  $('#portList').addEventListener('click', (e) => {
    const ports = state.ports || [];
    const toggle = e.target.closest('[data-port-toggle]');
    const del = e.target.closest('[data-port-del]');
    if (toggle) {
      const p = ports.find((x) => x.id === toggle.dataset.portToggle); if (!p || p.status === 'connecting') return;
      if (p.status === 'active') {
        p.status = 'stopped'; p.traffic = '0 B';
        renderPorts(); toast(`已停止映射 · 127.0.0.1:${p.localPort}`, 'info', 1800);
      } else {
        p.status = 'connecting'; p.entering = true;
        renderPorts(); toast('正在重新建立隧道…', 'info', 1400);
        setTimeout(() => {
          const cur = (state.ports || []).find((x) => x.id === p.id); if (!cur) return;
          cur.status = 'active';
          if (state.view === 'remote' && state.remote.overlay === 'ports') { renderPorts(); toast(`映射已恢复 · 127.0.0.1:${cur.localPort}`, 'success', 2000); }
        }, 760);
      }
    } else if (del) {
      const p = ports.find((x) => x.id === del.dataset.portDel); if (!p) return;
      state.ports = ports.filter((x) => x.id !== p.id);
      renderPorts(); toast(`已移除映射 · 127.0.0.1:${p.localPort}`, 'info', 1800);
    }
  });

  $('#linkPortSettings').addEventListener('click', () => { navigate('settings/security'); toast('已打开端口映射设置', 'info', 1800); });
}

/* ------------------------------ 远程命令行 ------------------------------ */
const TERM_INITIAL = [
  `<span class="term-muted">Windows PowerShell 7.4.1 · P2PRemote Remote Shell</span>`,
  `<span class="term-muted">版权所有 (C) Microsoft Corporation. 保留所有权利。</span>`,
  ``,
  `<span class="term-p">PS</span> <span class="term-path">C:\\Users\\LaoFei&gt;</span> <span class="term-cmd">hostname</span>`,
  `HOME-PC`,
  `<span class="term-p">PS</span> <span class="term-path">C:\\Users\\LaoFei&gt;</span> <span class="term-cmd">whoami</span>`,
  `home-pc\\laofei`,
  `<span class="term-p">PS</span> <span class="term-path">C:\\Users\\LaoFei&gt;</span> <span class="term-cmd">Get-Date -Format "yyyy-MM-dd HH:mm:ss"</span>`,
  `2027-01-02 21:08:36`,
];

function initTerminal() {
  if (state.term.initialized) return;
  state.term.initialized = true;
  $('#termOutput').innerHTML = TERM_INITIAL.map((l) => `<div class="term-line">${l || '&nbsp;'}</div>`).join('');
  scrollTermBottom();
}
function scrollTermBottom() {
  const out = $('#termOutput'); if (out) out.scrollTop = out.scrollHeight;
}
function appendTerm(html) {
  const out = $('#termOutput');
  out.insertAdjacentHTML('beforeend', `<div class="term-line">${html}</div>`);
  scrollTermBottom();
}
function termPromptHTML(cmd) {
  return `<span class="term-p">PS</span> <span class="term-path">C:\\Users\\LaoFei&gt;</span> <span class="term-cmd">${esc(cmd)}</span>`;
}
function termOutputFor(cmd) {
  const c = cmd.trim();
  if (/^(cls|clear)$/i.test(c)) return { clear: true };
  if (/^hostname$/i.test(c)) return { html: ['HOME-PC'] };
  if (/^whoami$/i.test(c)) return { html: ['home-pc\\laofei'] };
  if (/^systeminfo/i.test(c)) return { html: [
    '主机名:           HOME-PC', 'OS 名称:          Microsoft Windows 11 家庭中文版', 'OS 版本:          10.0.26200 暂缺 Build 26200', '系统制造商:       AMD', '系统型号:         Ryzen 7 8845H', '处理器:           AMD Ryzen 7 8845H w/ Radeon 780M Graphics',
  ]};
  if (/^ipconfig/i.test(c)) return { html: [
    'Windows IP 配置', '', '以太网适配器 以太网:', '   连接特定的 DNS 后缀 . . . . . . . : lan', '   IPv4 地址 . . . . . . . . . . . . : 192.168.31.42', '   子网掩码  . . . . . . . . . . . . : 255.255.255.0', '   默认网关. . . . . . . . . . . . . : 192.168.31.1',
  ]};
  if (/^Get-PSDrive/i.test(c)) return { html: [
    'Name           Used (GB)     Free (GB) Provider      Root', '----           ---------     --------- --------      ----', 'C                 412.60        511.82 FileSystem    C:\\', 'D                 884.24        106.02 FileSystem    D:\\', 'E                   0.00          0.00 FileSystem    E:\\',
  ]};
  if (/^Get-Process/i.test(c)) return { html: [
    ' NPM(K)    PM(M)      WS(M)     CPU(s)      Id  SI ProcessName', '  -----    -----      -----     ------      --  -- -----------', '    148   310.42    1180.60      28.61    4820   1 P2PRemote', '     92   248.30     864.20      12.04    7124   1 chrome', '     64   112.18     318.42       8.92    9048   1 explorer', '     38    64.52     142.18       3.14    2680   1 pwsh', '     22    18.06      54.32       0.72    5420   1 dwm',
  ]};
  if (/^Get-Date/i.test(c)) return { html: ['2027-01-02 21:08:36'] };
  if (/^dir$/i.test(c)) return { html: [
    '    目录: C:\\Users\\LaoFei', '', 'Mode                 LastWriteTime         Length Name', '----                 -------------         ------ ----', 'd-----         2027/1/2     10:05                Documents', 'd-----         2027/1/2      9:12                Downloads', '-a----         2027/1/2     10:24           12288 发布说明_v2.md', '-a----        2026/12/30     15:08          88064 会议纪要.docx',
  ]};
  if (/^echo\s+/i.test(c)) return { html: [c.replace(/^echo\s+/i, '')] };
  return { html: [`<span class="term-muted">（原型演示）未内置该命令的模拟输出；正式版由被控端 PowerShell 执行并回显真实 stdout / stderr。</span>`] };
}
function runTermCommand(cmdRaw) {
  const cmd = String(cmdRaw || '').trim(); if (!cmd) return;
  initTerminal();
  const out = termOutputFor(cmd);
  appendTerm(termPromptHTML(cmd));
  if (out.clear) { $('#termOutput').innerHTML = ''; return; }
  out.html.forEach((l) => appendTerm(l));
}
function bindTerminal() {
  $('#termForm').addEventListener('submit', (e) => {
    e.preventDefault();
    const inp = $('#termInput'); const cmd = inp.value.trim(); if (!cmd) return;
    inp.value = '';
    state.term.history.push(cmd); state.term.historyIndex = state.term.history.length;
    runTermCommand(cmd);
  });
  $('#termInput').addEventListener('keydown', (e) => {
    const h = state.term.history;
    if (e.key === 'ArrowUp') {
      if (!h.length) return; e.preventDefault();
      state.term.historyIndex = Math.max(0, (state.term.historyIndex === -1 ? h.length : state.term.historyIndex) - 1);
      $('#termInput').value = h[state.term.historyIndex] || '';
    } else if (e.key === 'ArrowDown') {
      if (!h.length) return; e.preventDefault();
      if (state.term.historyIndex < h.length - 1) { state.term.historyIndex++; $('#termInput').value = h[state.term.historyIndex]; }
      else { state.term.historyIndex = h.length; $('#termInput').value = ''; }
    }
  });
  $('.term-toolbar').addEventListener('click', (e) => {
    const chip = e.target.closest('[data-cmd]'); if (!chip) return;
    const cmd = chip.dataset.cmd;
    $('#termInput').value = '';
    state.term.history.push(cmd); state.term.historyIndex = state.term.history.length;
    runTermCommand(cmd);
  });
}

/* ==========================================================================
   本机被控
   ========================================================================== */
const HOST_POLICY_DESC = {
  off: '已关闭所有被控会话，仅保留本机远控其他设备的能力。',
  ask: '收到远控请求时，本机弹出确认窗口；30 秒未操作自动拒绝。',
  allow: '同账号设备可直接发起远控；跨账号仍需设备码 + 密码。',
};
function renderHostUI() {
  const active = state.hostActive;
  $('#hostSessionEmpty').hidden = active;
  $('#hostSessionActive').hidden = !active;
  const badge = $('#hostSessionBadge');
  badge.className = `badge ${active ? 'badge--green' : 'badge--neutral'}`;
  badge.innerHTML = active ? '<i class="dot"></i>进行中' : '空闲';
  $('#hostStatusLabel').textContent = active ? '在线 · 正在被控' : '在线 · 等待连接';
  if (active) $('#hostSessionTimer').textContent = formatLockTime(state.lock.seconds);
  displayHostPassword();
  updateHostPolicyUI(false);
}
function displayHostPassword() {
  $('#hostPass').textContent = state.host.passwordVisible ? state.host.password : '••••••••';
  $('#btnToggleHostPass').textContent = state.host.passwordVisible ? '隐藏' : '显示';
}
function updateHostPolicyUI(showToast = true) {
  $$('#hostPolicy button').forEach((b) => {
    const on = b.dataset.policy === state.host.policy;
    b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on));
  });
  $('#hostPolicyDesc').textContent = HOST_POLICY_DESC[state.host.policy];
  if (showToast) toast(`会话准入策略：${{ off: '关闭', ask: '询问', allow: '允许' }[state.host.policy]}`, 'info', 1800);
}

function bindHost() {
  $('#hostPolicy').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-policy]'); if (!b) return;
    state.host.policy = b.dataset.policy; updateHostPolicyUI(true);
  });
  $('#btnToggleHostPass').addEventListener('click', () => {
    state.host.passwordVisible = !state.host.passwordVisible; displayHostPassword();
  });
  $('#btnCopyHostCode').addEventListener('click', () => copyText('859 302 117', '已复制本机设备码 859 302 117'));
  $('#btnCopyHostPass').addEventListener('click', () => copyText(state.host.password, '已复制连接密码'));
  $('#hostAdvSettings').addEventListener('click', () => navigate('settings/security'));
  $('#linkAdvPolicy').addEventListener('click', () => navigate('settings/security'));
  $('#linkHostSettings').addEventListener('click', () => navigate('settings/security'));
  $('#btnHostLogs').addEventListener('click', () => toast('运行日志：最近 3 条 · 心跳正常，未发现错误（原型）', 'info', 2400));
  $('#linkHistoryFromHost').addEventListener('click', openHistoryDrawer);

  $('#btnChangePassInline').addEventListener('click', openChangePasswordModal);
  $('#btnHostToLock').addEventListener('click', () => navigate('locked'));
  $('#btnHostDisconnect').addEventListener('click', () => {
    showConfirm({
      title: '断开当前被控会话？', desc: '断开后对方将立即失去控制，且不会自动重连。本机仍保持在线等待新的连接。',
      confirmText: '断开当前会话', tone: 'danger', icon: 'power',
      onConfirm: () => { state.hostActive = false; updateHostLockedUI(); toast('已断开当前被控会话', 'info', 2200); },
    });
  });

  // 被控能力快捷开关
  $$('.capability [data-cap]').forEach((sw) => {
    sw.addEventListener('click', () => {
      const on = !sw.classList.contains('is-on');
      sw.classList.toggle('is-on', on); sw.setAttribute('aria-checked', String(on));
      const labels = { file: '文件传输', shell: '远程命令行', clipboard: '剪贴板同步', virtual: '虚拟屏', keepCapture: '关屏保持画面', lan: '局域网直连' };
      toast(`${labels[sw.dataset.cap] || '能力'}已${on ? '开启' : '关闭'}`, on ? 'success' : 'info', 1800);
    });
  });
}
function updateHostLockedUI() {
  if (state.view === 'host') renderHostUI();
  else updateHostUIOnly();
}
function updateHostUIOnly() {
  const active = state.hostActive;
  const empty = $('#hostSessionEmpty'); if (!empty) return;
  empty.hidden = active; $('#hostSessionActive').hidden = !active;
  const badge = $('#hostSessionBadge');
  badge.className = `badge ${active ? 'badge--green' : 'badge--neutral'}`;
  badge.innerHTML = active ? '<i class="dot"></i>进行中' : '空闲';
  $('#hostStatusLabel').textContent = active ? '在线 · 正在被控' : '在线 · 等待连接';
}

function openChangePasswordModal() {
  const html = `<div class="modal-layer" role="dialog" aria-modal="true" aria-label="修改连接密码">
    <div class="modal-backdrop" data-modal-close></div>
    <div class="modal-card">
      <button class="icon-btn modal-close-x" data-modal-close aria-label="关闭">${ico('close')}</button>
      <div class="modal-ico">${ico('key')}</div>
      <div class="modal-title">修改连接密码</div>
      <p class="modal-desc">新密码用于跨账号「设备码 + 密码」连接。修改后旧密码与已签发的票据立即失效。</p>
      <div class="modal-field"><label for="newConnPass">新连接密码</label><input id="newConnPass" type="password" maxlength="128" placeholder="6–128 位，建议包含字母与数字" autocomplete="off"></div>
      <p class="field-error" id="newConnPassErr" role="alert"></p>
      <div class="modal-detail">密码以 scrypt 加盐哈希保存在服务端；本机仅保留一份用于显示与跨账号连接，不写入日志。</div>
      <div class="modal-actions"><button class="btn btn--secondary" data-modal-close>取消</button><button class="btn btn--ink" id="btnSaveConnPass">保存新密码</button></div>
    </div>
  </div>`;
  openModalRaw(html, { type: 'password' });
  setTimeout(() => { const i = $('#newConnPass'); if (i) i.focus(); }, 60);
  $('#btnSaveConnPass').addEventListener('click', saveHostPassword);
  $('#newConnPass').addEventListener('keydown', (e) => { if (e.key === 'Enter') saveHostPassword(); });
  $('#newConnPass').addEventListener('input', () => { $('#newConnPassErr').textContent = ''; });
}
function saveHostPassword() {
  const val = $('#newConnPass').value;
  if (val.length < 6 || val.length > 128) { $('#newConnPassErr').textContent = '连接密码长度需为 6–128 位'; return; }
  state.host.password = val; state.host.passwordVisible = true;
  displayHostPassword();
  closeModal();
  setTimeout(() => toast('连接密码已更新 · 旧票据与旧密码立即失效', 'success', 2600), 140);
}

/* ==========================================================================
   设备码连接
   ========================================================================== */
function formatCode(digits) { return digits.replace(/(\d{3})(?=\d)/g, '$1 ').trim(); }

function renderConnectForm() {
  $('#connectCode').value = formatCode(state.connect.code);
  $('#connectPassword').value = state.connect.password;
  $('#connectPassword').type = 'password';
  $('#btnToggleConnectPass').innerHTML = ico('eye');
  $('#btnToggleConnectPass').setAttribute('aria-label', '显示密码');
  $('#connectCodeOk').hidden = state.connect.code.length !== 9;
  $$('#connectMode .mode-card').forEach((b) => {
    const on = b.dataset.mode === state.connect.mode;
    b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on));
  });
  $('#connectRememberBox').classList.toggle('is-checked', state.connect.remember);
  updateConnectSubmit();
}
function updateConnectSubmit() {
  const ok = /^\d{9}$/.test(state.connect.code) && state.connect.password.length >= 6 && !state.connect.submitting;
  const btn = $('#btnConnectSubmit');
  btn.disabled = !ok;
  $('#connectCodeOk').hidden = state.connect.code.length !== 9;
}
function clearConnectErrors() {
  $('#fieldCode').classList.remove('has-error'); $('#fieldPass').classList.remove('has-error');
  $('#connectCodeError').textContent = ''; $('#connectPassError').textContent = '';
}
function connectCodeError(msg) {
  $('#fieldCode').classList.add('has-error'); $('#connectCodeError').textContent = msg;
  const el = $('#fieldCode'); el.classList.remove('shake'); void el.offsetWidth; el.classList.add('shake');
}
function connectPassError(msg) {
  $('#fieldPass').classList.add('has-error'); $('#connectPassError').textContent = msg;
  const el = $('#fieldPass'); el.classList.remove('shake'); void el.offsetWidth; el.classList.add('shake');
}

function cancelConnectTimers() { (state.connect.timers || []).forEach(clearTimeout); state.connect.timers = []; }

function resetConnectFlow(keepInputs = true) {
  cancelConnectTimers();
  state.connect.submitting = false; state.connect.flow = 0;
  $('#connectForm').hidden = false; $('#connectProgress').hidden = true;
  $('#btnConnectSubmit').classList.remove('is-loading'); $('#btnConnectSubmit').disabled = false;
  if (!keepInputs) { state.connect.code = ''; state.connect.password = ''; }
  clearConnectErrors();
  if (state.view === 'connect') { renderConnectForm(); }
}

function renderConnectStep(step) {
  state.connect.flow = step;
  const lis = $$('#progressSteps li');
  lis.forEach((li) => { li.classList.remove('is-done', 'is-active'); });
  const setDone = (i) => { lis[i].classList.add('is-done'); lis[i].querySelector('.step-dot').innerHTML = ico('check'); };
  const setActive = (i) => { lis[i].classList.add('is-active'); lis[i].querySelector('.step-dot').innerHTML = `<span class="spinner"></span>`; };
  const setPending = (i) => { lis[i].querySelector('.step-dot').innerHTML = ''; };
  if (step === 2) {
    setDone(0); setActive(1); setPending(2);
    $('#progressTitle').textContent = '正在等待对方接受';
    const code = formatCode(state.connect.code);
    $('#progressDesc').textContent = `已向设备 ${code} 发送协助请求，请在对方设备上点击「接受」。`;
    $('#progressNote').textContent = '原型演示：1.6 秒后模拟对方接受';
    $('#progressVisual').style.display = '';
    $('#routeBench').style.display = 'none';
    $$('#routeBench .route-row').forEach((r) => { r.className = 'route-row'; r.querySelector('.route-state').textContent = '待探测'; });
  } else if (step === 3) {
    setDone(0); setDone(1); setActive(2);
    $('#progressTitle').textContent = '正在建立加密连接';
    $('#progressDesc').textContent = `对方已接受，正在探测 LAN 直连与 P2P 打洞，优先选择延迟最低的链路。`;
    $('#progressNote').textContent = '正在选择最优链路…';
    $('#routeBench').style.display = '';
  } else if (step === 4) {
    setDone(0); setDone(1); setDone(2);
    $('#progressTitle').textContent = '连接已建立';
    $('#progressDesc').textContent = '加密视频与输入通道已就绪，正在进入远控窗口…';
    $('#progressNote').textContent = '即将进入远控';
  }
}

function submitConnect() {
  const c = state.connect;
  clearConnectErrors();
  if (!/^\d{9}$/.test(c.code)) { connectCodeError('请输入 9 位数字设备码'); return; }
  if (c.password.length < 6) { connectPassError('连接密码至少 6 位，请检查后重试'); return; }
  if (c.code === '859302117') { connectCodeError('这是本机设备码，请输入对方设备的设备码'); return; }
  if (!CONNECT_CODES[c.code]) { connectCodeError('未找到该设备，请检查 9 位设备码或让对方向您确认'); return; }
  if (c.password === '000000') { connectPassError('连接密码不正确，还可尝试 4 次'); return; }

  c.targetDevice = CONNECT_CODES[c.code];
  c.submitting = true;
  clearConnectErrors();
  updateConnectSubmit();
  const btn = $('#btnConnectSubmit'); btn.classList.add('is-loading');
  cancelConnectTimers();
  c.timers.push(setTimeout(() => {
    if (state.view !== 'connect') return;
    btn.classList.remove('is-loading'); btn.disabled = false;
    $('#connectForm').hidden = true;
    const prog = $('#connectProgress'); prog.hidden = false;
    $('#progressVisual').style.display = '';
    renderConnectStep(2);
    c.timers.push(setTimeout(() => {
      if (state.view !== 'connect' || c.flow !== 2) return;
      renderConnectStep(3);
      const target = DEVICES[c.targetDevice];
      const rows = $$('#routeBench .route-row');
      const setRow = (row, cls, text) => { row.className = `route-row ${cls}`; row.querySelector('.route-state').textContent = text; };
      // 局域网探测：无响应则快速跳过
      setRow(rows[0], 'is-active', '探测中…');
      c.timers.push(setTimeout(() => setRow(rows[0], 'is-skip', '不可达'), 260));
      c.timers.push(setTimeout(() => {
        if (state.view !== 'connect' || c.flow !== 3) return;
        setRow(rows[1], 'is-active', '打洞中…');
        c.timers.push(setTimeout(() => {
          if (state.view !== 'connect' || c.flow !== 3) return;
          setRow(rows[1], 'is-done', `已选 · ${target.latency}`);
          setRow(rows[2], 'is-skip', '未启用');
          renderConnectStep(4);
          c.timers.push(setTimeout(() => {
            if (state.view !== 'connect' || c.flow !== 4) return;
            const mode = c.mode; const deviceId = c.targetDevice;
            resetConnectFlow(true);
            navigate('remote', { deviceId, mode, pinned: false });
            toast(`已建立 ${target.routeLabel} · ${target.latency} · ${mode === 'view' ? '仅观看模式' : '远程控制'}`, 'success', 2800);
          }, 520));
        }, 620));
      }, 360));
    }, 1600));
  }, 320));
}

function bindConnect() {
  const codeInput = $('#connectCode');
  codeInput.addEventListener('input', () => {
    const digits = codeInput.value.replace(/\D/g, '').slice(0, 9);
    state.connect.code = digits;
    codeInput.value = formatCode(digits);
    $('#fieldCode').classList.remove('has-error'); $('#connectCodeError').textContent = '';
    updateConnectSubmit();
  });
  codeInput.addEventListener('blur', () => {
    if (state.connect.code && state.connect.code.length !== 9) connectCodeError('设备码应为 9 位数字，当前 ' + state.connect.code.length + ' 位');
  });
  $('#connectPassword').addEventListener('input', (e) => {
    state.connect.password = e.target.value;
    $('#fieldPass').classList.remove('has-error'); $('#connectPassError').textContent = '';
    updateConnectSubmit();
  });
  $('#connectPassword').addEventListener('blur', () => {
    if (state.connect.password && state.connect.password.length < 6) connectPassError('连接密码至少 6 位');
  });
  $('#btnToggleConnectPass').addEventListener('click', () => {
    const inp = $('#connectPassword'); const show = inp.type === 'password';
    inp.type = show ? 'text' : 'password';
    $('#btnToggleConnectPass').innerHTML = ico(show ? 'eye-off' : 'eye');
    $('#btnToggleConnectPass').setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
  });
  $('#connectMode').addEventListener('click', (e) => {
    const b = e.target.closest('.mode-card'); if (!b) return;
    state.connect.mode = b.dataset.mode;
    $$('#connectMode .mode-card').forEach((x) => { const on = x.dataset.mode === state.connect.mode; x.classList.toggle('is-active', on); x.setAttribute('aria-checked', String(on)); });
  });
  $('#rememberRow').addEventListener('click', (e) => {
    e.preventDefault();
    state.connect.remember = !state.connect.remember;
    $('#connectRememberBox').classList.toggle('is-checked', state.connect.remember);
  });
  $('#btnDemoFill').addEventListener('click', () => {
    state.connect.code = '482119605'; state.connect.password = 'p2p-2026';
    renderConnectForm(); clearConnectErrors(); updateConnectSubmit();
    toast('已填入演示数据：482 119 605 / p2p-2026', 'info', 2000);
  });
  $('#btnConnectSubmit').addEventListener('click', submitConnect);
  $('#btnConnectCancel').addEventListener('click', () => { resetConnectFlow(true); toast('已取消连接', 'info', 1800); });
  $('#btnConnectHistory').addEventListener('click', openHistoryDrawer);
  $('#btnCopyMyCode').addEventListener('click', () => copyText('859 302 117', '已复制我的设备码'));
}

/* ==========================================================================
   设置
   ========================================================================== */
const SETTING_RES = {
  adaptive: { key: 'adaptive', label: '自适应', dims: '2560 × 1600', chip: '2560×1600', ratio: '16 / 10', base: 12.4 },
  '1080p': { key: '1080p', label: '1920 × 1080', dims: '1920 × 1080', chip: '1920×1080', ratio: '16 / 9', base: 7.8 },
  '1600p': { key: '1600p', label: '2560 × 1600', dims: '2560 × 1600', chip: '2560×1600', ratio: '16 / 10', base: 12.4 },
  '4k': { key: '4k', label: '3840 × 2160', dims: '3840 × 2160', chip: '3840×2160', ratio: '16 / 9', base: 27.6 },
};
const SETTING_ZOOM = {
  fit: { label: '适应窗口', scale: 0.96 }, '100': { label: '100%', scale: 1.0 },
  '125': { label: '125%', scale: 1.12 }, '150': { label: '150%', scale: 1.26 }, '200': { label: '200%', scale: 1.56 },
};
const SETTING_QUALITY = {
  auto: { label: '自动', meta: '自动 · 按带宽调节', filter: 'none', factor: 0.9 },
  smooth: { label: '流畅', meta: '流畅 · 低码率', filter: 'blur(.6px) saturate(.86)', factor: 0.46 },
  hd: { label: '高清', meta: '高清 · H.264 高码率', filter: 'none', factor: 1.0 },
  true: { label: '真彩', meta: '真彩 · 4:4:4 采样', filter: 'saturate(1.12) contrast(1.06)', factor: 1.62 },
};

function updateSettingsUI() {
  const s = state.settings;
  const res = SETTING_RES[s.res] || SETTING_RES.adaptive;
  const zoom = SETTING_ZOOM[s.zoom] || SETTING_ZOOM.fit;
  const q = SETTING_QUALITY[s.quality] || SETTING_QUALITY.hd;
  const fpsFactor = { 30: 0.62, 60: 1, 120: 1.72 }[s.fps] || 1;
  const bitrate = (res.base * q.factor * fpsFactor).toFixed(1);

  $$('#resCards .ratio-card').forEach((b) => { const on = b.dataset.res === s.res; b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on)); });
  $$('#zoomSeg button').forEach((b) => { const on = b.dataset.zoom === s.zoom; b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on)); });
  const fourK = s.res === '4k';
  $$('#fpsPills button').forEach((b) => {
    const on = Number(b.dataset.fps) === s.fps;
    b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on));
    b.disabled = fourK && Number(b.dataset.fps) === 120;
  });
  $$('#qualityPills button').forEach((b) => { const on = b.dataset.quality === s.quality; b.classList.toggle('is-active', on); b.setAttribute('aria-checked', String(on)); });
  $('#swHw').classList.toggle('is-on', s.hw); $('#swHw').setAttribute('aria-checked', String(s.hw));
  $('#fpsWarn').hidden = !fourK;

  // 预览联动
  const screen = $('#previewScreen');
  screen.style.aspectRatio = res.ratio;
  screen.style.transform = `scale(${zoom.scale})`;
  screen.style.filter = q.filter;
  $('#previewResChip').textContent = res.chip;
  $('#previewZoomChip').textContent = zoom.label;
  $('#metaRes').textContent = `${res.dims} · ${res.key === 'adaptive' ? '自适应' : '固定'}`;
  $('#metaZoom').textContent = zoom.label;
  $('#metaFps').textContent = `${s.fps} fps`;
  $('#metaQuality').textContent = q.meta;
  $('#metaEncoder').textContent = s.hw ? (fourK ? '硬编优先 · HEVC / H.264' : '硬编优先 · Media Foundation') : '软编 · Media Foundation 回退';
  $('#metaBitrate').textContent = `约 ${bitrate} Mbps`;
}

function activateSettingsTab(tab, animate = true) {
  const valid = ['display', 'security', 'shortcuts', 'about', 'update'];
  const key = valid.includes(tab) ? tab : 'display';
  state.settings.tab = key;
  $$('.settings-tab').forEach((b) => {
    const on = b.dataset.tab === key;
    b.classList.toggle('is-active', on); b.setAttribute('aria-selected', String(on));
  });
  $$('.settings-pane').forEach((p) => p.classList.toggle('is-active', p.dataset.pane === key));
  if (state.view === 'settings') requestAnimationFrame(positionSettingsInk);
  if (key === 'display') requestAnimationFrame(updateSettingsUI);
}
function positionSettingsInk() {
  const tab = $('.settings-tab.is-active'); const ink = $('#settingsInk'); if (!tab || !ink) return;
  ink.style.left = tab.offsetLeft + 'px'; ink.style.width = tab.offsetWidth + 'px';
}

function bindSettings() {
  $('.settings-tabs').addEventListener('click', (e) => {
    const tab = e.target.closest('.settings-tab'); if (!tab) return;
    activateSettingsTab(tab.dataset.tab);
    const hash = '#settings/' + tab.dataset.tab;
    if (location.hash !== hash) setUrlHash(hash, 'replace');
    updateDock('settings');
  });

  // 显示与画质
  $('#resCards').addEventListener('click', (e) => {
    const b = e.target.closest('.ratio-card'); if (!b) return;
    state.settings.res = b.dataset.res;
    if (state.settings.res === '4k' && state.settings.fps === 120) {
      state.settings.fps = 60;
      toast('4K 分辨率下最高 60 fps，已自动将帧率调整为 60 fps', 'warn', 2800);
    }
    updateSettingsUI();
  });
  $('#zoomSeg').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    state.settings.zoom = b.dataset.zoom; updateSettingsUI();
  });
  $('#fpsPills').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b || b.disabled) return;
    state.settings.fps = Number(b.dataset.fps); updateSettingsUI();
  });
  $('#qualityPills').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    state.settings.quality = b.dataset.quality; updateSettingsUI();
  });
  $('#swHw').addEventListener('click', () => { state.settings.hw = !state.settings.hw; updateSettingsUI(); });
  $('#btnResetDisplay').addEventListener('click', () => {
    state.settings.res = 'adaptive'; state.settings.zoom = 'fit'; state.settings.fps = 60; state.settings.quality = 'hd'; state.settings.hw = true;
    updateSettingsUI(); toast('已恢复推荐值 · 点击「应用设置」后生效', 'info', 2200);
  });
  $('#btnApplyDisplay').addEventListener('click', async () => {
    const btn = $('#btnApplyDisplay'); if (btn.classList.contains('is-loading')) return;
    btn.classList.add('is-loading'); btn.disabled = true;
    await wait(760);
    btn.classList.remove('is-loading'); btn.disabled = false;
    const s = state.settings; const res = SETTING_RES[s.res]; const zoom = SETTING_ZOOM[s.zoom];
    toast(`显示设置已应用：${res.label} · ${zoom.label} · ${s.fps} fps · ${SETTING_QUALITY[s.quality].label}`, 'success', 3000);
  });

  // 被控与安全：通用开关
  $$('button.switch[data-switch]').forEach((sw) => {
    sw.addEventListener('click', () => {
      const on = !sw.classList.contains('is-on');
      sw.classList.toggle('is-on', on); sw.setAttribute('aria-checked', String(on));
      const labels = {
        sameAccount: '同账号设备免密远控', crossAccount: '跨账号设备码连接', confirmBefore: '远控前需本机确认',
        keepCapture: '关闭被控显示器时保持远控画面', virtual: '虚拟屏', wallpaper: '设备卡片展示桌面壁纸',
        fileTransfer: '文件传输', clipboard: '剪贴板同步', sensitiveClip: '自动发送敏感剪贴板内容',
        portNonLoopback: '端口映射允许非回环', lockAfter: '远控结束自动锁定被控端', relayFallback: '允许中继回退',
        autostart: '开机自启', autoDownload: '自动下载更新', betaChannel: '接收 Beta 版本',
      };
      toast(`${labels[sw.dataset.switch] || '设置'}已${on ? '开启' : '关闭'}`, on ? 'success' : 'info', 1800);
    });
  });
  // 剪贴板策略
  $$('[data-group="clipboardPolicy"]').forEach((group) => {
    group.addEventListener('click', (e) => {
      const b = e.target.closest('button'); if (!b) return;
      $$('button', group).forEach((x) => x.classList.toggle('is-active', x === b));
      toast(`剪贴板接收策略：${b.textContent}`, 'info', 1800);
    });
  });
  // LAN
  $('#lanMode').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    $$('#lanMode button').forEach((x) => x.classList.toggle('is-active', x === b));
    if (b.dataset.lan === 'auto') {
      $('#lanWarn').hidden = false;
      toast('自动模式：公用网络下已关闭 LAN 直连', 'warn', 2400);
    } else if (b.dataset.lan === 'on') {
      $('#lanWarn').hidden = true;
      toast('LAN 直连已开启 · 选路 LAN Direct > WAN Direct > Relay', 'success', 2200);
    } else {
      $('#lanWarn').hidden = true;
      toast('LAN 直连已关闭', 'info', 1800);
    }
  });
  $('#lanPolicy').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    $$('#lanPolicy button').forEach((x) => x.classList.toggle('is-active', x === b));
    toast(`LAN 准入策略：${b.textContent.trim()}`, 'info', 1800);
  });
  $('#btnEnableLan').addEventListener('click', () => {
    $$('#lanMode button').forEach((x) => x.classList.toggle('is-active', x.dataset.lan === 'on'));
    $('#lanWarn').hidden = true;
    toast('已启用 LAN 直连并放行 UDP 47820（原型）', 'success', 2400);
  });

  // 快捷键录制
  $('#shortcutList').addEventListener('click', (e) => {
    const btn = e.target.closest('.shortcut-edit'); if (!btn) return;
    openShortcutModal(btn.closest('.shortcut-row'));
  });

  // 关于 / 更新
  $$('#btnCheckUpdateAbout, #btnCheckUpdateTab').forEach((btn) => {
    btn.addEventListener('click', async () => {
      if (btn.classList.contains('is-loading')) return;
      btn.classList.add('is-loading'); btn.disabled = true;
      await wait(780);
      btn.classList.remove('is-loading'); btn.disabled = false;
      toast('已检查更新 · 当前 0.3.0 为最新版本', 'success', 2400);
    });
  });
  $('#btnSettingsHelp').addEventListener('click', () => toast('设置说明：所有偏好自动保存；显示设置下次发起远控时生效（原型）', 'info', 2600));

  window.addEventListener('resize', () => { if (state.view === 'settings') positionSettingsInk(); });
}

/* ==========================================================================
   模态（确认 / 快捷键录制 / 说明）
   ========================================================================== */
function openModalRaw(innerHTML, { type = 'generic', onClose = null } = {}) {
  const host = $('#modalHost');
  host.innerHTML = innerHTML;
  state.modal.open = true; state.modal.type = type; state.modal.onClose = onClose;
}
function closeModal(instant = false) {
  const host = $('#modalHost');
  const layer = $('.modal-layer', host); if (!layer) { state.modal.open = false; return; }
  const done = () => {
    host.innerHTML = '';
    state.modal.open = false; state.modal.type = null; state.modal.action = null; state.modal.shortcutAction = null;
    if (typeof state.modal.onClose === 'function') { const fn = state.modal.onClose; state.modal.onClose = null; fn(); }
  };
  if (instant) { done(); return; }
  layer.classList.add('is-closing');
  setTimeout(done, 170);
}

function showConfirm({ title, desc, detail = '', confirmText = '确定', cancelText = '取消', tone = 'danger', icon = 'warning', onConfirm }) {
  state.modal.action = onConfirm || null;
  const iconCls = tone === 'danger' ? 'modal-ico--danger' : tone === 'warn' ? 'modal-ico--warn' : '';
  const btnCls = tone === 'danger' ? 'btn--danger' : 'btn--ink';
  openModalRaw(`<div class="modal-layer" role="dialog" aria-modal="true" aria-label="${esc(title)}">
    <div class="modal-backdrop" data-modal-close></div>
    <div class="modal-card">
      <button class="icon-btn modal-close-x" data-modal-close aria-label="关闭">${ico('close')}</button>
      <div class="modal-ico ${iconCls}">${ico(icon)}</div>
      <div class="modal-title">${esc(title)}</div>
      <p class="modal-desc">${esc(desc)}</p>
      ${detail ? `<div class="modal-detail">${esc(detail)}</div>` : ''}
      <div class="modal-actions">
        <button class="btn btn--secondary" data-modal-close>${esc(cancelText)}</button>
        <button class="btn ${btnCls}" id="modalConfirmBtn">${esc(confirmText)}</button>
      </div>
    </div>
  </div>`, { type: 'confirm' });
  setTimeout(() => { const b = $('#modalConfirmBtn'); if (b) b.focus(); }, 60);
}

function openShortcutsModal() {
  const rows = [
    ['Ctrl + Alt + F', '本机全屏 / 退出全屏'], ['Ctrl + Alt + C', '显示 / 隐藏控制中心'], ['Ctrl + Alt + →', '切换显示屏'],
    ['Ctrl + Alt + V', '创建 / 切换虚拟屏'], ['Ctrl + Alt + L', '锁定被控端键鼠'], ['Ctrl + Alt + M', '静音 / 取消静音'],
    ['Ctrl + Alt + S', '截取远程屏幕'], ['Ctrl + Alt + Del', '发送安全注意序列（需被控端开机自启服务）'],
  ];
  openModalRaw(`<div class="modal-layer" role="dialog" aria-modal="true" aria-label="快捷键说明">
    <div class="modal-backdrop" data-modal-close></div>
    <div class="modal-card modal-card--wide">
      <button class="icon-btn modal-close-x" data-modal-close aria-label="关闭">${ico('close')}</button>
      <div class="modal-ico">${ico('keyboard')}</div>
      <div class="modal-title">快捷键说明</div>
      <p class="modal-desc">远控窗口获得焦点时生效；仅观看模式下控制类快捷键会被忽略。</p>
      <div class="shortcut-list" style="margin-top:12px">
        ${rows.map(([k, a]) => `<div class="shortcut-row" style="height:38px"><span>${esc(a)}</span><div class="keys"><kbd>${esc(k)}</kbd></div></div>`).join('')}
      </div>
      <div class="modal-actions"><button class="btn btn--ink" data-modal-close>知道了</button></div>
    </div>
  </div>`, { type: 'shortcuts' });
}

function openShortcutModal(row) {
  if (!row) return;
  const action = row.dataset.action;
  const keys = $$('.keys kbd', row).map((k) => k.textContent.trim());
  state.modal.shortcutAction = action;
  state.modal.shortcutKeys = keys.slice();
  state.modal.modalRow = row;
  openModalRaw(`<div class="modal-layer" role="dialog" aria-modal="true" aria-label="录制快捷键">
    <div class="modal-backdrop" data-modal-close></div>
    <div class="modal-card">
      <button class="icon-btn modal-close-x" data-modal-close aria-label="关闭">${ico('close')}</button>
      <div class="modal-ico">${ico('keyboard')}</div>
      <div class="modal-title">录制快捷键</div>
      <p class="modal-desc">为「${esc(action)}」设置新的组合键。请直接按下包含 Ctrl 或 Alt 的组合键。</p>
      <div class="modal-detail" style="display:flex; align-items:center; justify-content:center; min-height:56px; margin-top:14px">
        <div class="keys" id="recorderKeys"></div>
      </div>
      <p class="field-error" id="recorderErr" role="alert" style="text-align:center"></p>
      <div class="modal-actions"><button class="btn btn--secondary" data-modal-close>取消</button><button class="btn btn--ink" id="btnSaveShortcut">保存快捷键</button></div>
    </div>
  </div>`, { type: 'shortcut' });
  renderRecorderKeys();
  $('#btnSaveShortcut').addEventListener('click', saveShortcutRecording);
}
function renderRecorderKeys(keys) {
  const list = keys || state.modal.shortcutKeys || [];
  const host = $('#recorderKeys'); if (!host) return;
  host.innerHTML = list.length ? list.map((k, i) => `${i ? '<i>+</i>' : ''}<kbd>${esc(k)}</kbd>`).join('') : '<span style="font-size:11.5px;color:var(--text-3)">按下新的组合键…</span>';
}
function saveShortcutRecording() {
  const keys = state.modal.shortcutKeys || [];
  if (!keys.some((k) => ['Ctrl', 'Alt'].includes(k))) {
    const err = $('#recorderErr'); if (err) err.textContent = '组合键需包含 Ctrl 或 Alt';
    return;
  }
  const row = state.modal.modalRow;
  if (row) $('.keys', row).innerHTML = keys.map((k, i) => `${i ? '<i>+</i>' : ''}<kbd>${esc(k)}</kbd>`).join('');
  closeModal();
  setTimeout(() => toast(`快捷键已更新：${row ? row.dataset.action : ''} · ${keys.join('+')}`, 'success', 2600), 130);
}
function handleRecorderKeydown(e) {
  if (state.modal.type !== 'shortcut') return false;
  if (e.key === 'Escape') { e.preventDefault(); closeModal(); return true; }
  if (['Control', 'Alt', 'Shift', 'Meta', 'OS'].includes(e.key)) return true;
  e.preventDefault();
  if (!e.ctrlKey && !e.altKey) {
    const err = $('#recorderErr'); if (err) err.textContent = '请同时按住 Ctrl 或 Alt 再按主键';
    return true;
  }
  const keys = [];
  if (e.ctrlKey) keys.push('Ctrl');
  if (e.altKey) keys.push('Alt');
  if (e.shiftKey) keys.push('Shift');
  let k = e.key;
  if (k === ' ') k = 'Space';
  else if (k === 'ArrowRight') k = '→';
  else if (k === 'ArrowLeft') k = '←';
  else if (k === 'ArrowUp') k = '↑';
  else if (k === 'ArrowDown') k = '↓';
  else if (k.length === 1) k = k.toUpperCase();
  keys.push(k);
  state.modal.shortcutKeys = keys;
  const err = $('#recorderErr'); if (err) err.textContent = '';
  renderRecorderKeys(keys);
  return true;
}

/* ==========================================================================
   被控锁定页
   ========================================================================== */
function formatLockTime(sec) {
  const s = Math.max(0, Math.floor(sec));
  const h = String(Math.floor(s / 3600)).padStart(2, '0');
  const m = String(Math.floor((s % 3600) / 60)).padStart(2, '0');
  const ss = String(s % 60).padStart(2, '0');
  return `${h}:${m}:${ss}`;
}
function updateLockUI() {
  const paused = state.lock.paused;
  const card = $('#lockCard');
  card.classList.toggle('is-paused', paused);
  $('#lockStatusText').textContent = paused ? '已暂停对方键鼠' : '正在被远程控制';
  $('#lockTimer').textContent = formatLockTime(state.lock.seconds);
  $('#lockPausedNote').hidden = !paused;
  const inputPill = $('[data-cap-pill="input"]');
  inputPill.classList.toggle('is-off', paused);
  $('#capInputText').textContent = paused ? '键鼠已暂停' : '键鼠控制';
  $('#lockPauseTitle').textContent = paused ? '恢复对方键鼠' : '暂停对方键鼠';
  $('#lockPauseDesc').textContent = paused ? '恢复键鼠注入，对方可继续操作' : '暂停本机输入注入，画面保持';
  $('#lockPauseIcon').innerHTML = `<use href="#i-${paused ? 'play' : 'pause'}"></use>`;
  $('#btnPauseHostInput').setAttribute('aria-pressed', String(paused));
}
function startLockView() {
  state.hostActive = true; state.lock.paused = false;
  $('#view-locked').classList.remove('is-leaving');
  updateLockUI();
  startLockTimer();
}
function startLockTimer() {
  stopLockTimer();
  state.lock.timer = setInterval(() => {
    if (state.view !== 'locked') return;
    state.lock.seconds++;
    updateLockUI();
  }, 1000);
}
function stopLockTimer() {
  if (state.lock.timer) { clearInterval(state.lock.timer); state.lock.timer = null; }
}
function finishHostSession() {
  const view = $('#view-locked');
  if (view.classList.contains('is-leaving')) return;
  stopLockTimer();
  view.classList.add('is-leaving');
  setTimeout(() => {
    view.classList.remove('is-leaving');
    state.hostActive = false; state.host.paused = false; state.lock.paused = false;
    navigate('host');
    toast('已结束远控 · 林知远已断开', 'info', 2600);
  }, 240);
}
function bindLocked() {
  $('#btnPauseHostInput').addEventListener('click', () => {
    state.lock.paused = !state.lock.paused;
    updateLockUI();
    toast(state.lock.paused ? '已暂停对方键鼠输入 · 画面保持，对方仍可观看' : '已恢复对方键鼠控制', state.lock.paused ? 'warn' : 'success', 2400);
  });
  $('#btnEndHostSession').addEventListener('click', () => {
    showConfirm({
      title: '结束本次远控？',
      desc: '结束后，林知远将立即失去对这台电脑的控制，且不会自动重连。',
      detail: '当前会话：远程控制 · 屏幕共享 / 键鼠控制 / 剪贴板 / 文件传输 · P2P 直连 12 ms',
      confirmText: '结束远控', tone: 'danger', icon: 'power', onConfirm: finishHostSession,
    });
  });
}

/* ==========================================================================
   全局事件
   ========================================================================== */
function bindGlobal() {
  // 模态事件委托
  $('#modalHost').addEventListener('click', (e) => {
    if (e.target.closest('[data-modal-close]')) { closeModal(); return; }
    if (e.target.closest('#modalConfirmBtn')) {
      const action = state.modal.action;
      closeModal();
      if (typeof action === 'function') setTimeout(action, 130);
    }
  });

  // 抽屉
  $('#drawerLayer').addEventListener('click', (e) => {
    if (e.target.closest('[data-close-drawer]')) { closeHistoryDrawer(); return; }
    const btn = e.target.closest('[data-reconnect]');
    if (btn) {
      const h = HISTORY.find((x) => x.id === Number(btn.dataset.reconnect)); if (!h) return;
      closeHistoryDrawer();
      navigate('remote', { deviceId: h.target === '公司电脑' ? 'company' : 'home', mode: h.modeKey, pinned: true });
      toast(`正在重新连接 ${h.target}（原型）`, 'info', 2000);
    }
  });
  $('#historyFilter').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    state.historyFilter = b.dataset.history;
    $$('#historyFilter button').forEach((x) => x.classList.toggle('is-active', x === b));
    renderHistory();
  });

  // 通用 data-toast / data-nav
  document.addEventListener('click', (e) => {
    const toastBtn = e.target.closest('[data-toast]');
    if (toastBtn) { toast(toastBtn.dataset.toast, 'info', 2200); }
    const navBtn = e.target.closest('[data-nav]');
    if (navBtn) {
      const nav = navBtn.dataset.nav;
      if (nav === 'all') return;
      if (nav === 'favorites') return;
      if (nav === 'history') { openHistoryDrawer(); return; }
      if (nav === 'settings:update') { navigate('settings/update'); return; }
      if (nav.startsWith('settings:')) { navigate('settings/' + nav.split(':')[1]); return; }
      if (['devices', 'host', 'connect', 'settings', 'locked'].includes(nav)) navigate(nav);
    }
  });

  // 点击外部关闭浮层
  document.addEventListener('click', (e) => {
    if (!e.target.closest('#accountPop') && !e.target.closest('#btnAccount')) {
      $('#accountPop').classList.remove('is-open'); $('#accountPop').setAttribute('aria-hidden', 'true');
    }
    if (!e.target.closest('#notifyPop') && !e.target.closest('#btnNotify')) {
      $('#notifyPop').classList.remove('is-open'); $('#notifyPop').setAttribute('aria-hidden', 'true');
    }
    if (ctxEl && !e.target.closest('.ctx-menu') && !e.target.closest('[data-more]') && !e.target.closest('#heroMore')) closeCtxMenu();
  });

  // 原型导航
  $('#protoDock').addEventListener('click', (e) => {
    const btn = e.target.closest('[data-route]'); if (!btn) return;
    const route = btn.dataset.route;
    const opts = {};
    if (route === 'remote') { opts.deviceId = state.selectedDevice === 'local' ? 'home' : state.selectedDevice; opts.mode = 'control'; opts.pinned = true; }
    if (route.startsWith('remote/')) { opts.deviceId = state.selectedDevice === 'local' ? 'home' : state.selectedDevice; opts.pinned = true; }
    if (route === 'locked') { state.lock.seconds = 12 * 60 + 48; }
    navigate(route, opts);
  });
  $('#dockDemoHost').addEventListener('click', () => {
    state.lock.seconds = 12 * 60 + 48;
    state.hostActive = true;
    navigate('locked');
  });

  // 键盘
  document.addEventListener('keydown', (e) => {
    if (handleRecorderKeydown(e)) return;
    if (e.key === 'Escape') {
      if (state.modal.open) { closeModal(); return; }
      if (ctxEl) { closeCtxMenu(); return; }
      if ($('#drawerLayer').classList.contains('is-open')) { closeHistoryDrawer(); return; }
      if ($('#accountPop').classList.contains('is-open') || $('#notifyPop').classList.contains('is-open')) { closeShellTransients(); return; }
      if (state.view === 'remote') {
        if ($('#modeMenu').classList.contains('is-open')) { closeModeMenu(); resetAutoHide(); return; }
        if (state.remote.overlay) { navigate('remote'); return; }
        if (state.remote.ccOpen) { closeCC(); return; }
      }
    }
  });
}

/* ==========================================================================
   初始化
   ========================================================================== */
function init() {
  state.files = defaultFilesState();
  state.ports = defaultPortsState();

  renderSidebarDevices();
  setupSidebar();
  syncFilterUI();
  bindDevicePage();
  bindHost();
  bindConnect();
  bindSettings();
  bindRemote();
  bindLocked();
  bindGlobal();

  // 初始 UI
  renderHero(); renderGrid();
  renderHostUI();
  renderConnectForm();
  updateSettingsUI();
  renderFileLists(); renderQueue();
  renderPorts();

  // 文件队列 tick
  queueTick = setInterval(queueTickFn, 170);

  // 路由
  if (!location.hash) setUrlHash('#devices', 'replace');
  applyRoute(parseHash(), {});
  requestAnimationFrame(() => { if (state.view === 'settings') positionSettingsInk(); });
}

document.addEventListener('DOMContentLoaded', init);
