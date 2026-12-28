/* ==========================================================================
   P2PRemote · 开机自启 + 无登录会话在线 原型交互（v1.2）
   仅设计稿演示使用；状态文案与 design/AUTOSTART_DESIGN_SPEC.md / ViewModel 对齐
   页面：design/autostart.html（设置卡片）· design/remote-desktop.html（远控窗口）
   ========================================================================== */
(function () {
  'use strict';

  const $ = (sel, root = document) => root.querySelector(sel);
  const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));
  const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  const SVG = {
    check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="m5 12.5 4.2 4.2L19 7"/></svg>',
    info: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h.01"/></svg>',
    warn: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M10.3 4.2 2.7 17.4A1.8 1.8 0 0 0 4.3 20h15.4a1.8 1.8 0 0 0 1.6-2.6L13.7 4.2a2 2 0 0 0-3.4 0Z"/><path d="M12 9v4M12 16.5h.01"/></svg>',
    monitor: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="4" width="19" height="13" rx="2.5"/><path d="M8 21h8M12 17v4"/></svg>',
    lock: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="6" y="11" width="12" height="9" rx="2"/><path d="M8.5 11V8a3.5 3.5 0 0 1 7 0v3M12 14.5v2.5"/></svg>',
    keyboard: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="2.5" y="6" width="19" height="12" rx="2.5"/><path d="M6 10h.01M10 10h.01M14 10h.01M18 10h.01M7 14h10"/></svg>',
    power: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v9M6.5 6.5a8 8 0 1 0 11 0"/></svg>',
    refresh: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M20 12a8 8 0 1 1-2.3-5.6M20 4v5h-5"/></svg>',
    info2: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 8h.01"/></svg>',
    arrow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12h14M13 6l6 6-6 6"/></svg>'
  };

  /* ---------- Toast（复用 app.css 的 .toast-stack / .toast） ---------- */
  let toastStack;
  function toast(message, type = 'success', duration = 2600) {
    if (!toastStack) {
      toastStack = document.createElement('div');
      toastStack.className = 'toast-stack';
      document.body.appendChild(toastStack);
    }
    const icons = { success: SVG.check, info: SVG.info2, warn: SVG.warn };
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
  window.P2P = { toast };

  const nowTime = () => {
    const d = new Date();
    const p = (n) => String(n).padStart(2, '0');
    return p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
  };

  /* ==========================================================================
     A. 设置页 · 启动与后台（autostart.html）
     ========================================================================== */
  const page = document.body.dataset.page;

  if (page === 'autostart') {
    const OFF_DETAIL = '开机自启服务未安装；当前由本机用户会话提供被控端能力';
    const ON_DETAIL = 'SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem\n助手已就绪（default · dxgi · 世代 3 · 会话 1）';
    const WAIT_DETAIL = 'SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem\n等待用户登录/无可用桌面（no_active_console_session）';

    const STATES = {
      off: {
        chip: '未安装', badge: '未启用', badgeClass: '', spinner: false, busy: false, checked: false, switchDisabled: false,
        action: false, statusClass: '', statusTitle: '未启用', detail: OFF_DETAIL, note: '', result: null
      },
      legacy: {
        chip: '旧任务残留', badge: '检测到旧版登录自启任务', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: false,
        action: false, statusClass: 'auto-status--warn', statusTitle: '检测到旧版登录自启任务',
        detail: '旧计划任务 P2PRemote-HostAgent 仍存在；开启开机自启时将迁移删除并注册 LocalSystem 服务',
        note: '开启后由 SCM 托管 P2PRemoteAutostart；旧 AtLogOn 任务会被清理。', result: null
      },
      installing: {
        chip: '安装中·UAC', badge: '等待管理员授权…', badgeClass: 'auto-badge--brand', spinner: true, busy: true, checked: false, switchDisabled: true,
        action: false, statusClass: 'auto-status--brand', statusTitle: '正在安装开机自启服务',
        detail: '请在 UAC 窗口点击「是」；取消不会启用开机自启。',
        note: '状态将在服务真实回读后更新；安装中开关保持关闭，不做乐观勾选。', result: null
      },
      starting: {
        chip: '启动中', badge: '服务启动中…', badgeClass: 'auto-badge--brand', spinner: true, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--brand', statusTitle: '服务已安装，正在启动',
        detail: 'SCM 状态：START_PENDING · 启动类型：自动 · 账户：LocalSystem',
        note: '可点击「刷新」重新读取；或关闭后重新开启以修复。', result: null
      },
      on: {
        chip: '已启用·运行', badge: '已启用', badgeClass: 'auto-badge--on', spinner: false, busy: false, checked: true, switchDisabled: false,
        action: false, statusClass: 'auto-status--on', statusTitle: '已启用 · 服务运行中', detail: ON_DETAIL,
        note: '已回读 SCM RUNNING + 服务控制管道可达；无登录也可在线。', result: null
      },
      'on-waiting': {
        chip: '已启用·等待登录', badge: '已启用', badgeClass: 'auto-badge--on', spinner: false, busy: false, checked: true, switchDisabled: false,
        action: false, statusClass: 'auto-status--on', statusTitle: '已启用 · 服务运行中', detail: WAIT_DETAIL,
        note: '服务已在线；用户登录后自动切换真实桌面（属正常可恢复态）。', result: null
      },
      'attention-stopped': {
        chip: '服务未运行', badge: '服务需要关注', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务需要关注',
        detail: 'SCM 状态：STOPPED · 启动类型：自动 · 账户：LocalSystem\n服务未运行；可刷新重试，或关闭后重新开启。',
        note: '真实回读为 STOPPED：开关保持关闭，不显示为已启用。', result: null
      },
      'attention-pipe': {
        chip: '管道无响应', badge: '服务需要关注', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务需要关注（控制管道无响应）',
        detail: 'SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem\n服务控制管道无响应；无法读取助手状态（800ms 超时）',
        note: '不显示为已启用；可刷新重试，或关闭后重新开启以修复。', result: null
      },
      'attention-helper': {
        chip: '助手异常', badge: '服务需要关注', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务需要关注',
        detail: 'SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem\n助手不可用（helper_exited）',
        note: '服务在线，但当前无法提供桌面画面；助手会自动重启（退避 0.5/1/2/5s，5 次后冷却 30s）。', result: null
      },
      standby: {
        chip: '服务待命', badge: '服务需要关注', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务待命 · 需要关注',
        detail: 'SCM 状态：RUNNING · 运行状态：STANDBY（被本机用户会话占用跨会话锁）\n启动类型：自动 · 账户：LocalSystem',
        note: '缺陷审查 AUTO-03：STANDBY 不得显示为已启用；请退出本地监听或重启应用后自动接管。', result: null
      },
      misconfigured: {
        chip: '配置异常', badge: '服务配置异常', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务配置异常',
        detail: 'SCM 状态：RUNNING · 启动类型：0x3（手动） · 账户：LocalSystem\n需以 LocalSystem + 自动启动配置；请关闭后重新开启。',
        note: '启动类型或账户不符合要求时回读为 Misconfigured。', result: null
      },
      uninstalling: {
        chip: '卸载中', badge: '正在关闭…', badgeClass: 'auto-badge--brand', spinner: true, busy: true, checked: true, switchDisabled: true,
        action: false, statusClass: 'auto-status--brand', statusTitle: '正在停止并移除开机自启服务',
        detail: '请在 UAC 窗口点击「是」；取消将保持服务启用。',
        note: '状态将在服务真实回读后更新；卸载中开关保持开启，确认回读 Off 后再滑回关闭。', result: null
      },
      'cancelled-on': {
        chip: 'UAC 取消·开启', badge: '未启用', badgeClass: '', spinner: false, busy: false, checked: false, switchDisabled: false,
        action: false, statusClass: '', statusTitle: '未启用', detail: OFF_DETAIL,
        note: '已重新读取 SCM：服务未安装。', result: { kind: 'warn', text: '已取消 UAC，开机自启未启用' }
      },
      'cancelled-off': {
        chip: 'UAC 取消·关闭', badge: '已启用', badgeClass: 'auto-badge--on', spinner: false, busy: false, checked: true, switchDisabled: false,
        action: false, statusClass: 'auto-status--on', statusTitle: '已启用 · 服务运行中', detail: ON_DETAIL,
        note: '已重新读取 SCM：服务仍为 RUNNING。', result: { kind: 'warn', text: '已取消 UAC，服务仍处于启用状态' }
      },
      'failed-install': {
        chip: '安装失败', badge: '未启用', badgeClass: '', spinner: false, busy: false, checked: false, switchDisabled: false,
        action: false, statusClass: '', statusTitle: '未启用', detail: OFF_DETAIL,
        note: 'Broker 失败后已重新读取真实状态（Off）；未产生假成功。',
        result: { kind: 'error', text: '操作失败：StartService 失败 (Win32=5 拒绝访问)' }
      },
      'failed-close': {
        chip: '关闭未完成', badge: '服务需要关注', badgeClass: 'auto-badge--warn', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: true, statusClass: 'auto-status--warn', statusTitle: '服务需要关注',
        detail: 'SCM 状态：STOPPED · 启动类型：自动 · 账户：LocalSystem\n服务未运行；服务仍标记为待删除，请稍后刷新或重启。',
        note: '卸载退出但回读非 Off：按真实状态呈现。',
        result: { kind: 'warn', text: '关闭未完成：服务需要关注（ERROR_SERVICE_MARKED_FOR_DELETE）' }
      },
      unknown: {
        chip: '状态未知', badge: '状态未知', badgeClass: 'auto-badge--danger', spinner: false, busy: false, checked: false, switchDisabled: true,
        action: false, statusClass: 'auto-status--danger', statusTitle: '状态未知',
        detail: '读取开机自启状态失败：Win32=5（拒绝访问）',
        note: '查询失败不假定成功，开关禁用；点击「刷新」重试读取。', result: null
      }
    };

    const ALIASES = {
      off: 'off', legacy: 'legacy', installing: 'installing', starting: 'starting', on: 'on',
      'on-waiting': 'on-waiting', attention: 'attention-stopped', 'attention-stopped': 'attention-stopped',
      'attention-pipe': 'attention-pipe', helper: 'attention-helper', 'attention-helper': 'attention-helper',
      standby: 'standby', misconfigured: 'misconfigured', uninstalling: 'uninstalling', cancelled: 'cancelled-on',
      'cancelled-on': 'cancelled-on', 'cancelled-off': 'cancelled-off', failed: 'failed-install',
      'failed-install': 'failed-install', 'failed-close': 'failed-close', unknown: 'unknown'
    };

    let current = 'off';
    let busyLock = false;
    let refreshTimer = null;

    const el = {
      badge: $('#auto-badge'),
      badgeText: $('#auto-badge-text'),
      badgeDot: $('#auto-badge-dot'),
      badgeSpin: $('#auto-badge-spin'),
      refresh: $('#auto-refresh'),
      switchEl: $('#auto-switch'),
      status: $('#auto-status'),
      statusBar: $('#auto-status-bar'),
      statusTitle: $('#auto-status-title'),
      statusDetail: $('#auto-status-detail'),
      statusNote: $('#auto-status-note'),
      action: $('#auto-action'),
      result: $('#auto-result'),
      resultText: $('#auto-result-text'),
      checked: $('#auto-checked'),
      simulate: $('#auto-simulate')
    };

    function render(id, opts = {}) {
      const st = STATES[id] || STATES.off;
      current = id;
      el.badge.className = 'auto-badge ' + st.badgeClass;
      el.badgeSpin.hidden = !st.spinner;
      el.badgeDot.hidden = st.spinner || st.busy;
      el.badgeText.textContent = st.badge;

      el.switchEl.setAttribute('aria-checked', String(st.checked));
      el.switchEl.disabled = st.switchDisabled || busyLock;
      el.switchEl.classList.toggle('is-busy', !!st.busy);

      el.action.hidden = !st.action;
      el.action.disabled = st.busy || busyLock;
      el.refresh.disabled = !!st.busy || busyLock;

      el.status.className = 'auto-status' + (st.statusClass ? ' ' + st.statusClass : '');
      el.statusTitle.textContent = st.statusTitle;
      el.statusDetail.textContent = st.detail;
      el.statusNote.textContent = st.note || '';
      el.statusNote.hidden = !st.note;

      if (st.result) {
        const kindClass = st.result.kind === 'warn' ? ' auto-result--warn' : st.result.kind === 'success' ? ' auto-result--success' : st.result.kind === 'info' ? ' auto-result--info' : '';
        el.result.className = 'auto-result' + kindClass + (st.result.kind === 'error' ? ' is-shake' : '');
        el.result.hidden = false;
        el.resultText.textContent = st.result.text;
        $('#auto-result-icon').innerHTML = st.result.kind === 'success' ? SVG.check : SVG.warn;
      } else {
        el.result.hidden = true;
        el.result.className = 'auto-result';
      }
      if (!opts.keepChecked) {
        el.checked.textContent = '最近校验 ' + nowTime();
      }
      $$('.proto-chip[data-state]').forEach((b) => b.classList.toggle('is-active', ALIASES[b.dataset.state] === id));
    }

    function installFlow() {
      if (busyLock) return;
      busyLock = true;
      render('installing');
      window.setTimeout(() => {
        const mode = el.simulate ? el.simulate.value : 'success';
        busyLock = false;
        if (mode === 'cancel') {
          render('cancelled-on');
          toast('已取消 UAC，开机自启未启用', 'warn', 3200);
        } else if (mode === 'fail') {
          render('failed-install');
          toast('操作失败：StartService 失败 (Win32=5 拒绝访问)', 'error', 4200);
        } else {
          render('on');
          toast('开机自启已启用（LocalSystem 服务，无登录也可在线）', 'success', 3200);
        }
      }, 1100);
    }

    function uninstallFlow() {
      if (busyLock) return;
      busyLock = true;
      render('uninstalling');
      window.setTimeout(() => {
        const mode = el.simulate ? el.simulate.value : 'success';
        busyLock = false;
        if (mode === 'cancel') {
          render('cancelled-off');
          toast('已取消 UAC，服务仍处于启用状态', 'warn', 3200);
        } else if (mode === 'fail') {
          render('failed-close');
          toast('关闭未完成：服务需要关注', 'warn', 4000);
        } else {
          render('off');
          toast('已关闭开机自启（服务已停止并删除）', 'success', 3200);
        }
      }, 1000);
    }

    const isOnState = (id) => id === 'on' || id === 'on-waiting' || id === 'cancelled-off';

    el.switchEl.addEventListener('click', () => {
      if (el.switchEl.disabled) return;
      if (isOnState(current)) uninstallFlow(); else installFlow();
    });

    el.action.addEventListener('click', () => {
      if (el.action.disabled) return;
      uninstallFlow();
    });

    el.refresh.addEventListener('click', () => {
      if (busyLock) return;
      const prev = current;
      el.refresh.disabled = true;
      el.badge.className = 'auto-badge auto-badge--brand';
      el.badgeSpin.hidden = false;
      el.badgeDot.hidden = true;
      el.badgeText.textContent = '正在读取服务状态…';
      window.clearTimeout(refreshTimer);
      refreshTimer = window.setTimeout(() => {
        el.refresh.disabled = false;
        render(prev, { keepChecked: false });
        toast('已重新读取 SCM 与服务控制管道状态', 'info', 2200);
      }, 700);
    });

    function buildBar() {
      const bar = $('#proto-bar');
      if (!bar) return;
      bar.innerHTML = '<span class="proto-bar__label">原型状态</span>' +
        Object.keys(STATES).map((id) => '<button type="button" class="proto-chip" data-state="' + id + '">' + esc(STATES[id].chip) + '</button>').join('') +
        '<span class="proto-bar__label" style="margin-left:6px">点击开关/关闭时</span>' +
        '<select class="proto-select" id="auto-simulate" aria-label="模拟下一次操作结果">' +
        '<option value="success">成功</option><option value="cancel">取消 UAC</option><option value="fail">失败</option>' +
        '</select>';
      el.simulate = $('#auto-simulate');
      $$('.proto-chip[data-state]', bar).forEach((btn) => {
        btn.addEventListener('click', () => {
          if (busyLock) return;
          render(btn.dataset.state);
        });
      });
    }

    buildBar();
    const q = new URLSearchParams(location.search).get('state');
    render(ALIASES[q] || 'off', { keepChecked: false });

    // 其余静态开关（连接与协助卡片）仅演示切换
    $$('.settings-card .switch[data-demo-switch]').forEach((sw) => {
      sw.addEventListener('click', () => {
        if (sw.disabled) return;
        const next = sw.getAttribute('aria-checked') !== 'true';
        sw.setAttribute('aria-checked', String(next));
        if (sw.dataset.switchOn || sw.dataset.switchOff) {
          toast(next ? (sw.dataset.switchOn || '') : (sw.dataset.switchOff || ''), next ? 'success' : 'info', 2200);
        }
      });
    });
  }

  /* ==========================================================================
     B. 远控窗口 · 无桌面/恢复/Winlogon 呈现（remote-desktop.html）
     ========================================================================== */
  if (page === 'autostart-remote') {
    const REMOTE_STATES = {
      waiting_login: {
        chip: '等待登录', overlay: 'full', glyph: 'monitor', glyphClass: '',
        title: '等待用户登录 / 无可用桌面',
        sub: '被控端当前没有活动的控制台会话；用户登录后会自动显示真实桌面',
        detail: '连接保持中 · 线路 P2P 直连 · 已等待 00:12 · 桌面类型：无',
        login: false, mode: 'control', cc: false, success: false
      },
      no_desktop: {
        chip: '无可用桌面', overlay: 'full', glyph: 'warn', glyphClass: 'as-wait-glyph--warn',
        title: '无可用桌面',
        sub: '被控端当前无法打开输入桌面（可能处于无桌面会话）；将自动重试',
        detail: '连接保持中 · 线路 P2P 直连 · 已等待 00:08 · 桌面类型：无\n原因：open_input_desktop_failed (Win32=5)',
        login: false, mode: 'control', cc: false, success: false
      },
      switching: {
        chip: '切换桌面', overlay: 'recovery',
        title: '正在切换桌面…',
        sub: '被控端正在切换输入桌面（Default ↔ 登录界面），画面恢复后自动继续',
        delayed: false, login: false, mode: 'control', cc: false, success: false
      },
      helper_recovering: {
        chip: '助手恢复中', overlay: 'recovery',
        title: '正在恢复被控端桌面…',
        sub: '桌面助手正在自动重启，网络连接保持，画面恢复后自动继续',
        delayed: false, login: false, mode: 'control', cc: false, success: false
      },
      helper_delayed: {
        chip: '恢复较慢', overlay: 'recovery',
        title: '正在恢复被控端桌面…',
        sub: '桌面助手重启中（连续失败退避，冷却 30s），网络连接保持，恢复后画面自动继续',
        delayed: true, login: false, mode: 'control', cc: false, success: false
      },
      recovered: {
        chip: '恢复成功', overlay: 'none', login: false, mode: 'control', cc: false, success: true
      },
      winlogon_control: {
        chip: '登录·可输入', overlay: 'none', login: true, mode: 'control', cc: true,
        inputKind: 'available', inputText: '可输入', inputTip: '当前登录界面可键鼠输入（助手绑定 Winlogon 桌面）',
        sas: 'enabled', sasReason: '', sasTip: '发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS）',
        clipboard: false, success: false
      },
      winlogon_viewonly: {
        chip: '登录·仅观看', overlay: 'none', login: true, mode: 'view', cc: true,
        inputKind: 'viewonly', inputText: '仅观看 · 输入受限', inputTip: '仅观看模式：键鼠输入与 Ctrl+Alt+Del 均不可用',
        sas: 'disabled', sasReason: '仅观看不可用', sasTip: '仅观看模式不可发送 Ctrl+Alt+Del；切换为「控制」后可用',
        clipboard: false, success: false
      },
      winlogon_no_sas: {
        chip: '登录·无SAS能力', overlay: 'none', login: true, mode: 'control', cc: true,
        inputKind: 'available', inputText: '可输入', inputTip: '当前登录界面可键鼠输入',
        sas: 'disabled', sasReason: '需开机自启服务', sasTip: '当前被控端不支持 Ctrl+Alt+Del（需在被控端设置中开启开机自启服务）',
        clipboard: false, success: false
      },
      winlogon_limited: {
        chip: '登录·输入受限', overlay: 'none', login: true, mode: 'control', cc: true,
        inputKind: 'limited', inputText: '输入受限', inputTip: '被控端当前桌面未开放键鼠输入（安全桌面策略或助手未就绪）；仍可通过 Ctrl+Alt+Del 唤起安全桌面',
        sas: 'enabled', sasReason: '', sasTip: '发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS）',
        clipboard: false, success: false
      },
      winlogon_sending: {
        chip: '发送中', overlay: 'none', login: true, mode: 'control', cc: true,
        inputKind: 'available', inputText: '可输入', inputTip: '当前登录界面可键鼠输入',
        sas: 'sending', sasReason: '发送中…', sasTip: '正在请求被控端发送 Ctrl+Alt+Del…',
        clipboard: false, success: false
      }
    };

    let current = 'winlogon_control';
    let sasTimer = null;
    let successTimer = null;

    const el = {
      root: $('#remote-window'),
      overlay: $('#as-overlay'),
      ovFull: $('#ov-full'),
      ovFullGlyph: $('#ov-full-glyph'),
      ovFullTitle: $('#ov-full-title'),
      ovFullSub: $('#ov-full-sub'),
      ovFullDetail: $('#ov-full-detail'),
      ovRecovery: $('#ov-recovery'),
      ovRecoveryTop: $('#ov-recovery-top'),
      ovRecTitle: $('#ov-rec-title'),
      ovRecSub: $('#ov-rec-sub'),
      ovRecDelay: $('#ov-rec-delay'),
      loginScene: $('#scene-login'),
      loginChip: $('#login-chip'),
      loginInput: $('#login-input'),
      loginInputText: $('#login-input-text'),
      loginSas: $('#login-sas'),
      loginSasIcon: $('#login-sas-icon'),
      loginSasText: $('#login-sas-text'),
      ccPanel: $('#cc-panel'),
      ccTrigger: $('#cc-trigger'),
      modePill: $('#mode-pill'),
      modePillText: $('#mode-pill-text'),
      disconnectText: $('#disconnect-text'),
      successChip: $('#recovery-success'),
      netChip: $('#remote-net'),
      sasItem: $('#cc-sas-item'),
      sasMeta: $('#cc-sas-meta'),
      sasReason: $('#cc-sas-reason')
    };

    function setLoginSasVisual(st) {
      const disabled = st.sas !== 'enabled';
      el.loginSas.disabled = disabled;
      el.loginSas.classList.toggle('is-sending', st.sas === 'sending');
      el.loginSas.title = st.sasTip || '';
      el.loginSas.setAttribute('aria-label', st.sas === 'enabled' ? '发送 Ctrl+Alt+Del' : (st.sasTip || 'Ctrl+Alt+Del 不可用'));
      if (st.sas === 'sending') {
        el.loginSasIcon.innerHTML = '<span class="auto-spin auto-spin--light"></span>';
        el.loginSasText.textContent = '发送中…';
      } else {
        const icon = st.sas === 'disabled' && st.sasReason === '需开机自启服务' ? SVG.lock : SVG.keyboard;
        el.loginSasIcon.innerHTML = icon;
        el.loginSasText.textContent = 'Ctrl+Alt+Del';
      }
      // 控制中心项
      const itemDisabled = st.sas !== 'enabled';
      el.sasItem.classList.toggle('is-disabled', itemDisabled);
      el.sasItem.setAttribute('aria-disabled', String(itemDisabled));
      el.sasItem.title = st.sasTip || '';
      if (st.sas === 'sending') {
        $('#cc-sas-icon').innerHTML = '<span class="cc-spin"></span>';
        $('#cc-sas-label').textContent = '发送中…';
        el.sasMeta.hidden = false;
        el.sasMeta.textContent = '请求中';
        el.sasReason.hidden = true;
      } else if (itemDisabled) {
        $('#cc-sas-icon').innerHTML = SVG.lock;
        $('#cc-sas-label').textContent = 'Ctrl+Alt+Del';
        el.sasMeta.hidden = true;
        el.sasReason.hidden = false;
        el.sasReason.innerHTML = SVG.lock + '<span>' + esc(st.sasReason) + '</span>';
      } else {
        $('#cc-sas-icon').innerHTML = SVG.keyboard;
        $('#cc-sas-label').textContent = 'Ctrl+Alt+Del';
        el.sasMeta.hidden = false;
        el.sasMeta.textContent = 'SendSAS';
        el.sasReason.hidden = true;
      }
    }

    function renderRemote(id) {
      const st = REMOTE_STATES[id] || REMOTE_STATES.winlogon_control;
      current = id;
      window.clearTimeout(sasTimer);
      window.clearTimeout(successTimer);

      // 覆盖层
      if (st.overlay === 'none') {
        el.overlay.hidden = true;
      } else {
        el.overlay.hidden = false;
        const isFull = st.overlay === 'full';
        el.ovFull.hidden = !isFull;
        el.ovRecovery.hidden = isFull;
        el.ovRecoveryTop.hidden = isFull;
        if (isFull) {
          el.ovFullGlyph.className = 'as-wait-glyph ' + (st.glyphClass || '');
          el.ovFullGlyph.innerHTML = st.glyph === 'warn' ? SVG.warn : SVG.monitor;
          el.ovFullTitle.textContent = st.title;
          el.ovFullSub.textContent = st.sub;
          el.ovFullDetail.textContent = st.detail;
        } else {
          el.ovRecTitle.textContent = st.title;
          el.ovRecSub.textContent = st.sub;
          el.ovRecDelay.hidden = !st.delayed;
        }
      }

      // 场景：默认桌面 vs Winlogon 演示帧
      el.loginScene.hidden = !st.login;
      el.loginChip.hidden = !st.login;
      $$('.desktop-icons, .remote-taskbar').forEach((n) => { n.hidden = !!st.login; });
      if (st.login) {
        el.loginInput.className = 'as-login-input as-login-input--' + st.inputKind;
        el.loginInputText.textContent = st.inputText;
        el.loginInput.title = st.inputTip || '';
        setLoginSasVisual(st);
      }

      // 会话模式胶囊
      if (st.mode === 'view') {
        el.modePill.classList.add('mode-pill--view');
        el.modePillText.textContent = '林知远 · 仅观看';
        el.disconnectText.textContent = '结束观看';
      } else {
        el.modePill.classList.remove('mode-pill--view');
        el.modePillText.textContent = '林知远 · 鼠标控制';
        el.disconnectText.textContent = '断开';
      }

      // 控制中心：仅演示状态展开；点击顶栏按钮可手动开关
      el.ccPanel.classList.toggle('is-open', !!st.cc);
      el.ccPanel.classList.toggle('is-closed', !st.cc);
      el.ccPanel.setAttribute('aria-hidden', String(!st.cc));
      el.ccTrigger.classList.toggle('is-active', !!st.cc);
      el.ccTrigger.setAttribute('aria-expanded', String(!!st.cc));

      // 剪贴板隔离提示
      $('#cc-clipboard-note').hidden = !(st.login && st.clipboard === false);

      // 恢复成功胶囊（停留 2.2s 后自动淡出，演示为静态点击查看）
      el.successChip.hidden = !st.success;
      if (st.success) {
        successTimer = window.setTimeout(() => { el.successChip.hidden = true; }, 2600);
      }

      $$('.proto-chip[data-state]').forEach((b) => b.classList.toggle('is-active', b.dataset.state === id));
    }

    function simulateSasClick() {
      if (current === 'winlogon_control' || current === 'winlogon_limited') {
        const base = current;
        const st = Object.assign({}, REMOTE_STATES[base], { sas: 'sending', sasReason: '发送中…', sasTip: '正在请求被控端发送 Ctrl+Alt+Del…' });
        setLoginSasVisual(st);
        window.clearTimeout(sasTimer);
        sasTimer = window.setTimeout(() => {
          setLoginSasVisual(REMOTE_STATES[base]);
          toast('已发送 Ctrl+Alt+Del', 'success', 2200);
        }, 700);
      } else if (current === 'winlogon_viewonly' || current === 'winlogon_no_sas') {
        toast(REMOTE_STATES[current].sasTip, 'warn', 3000);
      }
    }

    el.loginSas.addEventListener('click', (e) => {
      e.stopPropagation();
      if (el.loginSas.disabled) {
        toast(REMOTE_STATES[current].sasTip || 'Ctrl+Alt+Del 不可用', 'warn', 3000);
        return;
      }
      simulateSasClick();
    });

    el.sasItem.addEventListener('click', (e) => {
      e.stopPropagation();
      if (el.sasItem.classList.contains('is-disabled')) {
        toast(REMOTE_STATES[current].sasTip || 'Ctrl+Alt+Del 不可用', 'warn', 3000);
        return;
      }
      simulateSasClick();
    });

    el.ccTrigger.addEventListener('click', () => {
      const open = !el.ccPanel.classList.contains('is-open');
      el.ccPanel.classList.toggle('is-open', open);
      el.ccPanel.classList.toggle('is-closed', !open);
      el.ccPanel.setAttribute('aria-hidden', String(!open));
      el.ccTrigger.classList.toggle('is-active', open);
      el.ccTrigger.setAttribute('aria-expanded', String(open));
    });

    document.addEventListener('click', (e) => {
      if (e.target.closest('#cc-panel') || e.target.closest('#cc-trigger')) return;
      if (el.ccPanel.classList.contains('is-open')) {
        el.ccPanel.classList.remove('is-open');
        el.ccPanel.classList.add('is-closed');
        el.ccPanel.setAttribute('aria-hidden', 'true');
        el.ccTrigger.classList.remove('is-active');
        el.ccTrigger.setAttribute('aria-expanded', 'false');
      }
    });

    $$('[data-disconnect]').forEach((btn) => {
      btn.addEventListener('click', () => toast('原型：已请求断开远控并返回设备列表', 'info', 2400));
    });
    $$('[data-retry]').forEach((btn) => {
      btn.addEventListener('click', () => {
        toast('原型：已断开并重试连接', 'info', 2400);
        renderRemote('waiting_login');
      });
    });

    function buildRemoteBar() {
      const bar = $('#proto-bar');
      if (!bar) return;
      bar.innerHTML = '<span class="proto-bar__label">原型状态</span>' +
        Object.keys(REMOTE_STATES).map((id) => '<button type="button" class="proto-chip" data-state="' + id + '">' + esc(REMOTE_STATES[id].chip) + '</button>').join('') +
        '<span class="proto-hint">Winlogon 画面为被控端真实抓屏帧的演示占位；产品不伪造登录界面</span>';
      $$('.proto-chip[data-state]', bar).forEach((btn) => {
        btn.addEventListener('click', () => renderRemote(btn.dataset.state));
      });
    }

    buildRemoteBar();
    const q = new URLSearchParams(location.search).get('state');
    renderRemote(REMOTE_STATES[q] ? q : 'winlogon_control');
  }
})();
