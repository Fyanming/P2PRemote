/* ==========================================================================
   P2PRemote · Agent 操作原型交互
   纯原生 JS，无构建依赖；依赖 app.js 提供的 window.P2P.toast（缺失时降级）。
   ========================================================================== */
(function () {
  'use strict';

  const $ = (sel, root = document) => root.querySelector(sel);
  const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
  const esc = (str) => String(str).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const toast = (msg, type, dur) => {
    if (window.P2P && typeof window.P2P.toast === 'function') window.P2P.toast(msg, type || 'info', dur);
  };
  const copyText = (text, okMsg) => {
    const done = () => toast(okMsg || '已复制', 'success', 1800);
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done).catch(done);
    } else {
      done();
    }
  };

  const ICONS = {
    check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg>',
    x: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><path d="M6 6l12 12M18 6 6 18"/></svg>',
    clock: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7.5V12l3 1.8"/></svg>'
  };

  const DEFAULT_STATE = {
    'c-settings': 'off',
    'c-sessions': 'running',
    'h-settings': 'off',
    'h-confirm': 'normal',
    'h-indicator': 'running'
  };

  let activeScene = null;
  let activeState = null;
  const timers = { stream: null, elapsed: null, wait: null, confirm: null, indicator: null, cancel: null };

  function clearTimer(key) {
    if (timers[key]) {
      clearInterval(timers[key]);
      clearTimeout(timers[key]);
      timers[key] = null;
    }
  }
  function stopAllTimers() {
    Object.keys(timers).forEach(clearTimer);
  }
  function safeHash(hash) {
    try { history.replaceState(null, '', hash); } catch (e) { /* file:// 下忽略 */ }
  }

  /* ======================================================================
     场景 / 状态切换
     ====================================================================== */
  function showScene(sceneId, state, opts = {}) {
    const scene = $(`.scene[data-scene="${sceneId}"]`);
    if (!scene) return;
    stopAllTimers();
    closeAllModalOverlays();
    closeTrayMenu();
    $$('.scene').forEach((s) => { s.hidden = s !== scene; });
    $$('[data-scene-target]').forEach((b) => b.classList.toggle('is-active', b.dataset.sceneTarget === sceneId));
    activeScene = sceneId;
    const st = state || DEFAULT_STATE[sceneId] || null;
    setSceneState(sceneId, st, { skipHash: true });
    if (!opts.keepHash) safeHash('#' + sceneId + (st ? '/' + st : ''));
    if (opts.scroll !== false) window.scrollTo(0, 0);
  }

  function setSceneState(sceneId, state, opts = {}) {
    const scene = $(`.scene[data-scene="${sceneId}"]`);
    if (!scene) return;
    activeScene = sceneId;
    activeState = state;
    scene.dataset.state = state || '';
    $$(`.state-btn[data-state-target="${sceneId}"]`).forEach((b) => {
      b.classList.toggle('is-active', b.dataset.state === state);
    });
    $$(`[data-state-panel^="${sceneId}:"]`, scene).forEach((p) => {
      p.hidden = p.dataset.statePanel !== `${sceneId}:${state}`;
    });
    if (!opts.skipHash) safeHash('#' + sceneId + (state ? '/' + state : ''));
    onSceneState(sceneId, state);
  }

  function onSceneState(sceneId, state) {
    clearTimer('confirm');
    clearTimer('stream');
    clearTimer('elapsed');
    clearTimer('wait');
    clearTimer('indicator');
    clearTimer('cancel');

    if (sceneId === 'c-sessions') {
      resetCancelButtons();
      if (state === 'running') startStream();
      if (state === 'waiting') startWait();
    } else if (sceneId === 'h-settings') {
      applyHostSettings(state);
    } else if (sceneId === 'h-confirm') {
      const panel = activeConfirmPanel();
      if (panel) resetConfirm(panel);
    } else if (sceneId === 'h-indicator') {
      applyIndicator(state);
    }
  }

  /* ======================================================================
     通用：data-goto / data-copy-text / data-toast 兜底 / 弹窗
     ====================================================================== */
  document.addEventListener('click', (e) => {
    const goto = e.target.closest('[data-goto]');
    if (goto) {
      e.preventDefault();
      showScene(goto.dataset.goto, goto.dataset.gotoState || null);
      return;
    }
    const copyEl = e.target.closest('[data-copy-text]');
    if (copyEl) {
      copyText(copyEl.dataset.copyText, copyEl.dataset.copyMsg || '已复制到剪贴板');
    }
  });

  // 原型外壳的 hash 链接（a[href^="#"] 且无 data-goto）
  $$('a[href^="#"]').forEach((a) => {
    if (a.dataset.goto) return;
    a.addEventListener('click', (e) => {
      const id = a.getAttribute('href').slice(1);
      if ($(`.scene[data-scene="${id}"]`)) { e.preventDefault(); showScene(id, null); }
    });
  });

  let modalOkCb = null;

  function openModal(windowEl, overlayName, opts) {
    const ov = $(`[data-overlay="${overlayName}"]`, windowEl);
    if (!ov) return;
    const title = $('.modal__title', ov);
    const desc = $('.modal__desc', ov);
    const body = $('.modal__body', ov);
    const ok = $('[data-confirm-ok]', ov);
    if (title) title.textContent = opts.title || '确认操作';
    if (desc) desc.textContent = opts.desc || '';
    if (body) body.innerHTML = opts.bodyHtml || '';
    if (ok) {
      ok.textContent = opts.okText || '确认';
      ok.className = 'btn ' + (opts.okClass || 'btn--ink');
    }
    modalOkCb = opts.onOk || null;
    ov._cancelCb = opts.onCancel || null;
    ov.hidden = false;
    const focusEl = $('[data-confirm-cancel]', ov);
    if (focusEl) setTimeout(() => focusEl.focus(), 60);
  }
  function closeModal(ov) {
    if (!ov) return;
    ov.hidden = true;
    modalOkCb = null;
    ov._cancelCb = null;
  }
  function closeAllModalOverlays() {
    $$('.scene-overlay[data-overlay]').forEach((ov) => {
      if (ov.dataset.overlay === 'c-auth-modal') return;
      ov.hidden = true;
    });
    modalOkCb = null;
  }

  function modalList(items, warn) {
    return '<div class="modal-list">' + items.map((it) =>
      `<div class="modal-list__item${warn ? ' modal-list__item--warn' : ''}"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg><span>${it}</span></div>`
    ).join('') + '</div>';
  }

  document.addEventListener('click', (e) => {
    const ok = e.target.closest('[data-confirm-ok]');
    if (ok) {
      const ov = ok.closest('.scene-overlay[data-overlay]');
      const cb = modalOkCb;
      closeModal(ov);
      if (cb) cb();
      return;
    }
    const cancel = e.target.closest('[data-confirm-cancel]');
    if (cancel) {
      const ov = cancel.closest('.scene-overlay[data-overlay]');
      const cb = ov && ov._cancelCb;
      closeModal(ov);
      if (cb) cb();
      return;
    }
    if (e.target.matches('.scene-overlay[data-overlay]')) {
      const ov = e.target;
      if (ov.dataset.overlay === 'c-auth-modal') { handleAuthDeny(); return; }
      const cb = ov._cancelCb;
      closeModal(ov);
      if (cb) cb();
    }
  });

  /* ======================================================================
     C1 · 控制端设置 › Agent 接入
     ====================================================================== */
  const TOKEN_MASK_PREFIX = '••••••••••••••••••••••••••••••••••••••••••••••••••••••••••••';

  function openCConfirm(opts) {
    openModal($('#c-settings-window'), 'c-settings-confirm', opts);
  }

  $$('[data-api-switch]').forEach((btn) => {
    btn.addEventListener('click', () => {
      const scene = btn.closest('.scene');
      const state = scene ? scene.dataset.state : 'off';
      if (state === 'off') {
        openCConfirm({
          title: '启用 Agent 接入？',
          desc: '启用后，本机 Harness 可通过回环接口提交命令作业；P2PRemote 不会内置任何模型。',
          bodyHtml: modalList([
            '仅监听 <code>127.0.0.1:47821</code>，不对外网开放',
            '自动生成 64 位 hex Token（仅本页显示 / 复制 / 轮换）',
            '允许设备默认为空（空选 = 全部拒绝），需再勾选同账号设备',
            '每条命令仍需被控端本机逐条确认；管理员默认关闭；无无人值守'
          ]),
          okText: '启用并生成 Token',
          onOk: () => {
            setSceneState('c-settings', 'on');
            toast('Agent 接入已启用，已生成 Token（指纹 …9f2c）', 'success', 2600);
          }
        });
      } else {
        openCConfirm({
          title: '停用 Agent 接入？',
          desc: '将断开当前 Harness 连接并取消运行中作业；Token 保留，重新启用后继续有效。',
          bodyHtml: modalList([
            '已连接的 Harness 会立即断开（连接关闭）',
            '运行中作业将收到 <code>exec_cancel</code> 并终止进程树',
            '设备范围与 Token 不会丢失'
          ], true),
          okText: '停用接入',
          onOk: () => {
            setSceneState('c-settings', 'off');
            toast('Agent 接入已停用', 'info', 2200);
          }
        });
      }
    });
  });

  document.addEventListener('click', (e) => {
    const reveal = e.target.closest('[data-token-reveal]');
    if (reveal) {
      const box = reveal.closest('.token-box');
      const val = box && $('[data-token-value]', box);
      if (!val) return;
      const masked = val.classList.toggle('is-masked');
      val.textContent = masked ? (val.dataset.masked || TOKEN_MASK_PREFIX + '9f2c') : (val.dataset.plain || '');
      reveal.setAttribute('aria-label', masked ? '显示 Token' : '隐藏 Token');
      return;
    }
    const copyTok = e.target.closest('[data-copy-token]');
    if (copyTok) {
      const scope = copyTok.closest('[data-state-panel]') || copyTok.closest('.app-window');
      const val = scope && $('[data-token-value]', scope);
      if (val) copyText(val.dataset.plain || '', '已复制 Token（请勿泄露）');
      return;
    }
    const rotate = e.target.closest('[data-rotate-token]');
    if (rotate) {
      openCConfirm({
        title: '轮换 Token？',
        desc: '轮换后旧 Token 立即失效，已连接的 Harness 会被断开（401 TOKEN_INVALID），需要把新 Token 更新到 Harness 后重连。',
        bodyHtml: modalList([
          '旧 Token 立即失效，无法恢复',
          '已授权 Harness 需重新确认（首次接入授权）',
          '允许设备范围保持不变',
          '审计会记录一次轮换与 401 拒绝事件，不记录 Token 内容'
        ], true),
        okText: '轮换 Token',
        onOk: () => {
          setSceneState('c-settings', 'rotated');
          toast('Token 已轮换，旧 Token 立即失效', 'warn', 2800);
        }
      });
      return;
    }
    const revoke = e.target.closest('[data-revoke-harness]');
    if (revoke) {
      openCConfirm({
        title: '撤销 Harness 授权？',
        desc: '撤销后该 Harness 会被立即断开；下次连接需重新在本机确认设备范围。Token 仍然有效。',
        okText: '撤销授权',
        onOk: () => {
          const row = revoke.closest('[data-harness-row]');
          if (row) {
            row.outerHTML = '<div class="token-empty"><span class="token-empty__icon" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="5" width="18" height="14" rx="3"/><path d="m7 9 3 3-3 3M13 15h4"/></svg></span><div>没有已授权的 Harness。新的 Harness 首次携带有效 Token 连接时，会再次弹出「新的 Harness 请求接入」。</div></div>';
          }
          toast('已撤销 Harness 授权；下次连接需重新授权', 'info', 2400);
        }
      });
      return;
    }
    const upd = e.target.closest('[data-check-update]');
    if (upd) {
      toast('当前版本 v0.2.0，需 v0.4.0：请从发布页下载新版客户端（原型演示）', 'warn', 3200);
    }
  });

  function refreshDeviceScope(scope) {
    const card = scope.closest('.settings-card');
    const checks = $$('[data-device-check]', scope);
    const n = checks.filter((c) => c.checked).length;
    const count = card && $('[data-device-count]', card);
    const note = card && $('[data-device-note]', card);
    if (count) count.textContent = `已选 ${n} / ${checks.length} 台`;
    if (note) {
      note.textContent = n === 0
        ? '当前未允许任何设备（空选 = 全部拒绝，返回 403 DEVICE_NOT_ALLOWED）'
        : '仅同账号设备可被操作；未勾选的设备返回 403 DEVICE_NOT_ALLOWED。';
      note.style.color = n === 0 ? '#9b6b00' : '';
      note.style.fontWeight = n === 0 ? '650' : '';
    }
  }
  $$('[data-device-scope]').forEach((scope) => {
    scope.addEventListener('change', (e) => {
      if (e.target.matches('[data-device-check]')) refreshDeviceScope(scope);
    });
    refreshDeviceScope(scope);
  });

  /* ======================================================================
     C2 · 控制端 Agent 会话
     ====================================================================== */
  const STREAM_LINES = [
    { t: 'PS C:\\Users\\me> Get-ChildItem -Force', cls: '' },
    { t: '', cls: '' },
    { t: '    目录: C:\\Users\\me', cls: '' },
    { t: '', cls: '' },
    { t: 'Mode                 LastWriteTime         Length Name', cls: '' },
    { t: '----                 -------------         ------ ----', cls: '' },
    { t: 'd--h--         2026/12/20     14:22                .git', cls: '' },
    { t: 'd-----         2026/12/26     09:10                Desktop', cls: '' },
    { t: 'd-----         2026/12/25     21:40                Documents', cls: '' },
    { t: 'd-----         2026/12/26     08:00                Downloads', cls: '' },
    { t: '-a----         2026/12/18     11:02            842 .gitconfig', cls: '' },
    { t: '-a----         2026/12/24     19:30           1204 notes.md', cls: '' }
  ];

  function fmtBytes(n) {
    if (n < 1024) return n + ' B';
    return (n / 1024).toFixed(1) + ' KB';
  }

  function startStream() {
    const panel = $('[data-state-panel="c-sessions:running"]');
    if (!panel) return;
    const body = $('[data-stream-body]', panel);
    if (!body) return;
    body.innerHTML = '';
    let i = 0;
    let bytes = 0;
    const t0 = Date.now();
    const bytesEl = $('[data-stream-bytes]', panel);
    const elapsedEl = $('[data-stream-elapsed]', panel);
    const addLine = (line) => {
      const span = document.createElement('span');
      span.className = 'agent-term__line is-new' + (line.cls ? ' ' + line.cls : '');
      span.textContent = line.t;
      body.appendChild(span);
      body.scrollTop = body.scrollHeight;
      bytes += line.t.length + 1;
      if (bytesEl) bytesEl.textContent = fmtBytes(bytes);
    };
    addLine(STREAM_LINES[0]);
    i = 1;
    timers.stream = setInterval(() => {
      if (i < STREAM_LINES.length) {
        addLine(STREAM_LINES[i]);
        i++;
      } else if (!body.querySelector('.cursor-line')) {
        const c = document.createElement('span');
        c.className = 'agent-term__line cursor-line';
        c.innerHTML = '<span class="agent-term__cursor"></span>';
        body.appendChild(c);
        body.scrollTop = body.scrollHeight;
      }
    }, 380);
    timers.elapsed = setInterval(() => {
      if (elapsedEl) elapsedEl.textContent = ((Date.now() - t0) / 1000).toFixed(1) + 's';
    }, 100);
  }

  function startWait() {
    const panel = $('[data-state-panel="c-sessions:waiting"]');
    if (!panel) return;
    const wrap = $('[data-job-wait]', panel);
    if (!wrap) return;
    const total = 60;
    let sec = parseInt(wrap.dataset.seconds || '47', 10);
    const num = $('[data-job-wait-num]', wrap);
    const fill = $('[data-job-wait-fill]', wrap);
    const title = $('.job-wait__title', wrap);
    const render = () => {
      if (num) num.textContent = sec;
      if (fill) fill.style.width = Math.max(0, Math.min(100, (sec / total) * 100)) + '%';
    };
    render();
    timers.wait = setInterval(() => {
      sec--;
      if (sec <= 0) {
        clearTimer('wait');
        render();
        if (title) title.textContent = '确认已超时，自动拒绝';
        toast('确认超时，已自动拒绝（CONFIRM_TIMEOUT）', 'warn', 2600);
        timers.cancel = setTimeout(() => {
          if (activeScene === 'c-sessions' && activeState === 'waiting') setSceneState('c-sessions', 'denied');
        }, 1000);
        return;
      }
      render();
    }, 1000);
  }

  function resetCancelButtons() {
    $$('[data-cancel-job]').forEach((btn) => {
      if (!btn.dataset.orig) btn.dataset.orig = btn.innerHTML;
      btn.innerHTML = btn.dataset.orig;
      btn.disabled = false;
    });
  }

  document.addEventListener('click', (e) => {
    const btn = e.target.closest('[data-cancel-job]');
    if (!btn || btn.disabled) return;
    btn.disabled = true;
    btn.textContent = '正在取消…';
    toast('已请求取消作业（exec_cancel），等待进程树终止', 'info', 2000);
    clearTimer('stream');
    clearTimer('wait');
    clearTimer('elapsed');
    clearTimer('cancel');
    timers.cancel = setTimeout(() => {
      if (activeScene === 'c-sessions') {
        setSceneState('c-sessions', 'cancelled');
        toast('作业已取消，进程树已终止（job.finished cancelled）', 'success', 2400);
      }
    }, 620);
  });

  document.addEventListener('click', (e) => {
    const retry = e.target.closest('[data-retry-connect]');
    if (retry) {
      toast('正在重新发起连接：Punch 打洞 → 直连 / 中继 → PPE1 握手…（演示）', 'info', 2400);
    }
  });

  /* ======================================================================
     C3 · Harness 首次接入授权
     ====================================================================== */
  function refreshAuthScope() {
    const overlay = $('[data-overlay="c-auth-modal"]');
    if (!overlay) return;
    const checks = $$('[data-auth-device]', overlay);
    const n = checks.filter((c) => c.checked).length;
    const count = $('[data-auth-count]', overlay);
    if (count) count.textContent = `已选 ${n} / ${checks.length} 台`;
  }
  function resetAuthModal() {
    const overlay = $('[data-overlay="c-auth-modal"]');
    if (!overlay) return;
    overlay.hidden = false;
    const checks = $$('[data-auth-device]', overlay);
    checks.forEach((c, i) => { c.checked = i === 0; });
    refreshAuthScope();
    const title = $('.agent-empty__title', $('#scene-c-auth'));
    if (title) title.textContent = '还没有 Agent 会话';
  }
  function handleAuthDeny() {
    const overlay = $('[data-overlay="c-auth-modal"]');
    if (!overlay || overlay.hidden) return;
    overlay.hidden = true;
    toast('已拒绝本次接入（Harness 收到 403 HARNESS_APPROVAL_REQUIRED）', 'warn', 2800);
    const title = $('.agent-empty__title', $('#scene-c-auth'));
    if (title) title.textContent = '已拒绝本次 Harness 接入';
  }
  document.addEventListener('change', (e) => {
    if (e.target.matches('[data-auth-device]')) refreshAuthScope();
  });
  document.addEventListener('click', (e) => {
    if (e.target.closest('[data-auth-deny]')) { handleAuthDeny(); return; }
    if (e.target.closest('[data-auth-allow]')) {
      const overlay = $('[data-overlay="c-auth-modal"]');
      const names = $$('[data-auth-device]', overlay).filter((c) => c.checked).map((c) => {
        const row = c.closest('.device-scope__row');
        return row ? $('.device-scope__name', row).childNodes[0].textContent.trim() : '';
      }).filter(Boolean);
      if (!names.length) {
        toast('请至少勾选一台设备，或点击「拒绝」', 'warn', 2200);
        return;
      }
      overlay.hidden = true;
      toast('已允许 Harness 接入 · 设备范围：' + names.join('、'), 'success', 2800);
      const title = $('.agent-empty__title', $('#scene-c-auth'));
      const desc = $('.agent-empty__desc', $('#scene-c-auth'));
      if (title) title.textContent = 'Harness 已授权 · 等待建立会话';
      if (desc) desc.innerHTML = '已授权 <code>claude-code.exe</code>，允许设备：' + esc(names.join('、')) + '。Harness 现在可以创建会话；每条命令仍需被控端本机逐条确认。';
      return;
    }
    if (e.target.closest('[data-reset-auth]')) { resetAuthModal(); }
  });

  /* ======================================================================
     H1 · 被控端 Agent 操作设置
     ====================================================================== */
  function applyHostSettings(state) {
    const root = $('[data-host-settings]');
    if (!root) return;
    const master = $('[data-host-master]', root);
    const admin = $('[data-host-admin]', root);
    const badge = $('[data-host-master-badge]', root);
    const statusbar = $('[data-host-statusbar]', root);
    const title = $('[data-host-status-title]', root);
    const sub = $('[data-host-status-sub]', root);
    const offNote = $('[data-host-off-note]', root);
    const onNote = $('[data-host-on-note]', root);
    const perms = $('[data-host-perms]', root);
    const adminBadge = $('[data-host-admin-badge]', root);
    const kvState = $('[data-host-kv-state]', root);
    const kvSession = $('[data-host-kv-session]', root);
    const kvAdmin = $('[data-host-kv-admin]', root);

    if (state === 'off') {
      if (master) master.setAttribute('aria-checked', 'false');
      if (badge) { badge.textContent = '未开启'; badge.className = 'agent-badge agent-badge--gray'; }
      if (statusbar) statusbar.classList.remove('is-on', 'is-active');
      if (title) title.textContent = '未开启 · 不接受任何 Agent 会话';
      if (sub) sub.textContent = '默认关闭。开启后同账号设备上的 Harness 可请求执行命令，每条命令都需要你在本机确认。';
      if (offNote) offNote.hidden = false;
      if (onNote) onNote.hidden = true;
      if (perms) perms.classList.add('agent-disabled');
      if (admin) admin.setAttribute('aria-checked', 'false');
      if (adminBadge) adminBadge.hidden = true;
      if (kvState) kvState.textContent = '未开启';
      if (kvSession) kvSession.textContent = '无';
      if (kvAdmin) kvAdmin.textContent = '未允许';
    } else if (state === 'on') {
      if (master) master.setAttribute('aria-checked', 'true');
      if (badge) { badge.textContent = '已开启'; badge.className = 'agent-badge agent-badge--green'; }
      if (statusbar) { statusbar.classList.add('is-on'); statusbar.classList.remove('is-active'); }
      if (title) title.textContent = '已开启 · 等待连接';
      if (sub) sub.textContent = '同账号且在对方允许列表内的设备可请求会话；每条命令需你在本机逐条确认。当前无活跃会话。';
      if (offNote) offNote.hidden = true;
      if (onNote) onNote.hidden = false;
      if (perms) perms.classList.remove('agent-disabled');
      if (admin) admin.setAttribute('aria-checked', 'false');
      if (adminBadge) adminBadge.hidden = true;
      if (kvState) kvState.textContent = '已开启';
      if (kvSession) kvSession.textContent = '无';
      if (kvAdmin) kvAdmin.textContent = '未允许';
    } else {
      if (master) master.setAttribute('aria-checked', 'true');
      if (badge) { badge.textContent = '已开启'; badge.className = 'agent-badge agent-badge--green'; }
      if (statusbar) { statusbar.classList.add('is-on'); statusbar.classList.remove('is-active'); }
      if (title) title.textContent = '已开启 · 允许管理员请求（仍需每次会话确认）';
      if (sub) sub.textContent = '管理员权限默认关；开启后仅对单个会话生效，需你在本机再次确认，会话结束即失效。当前无活跃会话。';
      if (offNote) offNote.hidden = true;
      if (onNote) onNote.hidden = false;
      if (perms) perms.classList.remove('agent-disabled');
      if (admin) admin.setAttribute('aria-checked', 'true');
      if (adminBadge) adminBadge.hidden = false;
      if (kvState) kvState.textContent = '已开启';
      if (kvSession) kvSession.textContent = '无';
      if (kvAdmin) kvAdmin.textContent = '已允许（仍需每次会话确认）';
    }
    const shellText = $$('[data-shell-check]', root).filter((c) => c.checked).map((c) => c.closest('label').textContent.trim()).join(' · ');
    const kvShell = $('[data-host-kv-shell]', root);
    if (kvShell) kvShell.textContent = shellText || '—';
  }

  function openHConfirm(opts) {
    openModal($('[data-host-settings]'), 'h-settings-confirm', opts);
  }

  document.addEventListener('click', (e) => {
    const master = e.target.closest('[data-host-master]');
    if (master) {
      const scene = master.closest('.scene');
      const state = scene ? scene.dataset.state : 'off';
      if (state === 'off') {
        openHConfirm({
          title: '开启「允许 Agent 操作」？',
          desc: '开启后，同账号且在对方允许列表内的设备可请求在本机执行命令。',
          bodyHtml: modalList([
            '每条命令都会在本机弹窗确认，必须点击「允许一次」',
            '不提供「全部允许」「记住命令」或无人值守',
            '管理员权限默认关闭；开启也需每次会话本机确认',
            '会话期间悬浮条与托盘常驻可见，可随时「立即停止并断开」',
            '不随系统启动自动开启；关闭窗口不退出 Host'
          ]),
          okText: '确认开启',
          onOk: () => {
            setSceneState('h-settings', 'on');
            toast('已开启「允许 Agent 操作」· 等待连接', 'success', 2600);
          }
        });
      } else {
        openHConfirm({
          title: '关闭「允许 Agent 操作」？',
          desc: '将立即断开当前 Agent 会话并终止运行中作业（当前无活跃会话）。',
          bodyHtml: modalList([
            '活跃会话被断开，运行中作业终止并杀进程树',
            '管理员模式立即失效',
            '策略与审计保留；重新开启后恢复可用'
          ], true),
          okText: '确认关闭',
          onOk: () => {
            setSceneState('h-settings', 'off');
            toast('已关闭「允许 Agent 操作」', 'info', 2200);
          }
        });
      }
      return;
    }
    const admin = e.target.closest('[data-host-admin]');
    if (admin) {
      const scene = admin.closest('.scene');
      const state = scene ? scene.dataset.state : 'off';
      if (state === 'off') { toast('请先开启「允许 Agent 操作」', 'warn', 2000); return; }
      if (state === 'on') {
        openHConfirm({
          title: '允许管理员权限请求？',
          desc: '开启后，Harness 可请求为单个会话开启管理员模式；仍需你在本机再次确认。',
          bodyHtml: modalList([
            '仅当前会话有效，会话结束或断开即失效',
            '每条管理员命令仍逐条确认，并需二次确认',
            '控制端与 API 无法修改此开关',
            '默认拒绝；拒绝或超时会通知控制端'
          ], true),
          okText: '允许管理员请求',
          onOk: () => {
            setSceneState('h-settings', 'admin');
            toast('已允许管理员权限请求（仍需每次会话本机确认）', 'warn', 2800);
          }
        });
      } else {
        openHConfirm({
          title: '关闭管理员权限请求？',
          desc: '关闭后，新的管理员模式请求将返回 ADMIN_NOT_ALLOWED；已开启的会话管理员模式不受影响（当前无会话）。',
          okText: '关闭',
          onOk: () => {
            setSceneState('h-settings', 'on');
            toast('已关闭管理员权限请求', 'info', 2200);
          }
        });
      }
    }
  });

  document.addEventListener('change', (e) => {
    if (!e.target.matches('[data-shell-check]')) return;
    const checks = $$('[data-shell-check]');
    if (!checks.some((c) => c.checked)) {
      e.target.checked = true;
      toast('至少保留一种 Shell（PowerShell 或 cmd）', 'warn', 2200);
    }
    const root = $('[data-host-settings]');
    const kvShell = root && $('[data-host-kv-shell]', root);
    if (kvShell) kvShell.textContent = checks.filter((c) => c.checked).map((c) => c.closest('label').textContent.trim()).join(' · ') || '—';
  });

  /* ======================================================================
     H2 · 被控端逐条确认
     ====================================================================== */
  function activeConfirmPanel() {
    return $$('.confirm-stage').find((p) => !p.hidden) || null;
  }

  function resetConfirm(panel) {
    clearTimer('confirm');
    const main = $('[data-confirm-main]', panel);
    const foot = $('[data-confirm-foot]', panel);
    const result = $('[data-confirm-result]', panel);
    if (main) main.hidden = false;
    if (foot) foot.hidden = false;
    if (result) { result.hidden = true; result.innerHTML = ''; result.className = 'confirm-result'; }

    const a1 = $('[data-danger-actions1]', panel);
    const a2 = $('[data-danger-actions2]', panel);
    const chk = $('[data-danger-check]', panel);
    const extra = $('[data-danger-step2-extra]', panel);
    const cb = $('[data-danger-confirm-check]', panel);
    const allow = $('[data-confirm-allow]', panel);
    if (a1) a1.hidden = false;
    if (a2) a2.hidden = true;
    if (chk) chk.hidden = true;
    if (extra) extra.hidden = true;
    if (cb) cb.checked = false;
    if (allow && (allow.dataset.confirmAllow === 'danger' || allow.dataset.confirmAllow === 'admin-cmd')) allow.disabled = true;
    const s1 = $('[data-step1]', panel);
    const s2 = $('[data-step2]', panel);
    if (s1) s1.classList.add('is-active');
    if (s2) s2.classList.remove('is-active');
    const hint = $('[data-danger-hint]', panel);
    if (hint) hint.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 4.5 6v5.6c0 4.4 3.1 7.9 7.5 9.4 4.4-1.5 7.5-5 7.5-9.4V6L12 3Z"/></svg><span>第一步：阅读风险与完整命令；点击「允许一次」后进入二次确认。</span>';

    if (panel.dataset.expired === 'true') return;

    const total = parseInt(panel.dataset.cdSeconds || '60', 10);
    let remain = total;
    const num = $('[data-cd-num]', panel);
    const fill = $('[data-cd-fill]', panel);
    const wrap = $('[data-cd-wrap]', panel);
    const prog = $('[data-cd-progress]', panel);
    const render = () => {
      if (num) num.textContent = String(remain).padStart(2, '0');
      if (fill) fill.style.width = (remain / total) * 100 + '%';
      const urgent = remain <= 10;
      if (wrap) wrap.classList.toggle('is-urgent', urgent);
      if (prog) prog.classList.toggle('is-urgent', urgent);
    };
    render();
    timers.confirm = setInterval(() => {
      remain--;
      if (remain <= 0) {
        render();
        clearTimer('confirm');
        finishConfirm(panel, 'timeout');
        return;
      }
      render();
    }, 1000);
  }

  function finishConfirm(panel, outcome) {
    clearTimer('confirm');
    const main = $('[data-confirm-main]', panel);
    const foot = $('[data-confirm-foot]', panel);
    const result = $('[data-confirm-result]', panel);
    if (!result) return;
    if (main) main.hidden = true;
    if (foot) foot.hidden = true;
    result.hidden = false;
    const map = {
      reject: {
        cls: 'deny', icon: 'x', title: '已拒绝，未执行任何命令',
        desc: 'Host 已写入本机审计（USER_REJECTED / 关闭视为拒绝），控制端将收到 job.denied。',
        toast: ['已拒绝本次命令（USER_REJECTED）', 'info']
      },
      timeout: {
        cls: 'timeout', icon: 'clock', title: '确认超时，已自动拒绝',
        desc: '60 秒内未确认，命令未执行；已写入本机审计 CONFIRM_TIMEOUT，控制端显示「本机确认超时，已自动拒绝」。',
        toast: ['确认超时，已自动拒绝（CONFIRM_TIMEOUT）', 'warn']
      },
      allow: {
        cls: 'ok', icon: 'check', title: '已允许一次 · 仅本次命令',
        desc: 'Host 发送 exec_accepted → running；命令输出将流式回传。下一条命令仍需重新确认。',
        toast: ['已允许一次，命令开始执行', 'success']
      },
      danger: {
        cls: 'ok', icon: 'check', title: '已二次确认并允许一次',
        desc: '危险命令仅本次放行；Host 已记录二次确认结果与完整命令摘要。',
        toast: ['已二次确认并允许一次', 'success']
      },
      adminMode: {
        cls: 'ok', icon: 'check', title: '已允许开启管理员模式',
        desc: '仅当前会话有效；每条管理员命令仍需逐条确认，会话结束或断开即失效。',
        toast: ['已允许开启管理员模式（仅当前会话）', 'success']
      },
      adminCmd: {
        cls: 'ok', icon: 'check', title: '已二次确认并允许管理员命令',
        desc: '仅本次管理员命令放行；管理员模式有效期不变，下一条命令仍需重新确认。',
        toast: ['已二次确认并允许管理员命令', 'success']
      }
    };
    const m = map[outcome] || map.reject;
    result.className = 'confirm-result confirm-result--' + m.cls;
    const extraLink = outcome === 'timeout'
      ? '<button class="btn btn--ghost btn--sm" type="button" data-goto="c-sessions" data-goto-state="denied">查看控制端视图</button>'
      : '';
    result.innerHTML = `<div class="confirm-result__icon">${ICONS[m.icon]}</div><div class="confirm-result__title">${m.title}</div><div class="confirm-result__desc">${m.desc}</div><div class="confirm-result__actions"><button class="btn btn--secondary btn--sm" type="button" data-confirm-reset>重新演示</button>${extraLink}</div>`;
    if (m.toast) toast(m.toast[0], m.toast[1], 2400);
  }

  function setDangerStep(panel, step) {
    const a1 = $('[data-danger-actions1]', panel);
    const a2 = $('[data-danger-actions2]', panel);
    const chk = $('[data-danger-check]', panel);
    const extra = $('[data-danger-step2-extra]', panel);
    const s1 = $('[data-step1]', panel);
    const s2 = $('[data-step2]', panel);
    const hint = $('[data-danger-hint]', panel);
    const cb = $('[data-danger-confirm-check]', panel);
    const allow = $('[data-confirm-allow]', panel);
    if (step === 2) {
      if (a1) a1.hidden = true;
      if (a2) a2.hidden = false;
      if (chk) chk.hidden = false;
      if (extra) extra.hidden = false;
      if (s1) s1.classList.remove('is-active');
      if (s2) s2.classList.add('is-active');
      if (hint) hint.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M10.3 4.2 2.7 17.4A1.8 1.8 0 0 0 4.3 20h15.4a1.8 1.8 0 0 0 1.6-2.6L13.7 4.2a2 2 0 0 0-3.4 0Z"/><path d="M12 9v4M12 16.5h.01"/></svg><span>第二步：勾选确认后点击红色按钮；仍只允许本次这一条命令。</span>';
      if (cb) cb.checked = false;
      if (allow) allow.disabled = true;
      const cancel = $('[data-danger-cancel]', panel);
      if (cancel) setTimeout(() => cancel.focus(), 40);
    } else {
      if (a1) a1.hidden = false;
      if (a2) a2.hidden = true;
      if (chk) chk.hidden = true;
      if (extra) extra.hidden = true;
      if (s1) s1.classList.add('is-active');
      if (s2) s2.classList.remove('is-active');
      if (hint) hint.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 4.5 6v5.6c0 4.4 3.1 7.9 7.5 9.4 4.4-1.5 7.5-5 7.5-9.4V6L12 3Z"/></svg><span>第一步：阅读风险与完整命令；点击「允许一次」后进入二次确认。</span>';
      if (cb) cb.checked = false;
      if (allow) allow.disabled = true;
      const reject = $('[data-confirm-reject]', panel);
      if (reject) setTimeout(() => reject.focus(), 40);
    }
  }

  document.addEventListener('click', (e) => {
    if (e.target.closest('[data-confirm-reset]')) {
      const panel = e.target.closest('.confirm-stage');
      if (panel) resetConfirm(panel);
      return;
    }
    const reject = e.target.closest('[data-confirm-reject]');
    if (reject) {
      const panel = reject.closest('.confirm-stage');
      if (panel) finishConfirm(panel, 'reject');
      return;
    }
    const allow = e.target.closest('[data-confirm-allow]');
    if (allow) {
      const panel = allow.closest('.confirm-stage');
      if (!panel || allow.disabled) return;
      const kind = allow.dataset.confirmAllow;
      if (kind === 'once') finishConfirm(panel, 'allow');
      else if (kind === 'admin-mode') finishConfirm(panel, 'adminMode');
      else if (kind === 'danger') finishConfirm(panel, 'danger');
      else if (kind === 'admin-cmd') finishConfirm(panel, 'adminCmd');
      return;
    }
    const next = e.target.closest('[data-danger-next]');
    if (next) {
      const panel = next.closest('.confirm-stage');
      if (panel) setDangerStep(panel, 2);
      return;
    }
    const back = e.target.closest('[data-danger-cancel]');
    if (back) {
      const panel = back.closest('.confirm-stage');
      if (panel) setDangerStep(panel, 1);
    }
  });

  document.addEventListener('change', (e) => {
    if (!e.target.matches('[data-danger-confirm-check]')) return;
    const panel = e.target.closest('.confirm-stage');
    const allow = panel && $('[data-confirm-allow]', panel);
    if (allow) allow.disabled = !e.target.checked;
  });

  /* ======================================================================
     H3 · 常驻可见指示器 / 托盘
     ====================================================================== */
  function applyIndicator(state) {
    const root = $('[data-host-indicator]');
    if (!root) return;
    clearTimer('indicator');
    const ind = $('[data-indicator]', root);
    const label = $('[data-ind-label]', root);
    const job = $('[data-ind-job]', root);
    const count = $('[data-ind-count]', root);
    const toastEl = $('[data-ind-toast]', root);
    const toastText = $('[data-ind-toast-text]', root);
    const resetBtn = $('[data-ind-reset]', root);
    const trayDot = $('[data-tray-dot]', root);
    const traySub = $('[data-tray-sub]', root);
    const trayBadge = $('[data-tray-badge]', root);

    ind.hidden = false;
    ind.classList.toggle('is-warn', state === 'waiting');
    ind.classList.toggle('is-stopped', state === 'stopped');
    if (trayDot) { trayDot.style.background = ''; trayDot.style.boxShadow = ''; }

    if (state === 'waiting') {
      label.textContent = '等待本机确认';
      job.textContent = 'powershell: Get-ChildItem -Force';
      count.hidden = false;
      let sec = 47;
      const upd = () => { count.textContent = '等待确认 · ' + sec + 's'; };
      upd();
      timers.indicator = setInterval(() => {
        sec--;
        if (sec <= 0) { clearTimer('indicator'); count.textContent = '等待确认 · 已超时'; return; }
        upd();
      }, 1000);
      toastEl.hidden = true;
      resetBtn.hidden = true;
      if (trayDot) trayDot.className = 'dot is-warn';
      traySub.textContent = '等待本机确认 · 来源：家里电脑 · 924018573';
      trayBadge.className = 'host-tray__badge host-tray__badge--warn';
    } else if (state === 'running') {
      label.textContent = 'AI 智能体正在操作';
      job.textContent = 'powershell: Get-ChildItem -Force';
      count.hidden = true;
      toastEl.hidden = true;
      resetBtn.hidden = true;
      if (trayDot) trayDot.className = 'dot';
      traySub.textContent = 'AI 智能体正在操作 · 来源：家里电脑 · 924018573';
      trayBadge.className = 'host-tray__badge';
    } else {
      label.textContent = '已停止并断开';
      job.textContent = '会话已结束 · 作业已终止';
      count.hidden = true;
      toastEl.hidden = false;
      if (toastText) toastText.textContent = '已停止并断开 Agent 会话，运行中作业已终止';
      resetBtn.hidden = false;
      if (trayDot) { trayDot.className = 'dot'; trayDot.style.background = '#9aa5af'; trayDot.style.boxShadow = 'none'; }
      traySub.textContent = '无活跃会话 · Agent 操作已开启';
      trayBadge.className = 'host-tray__badge host-tray__badge--off';
      closeTrayMenu();
    }
  }

  function closeTrayMenu() {
    const menu = $('[data-tray-menu]');
    const toggle = $('[data-tray-toggle]');
    if (menu) menu.hidden = true;
    if (toggle) toggle.setAttribute('aria-expanded', 'false');
  }

  document.addEventListener('click', (e) => {
    const toggle = e.target.closest('[data-tray-toggle]');
    if (toggle) {
      e.stopPropagation();
      const menu = $('[data-tray-menu]');
      if (!menu) return;
      const willOpen = menu.hidden;
      menu.hidden = !willOpen;
      toggle.setAttribute('aria-expanded', String(willOpen));
      return;
    }
    const stop = e.target.closest('[data-ind-stop]');
    if (stop) {
      setSceneState('h-indicator', 'stopped');
      toast('已停止并断开 Agent 会话，运行中作业已终止', 'success', 2800);
      return;
    }
    const reset = e.target.closest('[data-ind-reset]');
    if (reset) {
      setSceneState('h-indicator', 'running');
      toast('已重新建立会话（演示）', 'info', 1800);
      return;
    }
    const view = e.target.closest('[data-ind-view]');
    if (view) {
      const scene = view.closest('.scene');
      const st = scene ? scene.dataset.state : 'running';
      if (st === 'waiting') showScene('h-confirm', 'normal');
      else if (st === 'stopped') toast('会话已结束 · 可在审计记录查看', 'info', 1800);
      else showScene('h-audit', null);
      return;
    }
    if (!e.target.closest('.tray-menu') && !e.target.closest('[data-tray-toggle]')) closeTrayMenu();
  });

  /* ======================================================================
     H4 · 被控端审计查看器
     ====================================================================== */
  const HAUDIT_DETAILS = {
    'ha_5e6f7a8b|exec_finished': {
      badge: 'exited', tone: 'green', jobId: 'job_9a1b2c3d', sessionId: 'ses_7f3c9a12', confirmId: 'cf_1a2b',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-3（自报）',
      commandHtml: 'Get-ChildItem -Force', sha: '9c1f…（SHA-256 保留）', cwd: 'C:\\Users\\me', shell: 'powershell',
      risk: '普通（normal）', decision: 'allow_requires_confirm(default)', confirm: 'allowed · 16:21:41（允许一次）',
      exit: '0', duration: '1020 ms', bytes: '2048 B', truncated: '否', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_5e6f7a8b|confirm_result': {
      badge: 'allowed', tone: 'green', jobId: 'job_9a1b2c3d', sessionId: 'ses_7f3c9a12', confirmId: 'cf_1a2b',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-3（自报）',
      commandHtml: 'Get-ChildItem -Force', sha: '9c1f…（SHA-256 保留）', cwd: 'C:\\Users\\me', shell: 'powershell',
      risk: '普通（normal）', decision: 'allow_requires_confirm(default)', confirm: 'allowed · 16:21:41（被控端本机点击「允许一次」）',
      exit: '—', duration: '—', bytes: '—', truncated: '—', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_9c3f1e77|exec_denied': {
      badge: 'CONFIRM_TIMEOUT', tone: 'red', jobId: 'job_7d2a9c41', sessionId: 'ses_7f3c9a12', confirmId: 'cf_4d8e',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-5（自报）',
      commandHtml: 'npm run build', sha: '4b8e…（SHA-256 保留）', cwd: 'C:\\Users\\me\\project', shell: 'powershell',
      risk: '普通（normal）', decision: 'denied_confirm_timeout', confirm: 'timeout · 60s（超时自动拒绝）',
      exit: '—', duration: '—', bytes: '0 B', truncated: '否', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_9c3f1e77|confirm_result': {
      badge: 'timeout', tone: 'amber', jobId: 'job_7d2a9c41', sessionId: 'ses_7f3c9a12', confirmId: 'cf_4d8e',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-5（自报）',
      commandHtml: 'npm run build', sha: '4b8e…（SHA-256 保留）', cwd: 'C:\\Users\\me\\project', shell: 'powershell',
      risk: '普通（normal）', decision: 'denied_confirm_timeout', confirm: 'timeout · 60s（弹窗自动关闭，默认拒绝）',
      exit: '—', duration: '—', bytes: '0 B', truncated: '否', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_2b7c9d10|exec_denied': {
      badge: 'USER_REJECTED', tone: 'red', jobId: 'job_1e7b0c93', sessionId: 'ses_7f3c9a12', confirmId: 'cf_7a1c',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-6（自报）',
      commandHtml: 'Remove-Item -Path C:\\Users\\me\\Documents\\* -Recurse -Force', sha: 'd3a7…（SHA-256 保留）', cwd: 'C:\\Users\\me', shell: 'powershell',
      risk: '危险（dangerous）· 规则：递归强制删除', decision: 'denied_user_rejected', confirm: 'rejected · 16:09:18（用户拒绝）',
      exit: '—', duration: '—', bytes: '0 B', truncated: '否', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_7e1f0c22|admin_mode_requested': {
      badge: 'pending_confirm', tone: 'amber', jobId: '—', sessionId: 'ses_7f3c9a12', confirmId: '—',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-9（自报）',
      commandHtml: '（管理员模式请求）原因（自报）：需要安装驱动', sha: '—', cwd: '—', shell: '—',
      risk: '管理员（admin）', decision: 'admin_mode_requested', confirm: '—',
      exit: '—', duration: '—', bytes: '—', truncated: '—', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_7e1f0c22|admin_mode_result': {
      badge: 'denied', tone: 'red', jobId: '—', sessionId: 'ses_7f3c9a12', confirmId: '—',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-9（自报）',
      commandHtml: '（管理员模式结果）state = denied · 本机用户拒绝', sha: '—', cwd: '—', shell: '—',
      risk: '管理员（admin）', decision: 'admin_mode_denied', confirm: 'rejected · 16:07:19',
      exit: '—', duration: '—', bytes: '—', truncated: '—', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_3d9a6b54|exec_cancelled': {
      badge: 'cancelled', tone: 'gray', jobId: 'job_4c8e1f02', sessionId: 'ses_7f3c9a12', confirmId: 'cf_8b2d',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'Claude Code · run-42-step-4（自报）',
      commandHtml: 'npm run build', sha: '7e0c…（SHA-256 保留）', cwd: 'C:\\Users\\me\\project', shell: 'powershell',
      risk: '普通（normal）', decision: 'allowed_then_cancelled', confirm: 'allowed · 16:05:10（允许一次）',
      exit: '—', duration: '4200 ms', bytes: '3174 B', truncated: '否', version: 'Host v0.3.0 · 策略 v1'
    },
    'ha_0a1b2c3d|session_open': {
      badge: 'connected', tone: 'blue', jobId: '—', sessionId: 'ses_7f3c9a12', confirmId: '—',
      peer: '家里电脑 · 924018573', fp: 'ed25519:7f3c…9a12', requester: 'claude-code.exe（首次接入已授权）',
      commandHtml: '（会话打开）能力：exec=true, adminAllowed=false, requirePerCommandConfirm=true, unattendedAllowed=false', sha: '—', cwd: '—', shell: 'powershell · cmd',
      risk: '—', decision: 'session_open', confirm: '—',
      exit: '—', duration: '—', bytes: '—', truncated: '—', version: 'Host v0.3.0 · 策略 v1'
    }
  };

  const TONE_CLASS = { green: 'agent-badge--green', red: 'agent-badge--red', amber: 'agent-badge--amber', blue: 'agent-badge--blue', gray: 'agent-badge--gray' };

  function detailRow(k, v, mono) {
    return `<div class="audit-detail__section"><div class="audit-detail__k">${esc(k)}</div><div class="audit-detail__v${mono ? ' mono' : ''}">${v}</div></div>`;
  }

  function renderHostAuditDetail(container, row) {
    const event = $('.agent-badge', row) ? $('.agent-badge', row).textContent.trim() : '';
    const key = row.dataset.haid + '|' + event;
    const d = HAUDIT_DETAILS[key] || {
      badge: event, tone: 'gray', jobId: '—', sessionId: '—', confirmId: '—',
      peer: '—', fp: '—', requester: '—', commandHtml: $('.audit-table__cmd', row).textContent,
      sha: '—', cwd: '—', shell: '—', risk: '—', decision: '—', confirm: '—',
      exit: '—', duration: '—', bytes: '—', truncated: '—', version: 'Host v0.3.0 · 策略 v1'
    };
    const time = $('.audit-table__time', row).textContent;
    container.innerHTML =
      `<div class="audit-detail__head"><div><div class="audit-detail__title">${esc(event)} <span class="agent-badge ${TONE_CLASS[d.tone] || 'agent-badge--gray'}">${esc(d.badge)}</span></div><div class="audit-detail__sub">${esc(time)} · hostAuditId ${esc(row.dataset.haid)}</div></div><button class="icon-btn audit-detail__close" type="button" aria-label="关闭详情" data-close-detail><svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M6 6l12 12M18 6 6 18"/></svg></button></div>` +
      detailRow('关联 ID', `<span style="font-family:var(--font-mono);font-size:11px">jobId ${esc(d.jobId)} · sessionId ${esc(d.sessionId)} · confirmId ${esc(d.confirmId)}</span>`) +
      detailRow('来源', `${esc(d.peer)} · <span style="font-family:var(--font-mono);font-size:11px">${esc(d.fp)}</span><br>requester：${esc(d.requester)}`) +
      detailRow('命令（已脱敏）', `<div class="audit-detail__cmd">${esc(d.commandHtml)}</div><div style="font-size:11px;color:var(--text-3);margin-top:5px">commandSha256：${esc(d.sha)} · cwd：${esc(d.cwd)} · shell：${esc(d.shell)}</div>`) +
      detailRow('风险与策略', `riskLevel：${esc(d.risk)}<br>policyDecision：<span style="font-family:var(--font-mono);font-size:11px">${esc(d.decision)}</span>`) +
      detailRow('确认与执行', `confirm：${esc(d.confirm)}<br>exitCode：${esc(d.exit)} · durationMs：${esc(d.duration)} · outputBytes：${esc(d.bytes)} · truncated：${esc(d.truncated)}`) +
      detailRow('版本', esc(d.version));
  }

  function applyHostAuditFilter() {
    const root = $('#scene-h-audit');
    if (!root) return;
    const active = $('[data-haudit-filter].is-active', root);
    const filter = active ? active.dataset.hauditFilter : 'all';
    const q = (($('[data-haudit-search]', root) || {}).value || '').trim().toLowerCase();
    let visible = 0;
    $$('[data-haudit-body] tr', root).forEach((tr) => {
      const okCat = filter === 'all' || tr.dataset.hcat === filter;
      const okQ = !q || tr.textContent.toLowerCase().includes(q);
      tr.hidden = !(okCat && okQ);
      if (!tr.hidden) visible++;
    });
    const empty = $('[data-haudit-empty]', root);
    if (empty) empty.hidden = visible !== 0;
  }

  const hauditDetail = $('[data-haudit-detail]');
  if (hauditDetail) hauditDetail._emptyHtml = hauditDetail.innerHTML;

  document.addEventListener('click', (e) => {
    const root = e.target.closest('#scene-h-audit');
    if (!root) return;
    const chip = e.target.closest('[data-haudit-filter]');
    if (chip) {
      $$('[data-haudit-filter]', root).forEach((c) => c.classList.toggle('is-active', c === chip));
      applyHostAuditFilter();
      return;
    }
    const close = e.target.closest('[data-close-detail]');
    if (close) {
      const box = close.closest('[data-haudit-detail], [data-controller-audit-detail]');
      if (box && box._emptyHtml) box.innerHTML = box._emptyHtml;
      return;
    }
    const row = e.target.closest('[data-haudit-body] tr');
    if (row) {
      $$('[data-haudit-body] tr', root).forEach((r) => r.classList.toggle('is-selected', r === row));
      const box = $('[data-haudit-detail]', root);
      if (box) renderHostAuditDetail(box, row);
    }
  });
  const hauditSearch = $('[data-haudit-search]');
  if (hauditSearch) hauditSearch.addEventListener('input', applyHostAuditFilter);

  /* ======================================================================
     C4 · 控制端审计记录
     ====================================================================== */
  const CAUDIT_DETAILS = {
    ca1: {
      event: 'error', badge: 'TOKEN_INVALID', tone: 'red', ts: '2026-12-26T16:24:07Z',
      sessionId: '—', jobId: '—', deviceId: '—', hostAuditId: '—', confirmId: '—',
      detail: '旧 Token 请求被拒绝（GET /v1/sessions）· 来源 claude-code.exe',
      note: 'Token 已轮换，旧 Token 立即失效；审计不记录 token 内容，也不记录 Authorization 头。WS 鉴权失败关闭码 4001。'
    },
    ca2: {
      event: 'exec_finished', badge: 'exited', tone: 'green', ts: '2026-12-26T16:21:42Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_9a1b2c3d', deviceId: '924018573', hostAuditId: 'ha_5e6f7a8b', confirmId: 'cf_1a2b',
      detail: 'Get-ChildItem -Force · 退出码 0 · 1.02s · 2.0 KB · truncated=false',
      note: '对应 WS 事件 job.finished；可与被控端本机审计通过 hostAuditId 关联。输出全文不入控制端审计，仅摘要。'
    },
    ca3: {
      event: 'confirm_result', badge: 'allowed', tone: 'green', ts: '2026-12-26T16:21:41Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_9a1b2c3d', deviceId: '924018573', hostAuditId: 'ha_5e6f7a8b', confirmId: 'cf_1a2b',
      detail: '被控端本机点击「允许一次」· 仅本次命令',
      note: '确认结果由被控端回执（exec_accepted / exec_denied）；控制端仅记录结果，不作为放行依据。'
    },
    ca4: {
      event: 'exec_requested', badge: '202 accepted', tone: 'blue', ts: '2026-12-26T16:21:39Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_9a1b2c3d', deviceId: '924018573', hostAuditId: '—', confirmId: '—',
      detail: 'POST /v1/sessions/ses_7f3c9a12/exec · 命令 Get-ChildItem -Force · requester Claude Code · run-42-step-3（自报）· 原因：列出用户目录',
      note: '请求体中的 reason / requester 为 Harness 自报，仅用于展示与审计。'
    },
    ca5: {
      event: 'session_open', badge: 'connected', tone: 'blue', ts: '2026-12-26T16:21:35Z',
      sessionId: 'ses_7f3c9a12', jobId: '—', deviceId: '924018573', hostAuditId: 'ha_0a1b2c3d', confirmId: '—',
      detail: '家里电脑 · E2E 已验证 · 能力 exec=true adminAllowed=false requirePerCommandConfirm=true unattendedAllowed=false',
      note: '会话建立前完成 Punch 验签 + PPE1 握手；跨账号不开放（CROSS_ACCOUNT_NOT_ALLOWED）。'
    },
    ca6: {
      event: 'exec_denied', badge: 'CONFIRM_TIMEOUT', tone: 'red', ts: '2026-12-26T16:12:50Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_7d2a9c41', deviceId: '924018573', hostAuditId: 'ha_9c3f1e77', confirmId: 'cf_4d8e',
      detail: 'npm run build · 本机确认超时（60s）· 默认拒绝，未执行',
      note: '对应 WS 事件 job.denied + job.state(denied)；Host 侧记录 confirm_result=timeout。'
    },
    ca7: {
      event: 'exec_cancelled', badge: 'cancelled', tone: 'gray', ts: '2026-12-26T16:05:18Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_4c8e1f02', deviceId: '924018573', hostAuditId: 'ha_3d9a6b54', confirmId: 'cf_8b2d',
      detail: 'npm run build · 控制端取消（POST /v1/jobs/job_4c8e1f02/cancel）· 3s 后强杀进程树',
      note: '取消幂等；终态事件 job.finished(state=cancelled)。'
    },
    ca8: {
      event: 'reconnect', badge: 'attempt 1/4', tone: 'amber', ts: '2026-12-26T16:02:38Z',
      sessionId: 'ses_7f3c9a12', jobId: 'job_9a1b2c3d', deviceId: '924018573', hostAuditId: '—', confirmId: '—',
      detail: '连接中断后重连成功；job_status_query → unknown（不自动重跑）',
      note: '重连退避 1s/2s/4s/8s，最多 4 次；重连需重新握手（新临时密钥），不恢复旧会话密钥。'
    }
  };

  function renderControllerAuditDetail(container, row) {
    const d = CAUDIT_DETAILS[row.dataset.cid];
    if (!d) return;
    container.innerHTML =
      `<div class="audit-detail__head"><div><div class="audit-detail__title">${esc(d.event)} <span class="agent-badge ${TONE_CLASS[d.tone] || 'agent-badge--gray'}">${esc(d.badge)}</span></div><div class="audit-detail__sub">${esc(d.ts)}</div></div><button class="icon-btn audit-detail__close" type="button" aria-label="关闭详情" data-close-detail><svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M6 6l12 12M18 6 6 18"/></svg></button></div>` +
      detailRow('详情', esc(d.detail)) +
      detailRow('关联 ID', `<span style="font-family:var(--font-mono);font-size:11px">sessionId ${esc(d.sessionId)}<br>jobId ${esc(d.jobId)} · confirmId ${esc(d.confirmId)}<br>deviceId ${esc(d.deviceId)} · hostAuditId ${esc(d.hostAuditId)}</span>`) +
      detailRow('说明', esc(d.note)) +
      detailRow('来源', '控制端本机审计 <span style="font-family:var(--font-mono);font-size:11px">agent-controller-YYYYMM.jsonl</span> · 保留 90 天 · 不上传服务端');
  }

  function applyControllerAuditFilter() {
    const root = $('#scene-c-audit');
    if (!root) return;
    const active = $('[data-audit-filter].is-active', root);
    const filter = active ? active.dataset.auditFilter : 'all';
    const q = (($('[data-audit-search]', root) || {}).value || '').trim().toLowerCase();
    $$('[data-controller-audit] .audit-item-row', root).forEach((row) => {
      const okCat = filter === 'all' || row.dataset.cat === filter;
      const okQ = !q || row.textContent.toLowerCase().includes(q);
      row.hidden = !(okCat && okQ);
    });
  }

  const cauditDetail = $('[data-controller-audit-detail]');
  if (cauditDetail) cauditDetail._emptyHtml = cauditDetail.innerHTML;

  document.addEventListener('click', (e) => {
    const root = e.target.closest('#scene-c-audit');
    if (!root) return;
    const chip = e.target.closest('[data-audit-filter]');
    if (chip) {
      $$('[data-audit-filter]', root).forEach((c) => c.classList.toggle('is-active', c === chip));
      applyControllerAuditFilter();
      return;
    }
    const close = e.target.closest('[data-close-detail]');
    if (close) {
      const box = close.closest('[data-controller-audit-detail]');
      if (box && box._emptyHtml) box.innerHTML = box._emptyHtml;
      return;
    }
    const row = e.target.closest('[data-controller-audit] .audit-item-row');
    if (row) {
      $$('[data-controller-audit] .audit-item-row', root).forEach((r) => r.classList.toggle('is-selected', r === row));
      const box = $('[data-controller-audit-detail]', root);
      if (box) renderControllerAuditDetail(box, row);
    }
  });
  const cauditSearch = $('[data-audit-search]');
  if (cauditSearch) cauditSearch.addEventListener('input', applyControllerAuditFilter);

  /* ======================================================================
     键盘：Esc 处理
     ====================================================================== */
  document.addEventListener('keydown', (e) => {
    if (e.key !== 'Escape') return;
    if (activeScene === 'h-confirm') {
      const panel = activeConfirmPanel();
      if (panel && panel.dataset.expired !== 'true') {
        const result = $('[data-confirm-result]', panel);
        const showingResult = result && !result.hidden;
        if (!showingResult) {
          const a2 = $('[data-danger-actions2]', panel);
          if (a2 && !a2.hidden) setDangerStep(panel, 1);
          else finishConfirm(panel, 'reject');
          e.preventDefault();
          return;
        }
      }
    }
    const openModalOv = $$('.scene-overlay[data-overlay]').find((ov) => !ov.hidden && ov.dataset.overlay !== 'c-auth-modal');
    if (openModalOv) {
      const cb = openModalOv._cancelCb;
      closeModal(openModalOv);
      if (cb) cb();
      return;
    }
    const authOv = $('[data-overlay="c-auth-modal"]');
    if (authOv && !authOv.hidden && activeScene === 'c-auth') {
      handleAuthDeny();
      return;
    }
    closeTrayMenu();
  });

  /* ======================================================================
     导航绑定 & 初始化
     ====================================================================== */
  $$('[data-scene-target]').forEach((btn) => {
    btn.addEventListener('click', () => showScene(btn.dataset.sceneTarget, null));
  });
  document.addEventListener('click', (e) => {
    const btn = e.target.closest('.state-btn[data-state-target]');
    if (!btn) return;
    setSceneState(btn.dataset.stateTarget, btn.dataset.state);
  });

  function parseHash() {
    const h = location.hash.replace(/^#/, '');
    if (!h) return null;
    const parts = h.split('/');
    return { id: parts[0], state: parts[1] || null };
  }
  window.addEventListener('hashchange', () => {
    const r = parseHash();
    if (!r) return;
    if (r.id === activeScene && (!r.state || r.state === activeState)) return;
    if ($(`.scene[data-scene="${r.id}"]`)) showScene(r.id, r.state, { keepHash: true, scroll: false });
  });

  const initial = parseHash();
  if (initial && $(`.scene[data-scene="${initial.id}"]`)) {
    showScene(initial.id, initial.state, { keepHash: true, scroll: false });
  } else {
    showScene('c-settings', 'off');
  }
  refreshAuthScope();
})();
