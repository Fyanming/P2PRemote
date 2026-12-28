/* ==========================================================================
   P2PRemote · 软件更新页 + 远控更新横幅 原型交互（v1.1）
   仅设计稿演示使用；逻辑与文案对齐 SettingsViewModel / RemoteViewModel
   ========================================================================== */
(function () {
  'use strict';

  const $ = (sel, root = document) => root.querySelector(sel);
  const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
  const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  /* ---------- 图标（1.7px 线性，24 视窗，与 Icons.xaml 同源） ---------- */
  const SVG = {
    check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg>',
    checkBold: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg>',
    download: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 4v11M7 11l5 5 5-5M5 20h14"/></svg>',
    arrow: '<svg class="btn__arrow" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12h14M13 6l6 6-6 6"/></svg>',
    refresh: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M20 12a8 8 0 1 1-2.3-5.6M20 4v5h-5"/></svg>',
    shield: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 4.5 6v5.6c0 4.4 3.1 7.9 7.5 9.4 4.4-1.5 7.5-5 7.5-9.4V6L12 3Z"/><path d="m9 12 2.2 2.2L15.2 10"/></svg>',
    lock: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="6" y="11" width="12" height="9" rx="2"/><path d="M8.5 11V8a3.5 3.5 0 0 1 7 0v3M12 14.5v2.5"/></svg>',
    warn: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M10.3 4.2 2.7 17.4A1.8 1.8 0 0 0 4.3 20h15.4a1.8 1.8 0 0 0 1.6-2.6L13.7 4.2a2 2 0 0 0-3.4 0Z"/><path d="M12 9v4M12 16.5h.01"/></svg>',
    info: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h.01"/></svg>',
    skip: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M5 5l7 7-7 7M15 5v14"/></svg>',
    monitor: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="4" width="19" height="13" rx="2.5"/><path d="M8 21h8M12 17v4"/></svg>',
    sync: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20 12a8 8 0 1 1-2.3-5.6M20 4v5h-5"/></svg>',
    logo: '<svg viewBox="0 0 32 32" fill="none"><path d="M16.8 2.4 29.2 9.1 18.4 14.3 16.8 2.4Z" fill="#fff" opacity=".95"/><path d="M16.8 2.4 18.4 14.3 7.2 20.6 16.8 2.4Z" fill="#fff" opacity=".72"/><path d="M18.4 14.3 29.2 9.1 22.3 20.4 10.2 29.6 18.4 14.3Z" fill="#fff" opacity=".88"/></svg>',
    history: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>',
    spark: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M13 2 4.5 13.2h5.6L9.2 22l9.3-12.2h-6L13 2Z"/></svg>'
  };

  /* ---------- Toast（与基线 .toast 样式一致） ---------- */
  let toastStack;
  function toast(message, type = 'success', duration = 2400) {
    if (!toastStack) {
      toastStack = document.createElement('div');
      toastStack.className = 'toast-stack';
      document.body.appendChild(toastStack);
    }
    const icons = { success: SVG.checkBold, info: SVG.info, warn: SVG.warn };
    const el = document.createElement('div');
    el.className = 'toast' + (type === 'info' ? ' toast--info' : type === 'warn' ? ' toast--warn' : '');
    el.setAttribute('role', 'status');
    el.innerHTML = (icons[type] || icons.success) + '<span>' + esc(message) + '</span>';
    toastStack.appendChild(el);
    window.setTimeout(() => {
      el.classList.add('is-leaving');
      window.setTimeout(() => el.remove(), 220);
    }, duration);
  }

  /* ==========================================================================
     A. 更新页（update.html）
     ========================================================================== */
  const page = document.body.dataset.page;

  if (page === 'update') {
    const META = {
      current: 'v0.2.4',
      latest: 'v0.2.5',
      forcedTarget: 'v0.3.0',
      size: '75.0 MB',
      forcedSize: '78.2 MB',
      channel: 'stable',
      lastCheck: '2026-12-28 20:14',
      manifestBase: 'https://8.163.29.60:10443/'
    };

    const NOTES_025 = `
      <h4>v0.2.5 更新内容</h4>
      <ul>
        <li><strong>新增：</strong>客户端自动更新与服务端可下发更新，支持灰度发布与强制更新。</li>
        <li><strong>新增：</strong>远控中更新会话保持——先暂停再下载 / 校验，重启完成后自动重连。</li>
        <li><strong>修复：</strong>弱网下首帧等待偶发超时；修复 4K 分辨率切换后码率估算偏高的问题。</li>
        <li><strong>优化：</strong>更新包走 HTTPS + SHA-256 校验；校验失败自动丢弃，不替换当前版本。</li>
      </ul>
      <h4>兼容性</h4>
      <ul>
        <li>最低兼容版本 v0.2.0；旧版对端不支持远控中暂停协议时，非强制更新会自动跳过并保持会话。</li>
      </ul>`;

    const NOTES_030 = `
      <h4>v0.3.0 安全更新（强制）</h4>
      <ul>
        <li><strong>安全：</strong>修复会话暂停握手期间输入闸门未完全释放的问题。</li>
        <li><strong>兼容：</strong>最低兼容版本提升至 v0.2.5，旧版本需更新后才能继续发起或接受远控。</li>
        <li><strong>优化：</strong>更新下载支持断点续传，弱网环境下重试成功率提升。</li>
      </ul>
      <h4>安装说明</h4>
      <ul>
        <li>安装时会自动暂停全部活跃远控会话；重启完成后自动重连，无需重新输入同账号设备密码。</li>
      </ul>`;

    const sideGuide = `
      <section class="upd-card upd-guide" aria-label="更新前须知">
        <div class="upd-card__head">
          <div class="upd-card__title">
            ${SVG.shield}
            更新前须知
          </div>
          <span class="upd-card__hint">本地校验 · 自动回滚</span>
        </div>
        <div class="upd-guide__item">
          <span class="upd-guide__glyph">${SVG.monitor}</span>
          <div>
            <div class="upd-guide__name">远控不中断</div>
            <div class="upd-guide__desc">安装时自动暂停远控会话，重启完成后自动重连。</div>
          </div>
        </div>
        <div class="upd-guide__item">
          <span class="upd-guide__glyph">${SVG.shield}</span>
          <div>
            <div class="upd-guide__name">校验后安装</div>
            <div class="upd-guide__desc">下载完成校验 SHA-256 与文件大小，不一致不会执行或替换。</div>
          </div>
        </div>
        <div class="upd-guide__item">
          <span class="upd-guide__glyph">${SVG.refresh}</span>
          <div>
            <div class="upd-guide__name">失败可回滚</div>
            <div class="upd-guide__desc">新版本启动健康检查失败会自动恢复上一版本并提示重试。</div>
          </div>
        </div>
      </section>`;

    const STATES = {
      checking: {
        dock: '检查中',
        heroTone: '',
        icon: 'spinner',
        iconTone: 'brand',
        badges: [{ text: '检查中', tone: 'neutral' }],
        title: '正在检查更新…',
        desc: '正在向更新服务查询 stable 渠道的版本清单…',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '渠道 ' + META.channel, tone: 'neutral' }],
        actions: [{ label: '检查更新', style: 'ink', loading: true }],
        skeleton: true,
        notes: false,
        side: { latest: '—', latestTone: '', lastCheck: '检查中…', result: '—' }
      },
      uptodate: {
        dock: '已是最新',
        heroTone: 'success',
        icon: 'check',
        iconTone: 'success',
        badges: [{ text: '已是最新', tone: 'green' }],
        title: '已是最新版本',
        desc: '当前版本 v0.2.4 已是 stable 渠道最新版本，无需更新。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '渠道 ' + META.channel, tone: 'neutral' }, { text: '上次检查 ' + META.lastCheck, tone: 'plain' }],
        actions: [{ label: '重新检查', style: 'secondary', icon: 'refresh', action: 'check' }],
        notes: false,
        side: { latest: 'v0.2.4', latestTone: '', lastCheck: META.lastCheck, result: '已是最新' }
      },
      graymiss: {
        dock: '灰度未命中',
        heroTone: 'success',
        icon: 'check',
        iconTone: 'success',
        badges: [{ text: '已是最新', tone: 'green' }, { text: '灰度未命中', tone: 'neutral' }],
        title: '已是最新版本',
        desc: '当前版本 v0.2.4 已是当前渠道最新可用版本。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '渠道 ' + META.channel, tone: 'neutral' }, { text: '上次检查 ' + META.lastCheck, tone: 'plain' }],
        actions: [{ label: '重新检查', style: 'secondary', icon: 'refresh', action: 'check' }],
        note: { tone: '', icon: 'info', html: '<strong>本次未命中服务端灰度发布范围。</strong>灰度按匿名安装标识稳定分桶，属于正常的渐进发布策略；后续扩大灰度后再次检查即可获取新版本，当前版本功能不受影响。' },
        notes: false,
        side: { latest: 'v0.2.5 · 未命中灰度', latestTone: '', lastCheck: META.lastCheck, result: '已是最新（灰度未命中）' }
      },
      available: {
        dock: '可更新',
        heroTone: '',
        icon: 'download',
        iconTone: 'brand',
        badges: [{ text: '可选更新', tone: 'brand' }],
        title: '发现新版本 v0.2.5',
        desc: '新版本 v0.2.5 可用，大小 75.0 MB。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.2.5', tone: 'brand mono' }, { text: '渠道 ' + META.channel, tone: 'neutral' }],
        actions: [
          { label: '立即更新', style: 'ink', arrow: true, action: 'install' },
          { label: '跳过本次', style: 'secondary', action: 'skip' }
        ],
        note: { tone: 'info', icon: 'info', html: '安装时自动暂停远控会话；重启完成后自动重连。可跳过本次，下次启动仍会提示。' },
        notes: true,
        notesHtml: NOTES_025,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '发现新版本' }
      },
      ready: {
        dock: '已就绪',
        heroTone: '',
        icon: 'check',
        iconTone: 'brand',
        badges: [{ text: '已就绪', tone: 'brand' }, { text: '已校验', tone: 'green' }],
        title: '更新已就绪',
        desc: '更新包已下载并通过 SHA-256 校验，点击「立即更新」安装并重启。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.2.5', tone: 'brand mono' }, { text: '75.0 MB', tone: 'neutral' }],
        actions: [
          { label: '立即更新', style: 'ink', arrow: true, action: 'install' },
          { label: '稍后（跳过本次）', style: 'secondary', action: 'skip' }
        ],
        note: { tone: 'info', icon: 'info', html: '更新包已校验通过并暂存；安装时会暂停远控会话，完成后自动重连。' },
        progress: { stepsDone: 2, stepActive: 0, stateText: '下载并校验完成', stateIcon: 'check', detail: 'SHA-256 已校验', indeterminate: false, noBar: true },
        notes: true,
        notesHtml: NOTES_025,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '已就绪' }
      },
      downloading: {
        dock: '下载中',
        heroTone: '',
        icon: 'download',
        iconTone: 'brand',
        badges: [{ text: '正在下载', tone: 'brand' }],
        title: '正在下载 v0.2.5',
        desc: '更新包下载完成后会自动进行 SHA-256 校验。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.2.5', tone: 'brand mono' }, { text: '75.0 MB', tone: 'neutral' }],
        actions: [],
        progress: { stepsDone: 0, stepActive: 1, percent: 42, detail: '31.5 / 75.0 MB · 4.8 MB/s', indeterminate: false },
        notes: true,
        notesHtml: NOTES_025,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '下载中 42%' }
      },
      verifying: {
        dock: '校验中',
        heroTone: '',
        icon: 'shield',
        iconTone: 'brand',
        badges: [{ text: '正在校验', tone: 'brand' }],
        title: '正在校验 v0.2.5',
        desc: '正在校验更新包完整性，校验通过后才会安装；失败不会替换当前版本。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.2.5', tone: 'brand mono' }, { text: '75.0 MB', tone: 'neutral' }],
        actions: [],
        progress: { stepsDone: 1, stepActive: 2, stateText: '正在校验 SHA-256…', detail: '请勿关闭客户端', indeterminate: true },
        notes: true,
        notesHtml: NOTES_025,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '校验中' }
      },
      installing: {
        dock: '安装中',
        heroTone: '',
        icon: 'spinner',
        iconTone: 'brand',
        badges: [{ text: '正在安装', tone: 'brand' }],
        title: '正在更新…',
        desc: '正在暂停远控会话并启动辅助替换进程，应用将自动重启…',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.2.5', tone: 'brand mono' }],
        actions: [],
        note: { tone: 'info', icon: 'info', html: '如存在活跃远控会话，将自动暂停并在重启完成后重连；请勿强制结束进程或关机。' },
        progress: { stepsDone: 2, stepActive: 3, stateText: '正在准备重启…', detail: '即将自动重启', indeterminate: true },
        notes: false,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '正在安装…' }
      },
      failed: {
        dock: '失败可重试',
        heroTone: 'error',
        icon: 'warn',
        iconTone: 'danger',
        badges: [{ text: '更新失败', tone: 'red' }, { text: '未替换当前版本', tone: 'neutral' }],
        title: '更新失败',
        desc: '下载中断：连接超时（已保留已下载部分，可重试续传）。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '目标 v0.2.5', tone: 'neutral' }, { text: '上次检查 ' + META.lastCheck, tone: 'plain' }],
        actions: [{ label: '重试', style: 'ink', icon: 'refresh', action: 'retry' }],
        note: { tone: 'danger', icon: 'warn', html: '<strong>当前版本 v0.2.4 未被替换，可安全重试。</strong>若哈希或大小校验失败，会自动丢弃不可信更新包并重新下载。' },
        notes: true,
        notesHtml: NOTES_025,
        side: { latest: 'v0.2.5', latestTone: 'brand', lastCheck: META.lastCheck, result: '失败 · 可重试', resultTone: 'danger' }
      },
      forced: {
        dock: '强制更新',
        variant: 'forced',
        heroTone: 'forced',
        icon: 'lock',
        iconTone: 'warn',
        badges: [{ text: '强制更新 · 不可跳过', tone: 'amber' }, { text: '安全更新', tone: 'amber' }],
        title: '需要更新到 v0.3.0',
        desc: '当前版本 v0.2.4 低于最低兼容版本 v0.2.5，更新后才能继续发起或接受远控连接。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.3.0', tone: 'amber mono' }, { text: '78.2 MB', tone: 'neutral' }],
        actions: [{ label: '立即更新', style: 'ink', arrow: true, action: 'install-forced' }],
        note: { tone: 'warn', icon: 'lock', html: '<strong>强制更新不可跳过。</strong>安装时会自动暂停远控会话并在完成后重连；未完成更新前无法发起新的远控。' },
        notes: true,
        notesHtml: NOTES_030,
        notesBadge: '强制更新',
        side: { latest: 'v0.3.0', latestTone: 'brand', lastCheck: META.lastCheck, minCompat: 'v0.2.5', forced: true, result: '强制更新', resultTone: 'warn' }
      },
      skipped: {
        dock: '已跳过',
        heroTone: '',
        icon: 'skip',
        iconTone: 'muted',
        badges: [{ text: '已跳过本次更新', tone: 'neutral' }],
        title: '已跳过 v0.2.5',
        desc: '本次更新已跳过，可随时重新检查，或在下次启动时再次获取。',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '已跳过 v0.2.5', tone: 'neutral' }, { text: '上次检查 ' + META.lastCheck, tone: 'plain' }],
        actions: [{ label: '重新检查', style: 'secondary', icon: 'refresh', action: 'check' }],
        note: { tone: '', icon: 'info', html: '下次启动会自动再次检查；若该版本被服务端标记为强制更新，将不会保留跳过状态。' },
        notes: false,
        side: { latest: 'v0.2.5', latestTone: '', lastCheck: META.lastCheck, result: '已跳过' }
      }
    };

    const DOCK_ORDER = ['checking', 'uptodate', 'available', 'downloading', 'verifying', 'ready', 'installing', 'failed', 'forced', 'graymiss', 'skipped'];

    const mainCol = $('#upd-main');
    const sideCol = $('#upd-side');
    const dock = $('#proto-dock');
    let currentState = 'available';
    let flowToken = 0;

    /* 右侧信息卡（静态骨架 + 动态行） */
    function renderSide(side) {
      const rows = [];
      rows.push(row('当前版本', META.current, 'brand mono'));
      rows.push(row('最新版本', side.latest, side.latestTone));
      rows.push(row('更新渠道', META.channel + ' · win-x64'));
      rows.push(row('上次检查', side.lastCheck));
      if (side.forced) {
        rows.push(row('最低兼容版本', side.minCompat, 'warn'));
        rows.push(row('更新类型', '强制更新 · 不可跳过', 'warn'));
      }
      rows.push(row('上次结果', side.result || '—', side.resultTone || (side.forced ? 'warn' : '')));
      rows.push(row('更新服务', META.manifestBase, 'mono'));
      sideCol.innerHTML = `
        <section class="upd-card upd-side" aria-label="版本信息">
          <div class="upd-side__brand">
            <span class="upd-side__logo">${SVG.logo}</span>
            <div>
              <div class="upd-side__name">P2PRemote 客户端</div>
              <div class="upd-side__sub">Windows x64 · .NET 10 自包含</div>
            </div>
            <span class="upd-side__ver">${META.current}</span>
          </div>
          <div class="upd-side__rows">${rows.join('')}</div>
          <div class="upd-side__security">
            ${SVG.shield}
            <span>仅信任 HTTPS 清单与 HTTPS 下载地址；下载完成校验 SHA-256 与文件大小，校验失败不会替换当前版本。</span>
          </div>
        </section>
        ${sideGuide}`;
    }
    function row(label, value, tone) {
      return `<div class="upd-row"><span class="upd-row__label">${esc(label)}</span><span class="upd-row__value ${tone ? 'upd-row__value--' + tone : ''}">${esc(value)}</span></div>`;
    }

    function iconTile(state) {
      if (state.icon === 'spinner') {
        return `<div class="upd-icon upd-icon--${state.iconTone}"><span class="upd-ring" role="progressbar" aria-label="处理中"></span></div>`;
      }
      return `<div class="upd-icon upd-icon--${state.iconTone}">${SVG[state.icon] || SVG.info}</div>`;
    }

    function badgeHtml(b) {
      return `<span class="upd-pill upd-pill--${b.tone.replace(' ', ' upd-pill--')}">${esc(b.text)}</span>`;
    }

    function metaHtml(meta) {
      if (!meta || !meta.length) return '';
      return '<div class="upd-hero__meta">' + meta.map((m, i) => {
        if (m.tone === 'plain') return `<span>${esc(m.text)}</span>`;
        if (m.tone === 'neutral' && m.text.startsWith('渠道')) return `<span class="upd-pill upd-pill--neutral">${esc(m.text)}</span>`;
        if (m.tone === 'neutral') return `<span class="upd-pill upd-pill--neutral">${esc(m.text)}</span>`;
        const classes = m.tone.split(' ').map((t) => 'upd-pill--' + t).join(' ');
        return `<span class="upd-pill ${classes}">${esc(m.text)}</span>`;
      }).join('') + '</div>';
    }

    function actionsHtml(actions) {
      if (!actions || !actions.length) return '';
      return actions.map((a) => {
        let cls = 'btn upd-btn';
        if (a.style === 'ink') cls += ' btn--ink';
        else if (a.style === 'secondary') cls += ' btn--secondary';
        else cls += ' btn--ghost';
        if (a.loading) cls += ' is-loading';
        const icon = a.icon ? SVG[a.icon] : '';
        const arrow = a.arrow ? SVG.arrow : '';
        const data = a.action ? ` data-upd-action="${a.action}"` : '';
        const aria = a.loading ? ' aria-disabled="true" aria-busy="true"' : '';
        return `<button class="${cls}" type="button"${data}${aria}>${icon}<span>${esc(a.label)}</span>${arrow}</button>`;
      }).join('');
    }

    function stepsHtml(progress) {
      const done = progress.stepsDone || 0;
      const active = progress.stepActive || 0;
      const labels = ['下载', '校验', '安装'];
      let html = '<div class="upd-steps" aria-label="更新进度步骤">';
      labels.forEach((label, i) => {
        const idx = i + 1;
        const state = idx <= done ? 'is-done' : idx === active ? 'is-active' : '';
        const inner = idx <= done ? SVG.checkBold : String(idx);
        html += `<span class="upd-step ${state}"><span class="upd-step__dot">${inner}</span><span class="upd-step__label">${label}</span></span>`;
        if (i < labels.length - 1) {
          html += `<span class="upd-step__line ${idx <= done ? 'is-done' : ''}"><i></i></span>`;
        }
      });
      html += '</div>';
      return html;
    }

    function progressHtml(p) {
      if (!p) return '';
      let row;
      if (typeof p.percent === 'number') {
        row = `<div class="upd-progress__row">
            <div class="upd-progress__value"><span id="upd-pct">${Math.round(p.percent)}</span><small>%</small></div>
            <div class="upd-progress__detail" id="upd-detail">${esc(p.detail || '')}</div>
          </div>`;
      } else {
        row = `<div class="upd-progress__row">
            <div class="upd-progress__state">${p.stateIcon === 'check' ? SVG.checkBold : ''}<span>${esc(p.stateText || '')}</span></div>
            <div class="upd-progress__detail">${esc(p.detail || '')}</div>
          </div>`;
      }
      const bar = p.noBar ? '' : `<div class="upd-bar ${p.indeterminate ? 'upd-bar--indeterminate' : ''}" role="progressbar" aria-valuemin="0" aria-valuemax="100" ${typeof p.percent === 'number' ? `aria-valuenow="${Math.round(p.percent)}"` : ''}>
          <div class="upd-bar__fill" id="upd-fill" style="width:${typeof p.percent === 'number' ? Math.round(p.percent) : 0}%"></div>
        </div>`;
      return `<div class="upd-progress">${stepsHtml(p)}${row}${bar}</div>`;
    }

    function notesHtml(state) {
      if (!state.notes || !state.notesHtml) return '';
      return `<section class="upd-card upd-notes">
        <div class="upd-card__head">
          <div class="upd-card__title">${SVG.history}更新说明</div>
          <div style="display:flex;align-items:center;gap:8px">
            ${state.notesBadge ? `<span class="upd-pill upd-pill--amber">${esc(state.notesBadge)}</span>` : ''}
            <span class="upd-card__hint">${state.variant === 'forced' ? 'v0.3.0 · 78.2 MB · 2026-12-28' : 'v0.2.5 · 75.0 MB · 2026-12-28'}</span>
          </div>
        </div>
        <div class="upd-notes__body">${state.notesHtml}</div>
        <div class="upd-notes__foot">${SVG.lock}<span>更新说明来自 HTTPS 清单，仅按纯文本 / 受控 Markdown 渲染，不执行任何原始 HTML。</span></div>
      </section>`;
    }

    function skeletonHtml() {
      return `<section class="upd-card upd-skeleton" aria-hidden="true">
        <div class="upd-skel-line upd-skel-line--title"></div>
        <div class="upd-skel-line upd-skel-line--w80"></div>
        <div class="upd-skel-line upd-skel-line--w62"></div>
        <div class="upd-skel-line upd-skel-line--w48"></div>
      </section>`;
    }

    function render(stateKey, opts) {
      let state = STATES[stateKey];
      if (!state) return;
      if (opts && opts.fields) state = Object.assign({}, state, opts.fields);
      currentState = stateKey;
      const noteHtml = state.note ? `<div class="upd-note ${state.note.tone ? 'upd-note--' + state.note.tone : ''}">${SVG[state.note.icon] || SVG.info}<span>${state.note.html}</span></div>` : '';
      const heroTone = state.heroTone ? 'upd-hero--' + state.heroTone : '';
      mainCol.innerHTML = `
        <section class="upd-card upd-hero ${heroTone} upd-swap" aria-live="polite" aria-busy="${!!state.skeleton}">
          <div class="upd-hero__top">
            ${iconTile(state)}
            <div class="upd-hero__copy">
              <div class="upd-hero__badges">${(state.badges || []).map(badgeHtml).join('')}</div>
              <h2 class="upd-hero__title">${esc(state.title)}</h2>
              <p class="upd-hero__desc">${esc(state.desc)}</p>
              ${metaHtml(state.meta)}
            </div>
            <div class="upd-hero__actions">${actionsHtml(state.actions)}</div>
          </div>
          ${noteHtml}
          ${progressHtml(state.progress)}
        </section>
        ${state.skeleton ? skeletonHtml() : ''}
        ${state.notes ? notesHtml(state) : ''}`;
      renderSide(state.side);
      $$('.proto-dock__btn', dock).forEach((b) => b.classList.toggle('is-active', b.dataset.setState === stateKey));
      if (opts && opts.history !== false) {
        try { if (history.replaceState) history.replaceState(null, '', '?state=' + stateKey); } catch (e) { /* file:// 预览忽略 */ }
      }
      bindActions();
    }

    function bindActions() {
      $$('[data-upd-action]', mainCol).forEach((btn) => {
        btn.addEventListener('click', () => {
          const action = btn.dataset.updAction;
          if (action === 'check' || action === 'retry') {
            flowCheck();
          } else if (action === 'skip') {
            render('skipped');
            toast('已跳过本次更新 v0.2.5；可随时重新检查或下次启动再更新', 'info', 2600);
          } else if (action === 'install' || action === 'install-forced') {
            flowInstall(action === 'install-forced');
          }
        });
      });
    }

    /* 交互流程模拟：检查 → 下载 → 校验 → 就绪/安装 */
    function flowCheck() {
      const token = ++flowToken;
      render('checking');
      window.setTimeout(() => {
        if (token !== flowToken) return;
        render('available');
        toast('发现新版本 v0.2.5（75.0 MB）', 'info', 2200);
      }, 1200);
    }

    function flowInstall(forced) {
      const token = ++flowToken;
      render('downloading', { fields: {
        progress: Object.assign({}, STATES.downloading.progress, { percent: 0, detail: '0.0 / 75.0 MB · 0.0 MB/s' })
      } });
      // 进度动画只更新进度字段，避免每帧重建 DOM
      const fill = $('#upd-fill');
      const pct = $('#upd-pct');
      const detail = $('#upd-detail');
      const start = performance.now();
      const duration = 3600;
      function tick(now) {
        if (token !== flowToken) return;
        const t = Math.min(1, (now - start) / duration);
        const p = Math.round(t * 100);
        if (fill) fill.style.width = p + '%';
        if (pct) pct.textContent = String(p);
        if (detail) {
          const mb = (75.0 * t).toFixed(1);
          const speed = (4.0 + Math.sin(t * 10) * 0.8).toFixed(1);
          detail.textContent = mb + ' / 75.0 MB · ' + speed + ' MB/s';
        }
        if (t < 1) {
          requestAnimationFrame(tick);
        } else {
          window.setTimeout(() => {
            if (token !== flowToken) return;
            render('verifying');
            window.setTimeout(() => {
              if (token !== flowToken) return;
              if (forced) {
                render('forced');
                // forced：校验通过后自动进入安装（对齐 AutoInstallForced = true）
                window.setTimeout(() => {
                  if (token !== flowToken) return;
                  showInstallingForced(token);
                }, 900);
              } else {
                render('ready');
                toast('更新包已下载并通过校验，可点击「立即更新」', 'success', 2400);
              }
            }, 1500);
          }, 260);
        }
      }
      requestAnimationFrame(tick);
    }

    function showInstallingForced(token) {
      void token;
      render('forced', { fields: {
        icon: 'spinner',
        iconTone: 'brand',
        badges: [{ text: '强制更新 · 正在安装', tone: 'amber' }],
        title: '正在更新…',
        desc: '强制更新已通过校验，正在暂停远控会话并准备重启安装…',
        meta: [{ text: META.current, tone: 'brand mono' }, { text: '→', tone: 'plain' }, { text: 'v0.3.0', tone: 'amber mono' }],
        actions: [],
        note: { tone: 'warn', icon: 'lock', html: '正在准备重启安装；请勿强制结束进程。重启完成后将自动重连远控会话。' },
        progress: { stepsDone: 2, stepActive: 3, stateText: '正在准备重启…', detail: '即将自动重启', indeterminate: true },
        notes: false
      } });
    }

    // 状态切换条
    dock.innerHTML = '<span class="proto-dock__label">原型状态</span>' +
      DOCK_ORDER.map((key) => `<button class="proto-dock__btn" type="button" data-set-state="${key}">${esc(STATES[key].dock)}</button>`).join('');
    $$('.proto-dock__btn', dock).forEach(( btn) => {
      btn.addEventListener('click', () => {
        flowToken++;
        render(btn.dataset.setState);
      });
    });

    // 其他 Tab 点击提示（原型只演示软件更新）
    $$('.tab[data-demo-tab]').forEach((tab) => {
      tab.addEventListener('click', () => {
        toast('本原型聚焦「软件更新」Tab；其余 4 个 Tab 见 settings.html', 'info', 2400);
      });
    });

    // 初始化
    const params = new URLSearchParams(location.search);
    const initial = STATES[params.get('state')] ? params.get('state') : 'available';
    render(initial, { history: false });
  }

  /* ==========================================================================
     B. 远控窗口更新横幅（remote-update.html）
     ========================================================================== */
  if (page === 'remote-update') {
    const rw = $('#remote-window');
    const banner = $('#upd-banner');
    const dock = $('#proto-dock');
    const errorOverlay = $('#remote-error-overlay');
    const modeText = $('#mode-text');
    const inputText = $('#rt-input-text');
    const inputDot = $('#rt-input-dot');
    const rtDot = $('#rt-dot');
    const ccTrigger = $('#cc-trigger');
    const pauseBtn = $('#rt-pause-btn');

    const BANNERS = {
      none: {
        dock: '常态',
        show: false,
        updating: false,
        reconnecting: false,
        failed: false
      },
      'local-download': {
        dock: '本机更新 · 下载 42%',
        form: 'local',
        icon: 'spinner',
        text: '正在更新 v0.2.5 · 下载 42%',
        chip: '本机',
        progress: 'determinate',
        percent: 42,
        updating: true
      },
      'local-verify': {
        dock: '本机更新 · 校验',
        form: 'local',
        icon: 'spinner',
        text: '正在更新 v0.2.5 · 校验安装包…',
        chip: '本机',
        progress: 'indeterminate',
        updating: true
      },
      'local-restart': {
        dock: '本机更新 · 重启',
        form: 'local',
        icon: 'spinner',
        text: '正在更新到 v0.2.5 · 正在重启客户端…',
        chip: '会话已暂停',
        progress: 'indeterminate',
        updating: true
      },
      'peer-download': {
        dock: '被控端更新 · 下载 68%',
        form: 'peer',
        icon: 'monitor',
        text: '被控端正在更新 v0.2.5 · 68%',
        chip: '被控端',
        progress: 'indeterminate',
        updating: true
      },
      'peer-restart': {
        dock: '被控端更新 · 重启',
        form: 'peer',
        icon: 'monitor',
        text: '被控端正在更新 v0.2.5 · 正在重启…',
        chip: '被控端',
        progress: 'indeterminate',
        updating: true
      },
      reconnect: {
        dock: '恢复连接中',
        form: 'reconnect',
        icon: 'sync',
        text: '被控端正在更新，等待自动重连…',
        chip: '自动重连中',
        chipDot: true,
        progress: 'reconnect',
        updating: true,
        reconnecting: true
      },
      success: {
        dock: '恢复成功（2.4s 后淡出）',
        form: 'success',
        icon: 'check',
        text: '已重新连接 · 被控端已更新至 v0.2.5',
        chip: '',
        progress: 'none',
        updating: false,
        reconnecting: false,
        success: true
      },
      error: {
        dock: '对照：断线卡片',
        show: false,
        updating: false,
        reconnecting: false,
        failed: true
      }
    };

    let currentKey = 'none';

    function apply(key) {
      const b = BANNERS[key];
      if (!b) return;
      currentKey = key;

      rw.classList.toggle('is-updating', !!b.updating);
      rw.classList.toggle('is-reconnecting', !!b.reconnecting);
      rw.classList.add('ui-visible');

      // 顶栏 / 胶囊状态（对齐 RemoteViewModel 派生属性）
      if (modeText) {
        modeText.textContent = b.updating ? '正在更新' : b.failed ? '未连接' : '鼠标控制';
      }
      if (inputText) inputText.textContent = b.updating ? '更新中' : b.failed ? '未连接' : '控制中';
      if (inputDot) inputDot.style.background = b.failed ? 'var(--danger)' : b.updating ? 'var(--text-4)' : 'var(--online)';
      if (rtDot) rtDot.style.background = b.failed ? 'var(--danger)' : b.updating ? 'var(--text-4)' : 'var(--online)';
      if (ccTrigger) {
        ccTrigger.classList.toggle('is-disabled', !!b.updating);
        ccTrigger.setAttribute('aria-disabled', b.updating ? 'true' : 'false');
      }
      if (pauseBtn) pauseBtn.disabled = !!b.updating;

      // 错误卡片（仅与横幅互斥，不并列）
      if (errorOverlay) {
        errorOverlay.hidden = !b.failed;
        errorOverlay.classList.remove('is-enter');
        if (b.failed) {
          void errorOverlay.offsetWidth;
          errorOverlay.classList.add('is-enter');
        }
      }

      // 横幅（默认显示；none / error 显式 show:false）
      if (banner) {
        if (b.show === false) {
          banner.hidden = true;
          banner.dataset.form = '';
          banner.dataset.progress = 'none';
        } else {
          banner.hidden = false;
          banner.dataset.form = b.form;
          banner.dataset.progress = b.progress;
          const iconBox = $('.upd-banner__icon', banner);
          if (b.icon === 'spinner') {
            iconBox.innerHTML = '<span class="upd-banner__spin"></span>';
          } else if (b.icon === 'sync') {
            iconBox.innerHTML = '<span class="upd-banner__sync">' + SVG.sync + '</span>';
          } else {
            iconBox.innerHTML = SVG[b.icon] || SVG.info;
          }
          $('#upd-banner-text').textContent = b.text;
          $('#upd-banner-text').title = b.text;
          const chip = $('#upd-banner-chip');
          if (b.chip) {
            chip.hidden = false;
            chip.innerHTML = (b.chipDot ? '<span class="dot"></span>' : '') + esc(b.chip);
          } else {
            chip.hidden = true;
            chip.innerHTML = '';
          }
          const track = $('.upd-banner__track', banner);
          track.hidden = b.progress === 'none';
          const fill = $('#upd-banner-fill');
          if (b.progress === 'determinate') {
            fill.style.width = (b.percent || 0) + '%';
          } else {
            fill.style.width = '';
          }
          // 重播进入动效
          banner.classList.remove('is-enter');
          void banner.offsetWidth;
          banner.classList.add('is-enter');
        }
      }

      $$('.proto-dock__btn', dock).forEach((btn) => btn.classList.toggle('is-active', btn.dataset.banner === key));
      try { if (history.replaceState) history.replaceState(null, '', '?state=' + key); } catch (e) { /* file:// 预览忽略 */ }
    }

    const ORDER = ['none', 'local-download', 'local-verify', 'local-restart', 'peer-download', 'peer-restart', 'reconnect', 'success', 'error'];
    dock.innerHTML = '<span class="proto-dock__label">横幅形态</span>' +
      ORDER.map((key) => `<button class="proto-dock__btn" type="button" data-banner="${key}">${esc(BANNERS[key].dock)}</button>`).join('');
    $$('.proto-dock__btn', dock).forEach((btn) => {
      btn.addEventListener('click', () => apply(btn.dataset.banner));
    });

    const params = new URLSearchParams(location.search);
    const initial = BANNERS[params.get('state')] ? params.get('state') : 'peer-download';
    apply(initial);
  }
})();
