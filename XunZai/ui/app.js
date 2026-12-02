(function () {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const webview = window.chrome && window.chrome.webview;
  const pending = new Map();
  const jobEls = new Map();
  let sequence = 0;

  let tabs = [];
  let activeId = 0;
  let activeState = { url: '', blank: true, canGoBack: false, canGoForward: false };
  let maxThreads = 16;
  let sheetOpen = false;

  const QUICK_LINKS = [
    { label: '百度', url: 'https://www.baidu.com' },
    { label: '必应', url: 'https://www.bing.com' },
    { label: 'GitHub', url: 'https://github.com' },
    { label: '哔哩哔哩', url: 'https://www.bilibili.com' },
    { label: '知乎', url: 'https://www.zhihu.com' },
  ];

  /* ---------------- bridge ---------------- */

  function call(method, params) {
    if (!webview) {
      return Promise.reject(new Error('未检测到 迅载 宿主，请通过 XunZai.exe 启动'));
    }
    return new Promise((resolve, reject) => {
      const id = 'r' + (++sequence);
      pending.set(id, { resolve, reject });
      webview.postMessage({ id, method, params: params || {} });
      setTimeout(() => {
        if (pending.has(id)) {
          pending.delete(id);
          reject(new Error('调用超时：' + method));
        }
      }, 20000);
    });
  }

  if (webview) {
    webview.addEventListener('message', (event) => {
      const message = event.data;
      if (!message) return;
      if (message.id && pending.has(message.id)) {
        const entry = pending.get(message.id);
        pending.delete(message.id);
        if (message.ok) entry.resolve(message.result);
        else entry.reject(new Error(message.error || '调用失败'));
        return;
      }
      if (message.event) handleEvent(message.event, message.payload);
    });
  }

  function handleEvent(kind, payload) {
    switch (kind) {
      case 'system.info':
        renderMachine(payload || {});
        break;
      case 'tabs.changed':
        tabs = (payload && payload.tabs) || [];
        activeId = payload ? payload.activeId : 0;
        if (!tabs.some((tab) => tab.id === activeId)) {
          activeState = { url: '', blank: true, canGoBack: false, canGoForward: false };
          syncAddressBar();
          syncNavButtons();
          syncHomeVisibility();
        }
        renderTabs();
        break;
      case 'tab.state':
        if (payload && payload.id === activeId) {
          if (payload.url && payload.url !== lastUrl) {
            lastUrl = payload.url;
            translateState = 'idle';
            setTranslateButton('译', '翻译此页', false, false);
          }
          activeState = payload;
          syncAddressBar();
          syncNavButtons();
          syncHomeVisibility();
          syncStar();
          requestAnimationFrame(syncViewport);
        }
        break;
      case 'translate.state':
        onTranslateState(payload || {});
        break;
      case 'library.changed':
        refreshLibrary();
        break;
      case 'downloads.progress':
        renderJobs((payload && payload.jobs) || []);
        break;
      case 'sniff':
        onSniff(payload || {});
        break;
      case 'open.url':
        if (payload && payload.url) navigateUrl(payload.url);
        break;
      case 'tab.error':
        console.warn('tab error', payload);
        break;
      default:
        break;
    }
  }

  /* ---------------- tabs ---------------- */

  function renderTabs() {
    const host = $('tabs');
    host.textContent = '';
    tabs.forEach((tab) => {
      const el = document.createElement('div');
      el.className = 'tab' + (tab.active ? ' active' : '');
      el.title = tab.url || tab.title;

      const favicon = document.createElement('span');
      favicon.className = 'favicon';
      const label = document.createElement('span');
      label.className = 'label';
      label.textContent = tab.title || '新标签页';
      const close = document.createElement('button');
      close.className = 'close';
      close.type = 'button';
      close.textContent = '×';
      close.addEventListener('click', (event) => {
        event.stopPropagation();
        closeTab(tab.id);
      });

      el.appendChild(favicon);
      el.appendChild(label);
      el.appendChild(close);
      el.addEventListener('click', () => activateTab(tab.id));
      host.appendChild(el);
    });
    requestAnimationFrame(syncViewport);
  }

  function newTab(url) {
    return call('tabs.new', url ? { url } : {}).then((result) => result && result.id);
  }

  function activateTab(id) {
    if (id === activeId) return;
    call('tabs.activate', { id }).catch(() => {});
  }

  function closeTab(id) {
    call('tabs.close', { id }).catch(() => {});
  }

  /* ---------------- navigation ---------------- */

  function normalizeUrl(raw) {
    const value = String(raw || '').trim();
    if (!value) return null;
    if (/^(https?|file|about):/i.test(value)) return value;
    if (/\s/.test(value)) return 'https://www.bing.com/search?q=' + encodeURIComponent(value);
    if (/^[^\s/]+\.[^\s/]{2,}/.test(value)) return 'https://' + value;
    return 'https://www.bing.com/search?q=' + encodeURIComponent(value);
  }

  function navigateUrl(raw) {
    const target = normalizeUrl(raw);
    if (!target) return;
    if (!tabs.length || !activeId) {
      newTab(target);
      return;
    }
    $('address').value = target;
    call('tab.navigate', { id: activeId, url: target }).catch((error) => console.warn(error));
  }

  function syncAddressBar() {
    const input = $('address');
    if (document.activeElement === input) return;
    const url = activeState.url && activeState.url !== 'about:blank' ? activeState.url : '';
    input.value = url;
    $('scheme').textContent = url ? '🔒' : '⌕';
  }

  function syncNavButtons() {
    $('back').disabled = !activeState.canGoBack;
    $('forward').disabled = !activeState.canGoForward;
  }

  function syncHomeVisibility() {
    const blank = !activeState.url || activeState.url === 'about:blank' || activeState.blank === true;
    $('home').classList.toggle('hidden', !blank);
  }

  function goHome() {
    if (activeId) call('tab.navigate', { id: activeId, url: 'about:blank' }).catch(() => {});
    activeState = { url: '', blank: true, canGoBack: false, canGoForward: false };
    syncAddressBar();
    syncHomeVisibility();
  }

  /* ---------------- viewport (native page surface) ---------------- */

  let viewportPending = false;

  function syncViewport() {
    if (!webview) return;
    const rect = $('pageHost').getBoundingClientRect();
    if (rect.width < 2 || rect.height < 2) return;
    if (viewportPending) return;
    viewportPending = true;
    requestAnimationFrame(() => {
      viewportPending = false;
      call('page.viewport', {
        x: rect.x,
        y: rect.y,
        width: rect.width,
        height: rect.height,
        dpr: window.devicePixelRatio || 1,
      }).catch(() => {});
    });
  }

  function refreshSaveDir() {
    call('settings.state')
      .then((payload) => {
        const dir = (payload && payload.downloadDir) || '';
        $('saveDir').textContent = dir || '（默认下载文件夹）';
        $('saveDir').title = dir;
      })
      .catch(() => {});
  }

  /* ---------------- page translation ---------------- */

  function setTranslateButton(text, title, on, disabled) {
    const button = $('translateBtn');
    button.textContent = text;
    button.title = title;
    button.classList.toggle('on', !!on);
    button.disabled = !!disabled;
  }

  function onTranslateState(payload) {
    if (payload.state === 'working') {
      setTranslateButton('…', '正在翻译…', false, true);
      return;
    }
    if (payload.state === 'done') {
      translateState = 'done';
      setTranslateButton('译', '已翻译 ' + (payload.count || 0) + ' 处 · 点击还原', true, false);
      return;
    }
    if (payload.state === 'empty') {
      translateState = 'idle';
      setTranslateButton('译', '页面里没有可翻译的外文', false, false);
      return;
    }
    if (payload.state === 'failed') {
      translateState = 'idle';
      setTranslateButton('译', '翻译失败，点击重试', false, false);
      return;
    }
    if (payload.state === 'reverted') {
      translateState = 'idle';
      setTranslateButton('译', '翻译此页', false, false);
    }
  }

  function toggleTranslate() {
    const button = $('translateBtn');
    if (button.disabled) return;
    if (!activeState.url || activeState.url === 'about:blank') {
      setTranslateButton('译', '先打开一个网页', false, false);
      return;
    }
    if (translateState === 'done') {
      translateState = 'idle';
      call('translate.revert').catch(() => {});
      return;
    }
    call('translate.page').catch((error) => {
      setTranslateButton('译', error.message || '翻译失败', false, false);
    });
  }

  /* ---------------- downloads ---------------- */

  function setSheet(open, tab) {
    if (!open) {
      sheetOpen = false;
      $('shell').classList.remove('sheet-open');
      setTimeout(syncViewport, 200);
      return;
    }
    if (tab) panelTab = tab;
    sheetOpen = true;
    $('shell').classList.add('sheet-open');
    Array.prototype.forEach.call(document.querySelectorAll('.panel-body'), (body) => {
      body.classList.toggle('hidden', body.dataset.panel !== panelTab);
    });
    Array.prototype.forEach.call(document.querySelectorAll('.sheet-tab'), (item) => {
      item.classList.toggle('active', item.dataset.panel === panelTab);
    });
    refreshLibrary();
    requestAnimationFrame(syncViewport);
    setTimeout(syncViewport, 200);
  }

  function badgeCount(list) {
    return list.filter((job) => ['queued', 'probing', 'running', 'paused'].indexOf(job.state) >= 0).length;
  }

  function renderJobs(list) {
    const host = $('jobs');
    const empty = $('jobsEmpty');
    $('dlBadge').textContent = String(badgeCount(list));
    $('dlBadge').className = 'badge' + (badgeCount(list) === 0 ? ' zero' : '');

    if (!list.length) {
      if (!empty) {
        const note = document.createElement('div');
        note.className = 'jobs-empty';
        note.id = 'jobsEmpty';
        note.textContent = '还没有下载任务。浏览网页时点击下载链接，会自动出现在这里。';
        host.appendChild(note);
      }
      jobEls.forEach((el) => el.remove());
      jobEls.clear();
      return;
    }
    if (empty) empty.remove();

    const seen = new Set();
    list.forEach((job) => {
      seen.add(job.id);
      let el = jobEls.get(job.id);
      if (!el) {
        el = buildJobEl(job);
        jobEls.set(job.id, el);
        host.appendChild(el);
      }
      updateJobEl(el, job);
    });
    jobEls.forEach((el, id) => {
      if (!seen.has(id)) {
        el.remove();
        jobEls.delete(id);
      }
    });
  }

  function buildJobEl(job) {
    const el = document.createElement('div');
    el.className = 'job';
    el.dataset.id = String(job.id);
    el.innerHTML =
      '<div class="job-top">' +
        '<span class="job-name"></span>' +
        '<span class="job-pct">0%</span>' +
      '</div>' +
      '<div class="job-track"><div class="job-fill"></div></div>' +
      '<div class="job-meta">' +
        '<span class="state"></span>' +
        '<span class="size"></span>' +
        '<span class="grow"></span>' +
        '<span class="speed"></span>' +
      '</div>' +
      '<div class="job-actions">' +
        '<button type="button" data-act="pause">暂停</button>' +
        '<button type="button" data-act="cancel">取消</button>' +
        '<button type="button" data-act="folder">打开文件夹</button>' +
      '</div>';

    el.addEventListener('click', (event) => {
      const button = event.target.closest('button[data-act]');
      if (!button) return;
      const act = button.dataset.act;
      const id = Number(el.dataset.id);
      if (act === 'pause') {
        const paused = button.dataset.paused === '1';
        call(paused ? 'downloads.resume' : 'downloads.pause', { id }).catch(() => {});
      } else if (act === 'cancel') {
        call('downloads.cancel', { id }).catch(() => {});
      } else if (act === 'folder') {
        call('downloads.openFolder', { id }).catch(() => {});
      }
    });
    return el;
  }

  function stateLabel(state) {
    const map = {
      queued: '排队中',
      probing: '解析中',
      running: '下载中',
      paused: '已暂停',
      completed: '已完成',
      failed: '失败',
      canceled: '已取消',
    };
    return map[state] || state;
  }

  function formatBytes(value) {
    if (!isFinite(value) || value <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let index = 0;
    let size = value;
    while (size >= 1024 && index < units.length - 1) {
      size /= 1024;
      index++;
    }
    const digits = size >= 100 ? 0 : size >= 10 ? 1 : 2;
    return size.toFixed(digits) + ' ' + units[index];
  }

  function updateJobEl(el, job) {
    const total = Number(job.total) || 0;
    const received = Number(job.received) || 0;
    const percent = total > 0 ? Math.min(100, (received / total) * 100) : 0;
    const state = job.state || 'queued';

    el.querySelector('.job-name').textContent = job.fileName || job.url || '下载任务';
    el.querySelector('.job-name').title = job.savePath || job.url || '';
    el.querySelector('.job-pct').textContent = state === 'completed' ? '100%' : percent.toFixed(0) + '%';
    el.querySelector('.job-fill').style.width = percent + '%';

    const stateEl = el.querySelector('.state');
    stateEl.textContent = stateLabel(state);
    stateEl.className = 'state ' + state;

    const sizeEl = el.querySelector('.size');
    sizeEl.textContent = total > 0 ? formatBytes(received) + ' / ' + formatBytes(total) : '';

    const speedEl = el.querySelector('.speed');
    speedEl.textContent = state === 'running' && job.speed ? formatBytes(job.speed) + '/s' : '';

    const pauseBtn = el.querySelector('button[data-act="pause"]');
    const cancelBtn = el.querySelector('button[data-act="cancel"]');
    const folderBtn = el.querySelector('button[data-act="folder"]');

    if (state === 'paused') {
      pauseBtn.hidden = false;
      pauseBtn.textContent = '继续';
      pauseBtn.dataset.paused = '1';
    } else if (state === 'running' || state === 'probing') {
      pauseBtn.hidden = false;
      pauseBtn.textContent = '暂停';
      pauseBtn.dataset.paused = '0';
    } else {
      pauseBtn.hidden = true;
    }

    cancelBtn.hidden = !(state === 'running' || state === 'probing' || state === 'paused' || state === 'queued');
    folderBtn.hidden = !(state === 'completed' || state === 'paused' || state === 'canceled');
  }

  function onSniff(payload) {
    setSheet(true, 'jobs');
    if (payload.started === false) {
      $('dlUrl').value = payload.url || '';
      return;
    }
    $('dlBtn').animate(
      [{ transform: 'scale(1)' }, { transform: 'scale(1.12)' }, { transform: 'scale(1)' }],
      { duration: 320 }
    );
  }

  /* ---------------- machine info ---------------- */

  function renderMachine(payload) {
    const parts = [];
    const logical = Number(payload.logicalCores) || 0;
    const physical = Number(payload.physicalCores) || 0;
    if (logical > 0) {
      parts.push(physical > 0 && physical !== logical ? physical + ' 核 / ' + logical + ' 线程' : logical + ' 核');
    }
    if (payload.cpu) parts.push(payload.cpu);
    if (payload.gpu) parts.push(payload.gpu);
    if (payload.os) parts.push(payload.os);
    if (payload.webview) parts.push('WebView2 ' + payload.webview);
    $('machine').textContent = parts.join(' · ') || '—';
    if (payload.appVersion) $('ver').textContent = 'v' + payload.appVersion;

    if (logical > 0) {
      maxThreads = Math.max(8, Math.min(64, logical * 4));
      $('dlUrl').placeholder = '粘贴直链，按 PCL 分段算法并发 ' + maxThreads + ' 线程下载';
    }
  }

  /* ---------------- library: bookmarks / history / download records ---------------- */

  let panelTab = 'jobs';
  let library = { bookmarks: [], history: [], downloads: [] };
  let translateState = 'idle';
  let lastUrl = '';

  function refreshLibrary() {
    call('library.state')
      .then((payload) => {
        library = {
          bookmarks: (payload && payload.bookmarks) || [],
          history: (payload && payload.history) || [],
          downloads: (payload && payload.downloads) || [],
        };
        renderLibrary();
        syncStar();
      })
      .catch(() => {});
  }

  function isBookmarked(url) {
    return library.bookmarks.some((item) => item.url === url);
  }

  function clearLibrary(kind) {
    call('library.clear', { kind })
      .then((payload) => {
        library = {
          bookmarks: (payload && payload.bookmarks) || [],
          history: (payload && payload.history) || [],
          downloads: (payload && payload.downloads) || [],
        };
        renderLibrary();
        syncStar();
      })
      .catch(() => {});
  }

  function syncStar() {
    const url = activeState.url && activeState.url !== 'about:blank' ? activeState.url : '';
    const on = !!url && isBookmarked(url);
    const star = $('starBtn');
    star.textContent = on ? '★' : '☆';
    star.classList.toggle('on', on);
    star.disabled = !url;
  }

  function toggleBookmark() {
    const url = activeState.url;
    if (!url || url === 'about:blank') return;
    call('library.bookmark.toggle', { url, title: activeState.title || url })
      .then((payload) => {
        library = {
          bookmarks: (payload && payload.bookmarks) || [],
          history: (payload && payload.history) || [],
          downloads: (payload && payload.downloads) || [],
        };
        renderLibrary();
        syncStar();
      })
      .catch(() => {});
  }

  function formatWhen(ms) {
    if (!ms) return '';
    const diff = Date.now() - ms;
    if (diff < 60000) return '刚刚';
    if (diff < 3600000) return Math.floor(diff / 60000) + ' 分钟前';
    if (diff < 86400000) return Math.floor(diff / 3600000) + ' 小时前';
    return Math.floor(diff / 86400000) + ' 天前';
  }

  function buildLibraryRow(row, tagText, tagClass) {
    const el = document.createElement('div');
    el.className = 'lib-row';

    const main = document.createElement('div');
    main.className = 'row-main';
    const title = document.createElement('div');
    title.className = 'row-title';
    title.textContent = row.fileName || row.title || row.url;
    const sub = document.createElement('div');
    sub.className = 'row-sub';
    sub.textContent = row.url;
    main.appendChild(title);
    main.appendChild(sub);
    el.appendChild(main);

    if (tagText) {
      const tag = document.createElement('span');
      tag.className = 'row-tag' + (tagClass ? ' ' + tagClass : '');
      tag.textContent = tagText;
      el.appendChild(tag);
    }

    el.addEventListener('click', () => {
      setSheet(false);
      navigateUrl(row.url);
    });
    return el;
  }

  function fillLibraryList(host, rows, emptyText, tagOf) {
    host.textContent = '';
    if (!rows.length) {
      const empty = document.createElement('div');
      empty.className = 'lib-empty';
      empty.textContent = emptyText;
      host.appendChild(empty);
      return;
    }
    rows.forEach((row) => {
      const tag = tagOf ? tagOf(row) : null;
      host.appendChild(buildLibraryRow(row, tag && tag.text, tag && tag.cls));
    });
  }

  function renderLibrary() {
    fillLibraryList(
      $('bookmarkList'),
      library.bookmarks,
      '还没有书签：点地址栏右侧的 ☆ 收藏当前页。',
      null
    );
    fillLibraryList(
      $('historyList'),
      library.history,
      '还没有浏览记录。',
      (row) => ({ text: formatWhen(row.visitedAt), cls: '' })
    );
  }

  /* ---------------- boot ---------------- */

  $('newTab').addEventListener('click', () => newTab());
  $('homeBtn').addEventListener('click', goHome);
  $('back').addEventListener('click', () => call('tab.back', { id: activeId }).catch(() => {}));
  $('forward').addEventListener('click', () => call('tab.forward', { id: activeId }).catch(() => {}));
  $('reload').addEventListener('click', () => call('tab.reload', { id: activeId }).catch(() => {}));

  $('address').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      navigateUrl($('address').value);
      event.target.blur();
    }
    if (event.key === 'Escape') {
      syncAddressBar();
      event.target.blur();
    }
  });

  $('homeSearch').addEventListener('submit', (event) => {
    event.preventDefault();
    navigateUrl($('homeInput').value);
  });

  $('dlBtn').addEventListener('click', () => setSheet(!sheetOpen, 'jobs'));
  $('translateBtn').addEventListener('click', toggleTranslate);
  $('changeDir').addEventListener('click', () => {
    call('shell.pickFolder')
      .then((payload) => {
        const dir = (payload && payload.downloadDir) || '';
        $('saveDir').textContent = dir || '（默认下载文件夹）';
        $('saveDir').title = dir;
      })
      .catch(() => {});
  });
  $('starBtn').addEventListener('click', toggleBookmark);
  $('menuBtn').addEventListener('click', () => setSheet(!sheetOpen, 'bookmarks'));

  Array.prototype.forEach.call(document.querySelectorAll('.sheet-tab'), (tab) => {
    tab.addEventListener('click', () => setSheet(true, tab.dataset.panel));
  });

  $('clearBookmarks').addEventListener('click', () => clearLibrary('bookmarks'));
  $('clearHistory').addEventListener('click', () => clearLibrary('history'));
  $('closeSheet').addEventListener('click', () => setSheet(false));
  $('dlStart').addEventListener('click', () => {
    const url = $('dlUrl').value.trim();
    if (!url) {
      $('dlUrl').focus();
      return;
    }
    call('downloads.start', { url, threads: maxThreads })
      .then(() => {
        $('dlUrl').value = '';
      })
      .catch((error) => console.warn(error));
  });
  $('dlUrl').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') $('dlStart').click();
  });

  window.addEventListener('keydown', (event) => {
    const ctrl = event.ctrlKey || event.metaKey;
    if (ctrl && event.key.toLowerCase() === 't') {
      event.preventDefault();
      newTab();
    } else if (ctrl && event.key.toLowerCase() === 'w') {
      event.preventDefault();
      if (activeId) closeTab(activeId);
    } else if (ctrl && event.key.toLowerCase() === 'l') {
      event.preventDefault();
      $('address').focus();
      $('address').select();
    } else if (event.key === 'Escape' && sheetOpen) {
      setSheet(false);
    }
  });

  QUICK_LINKS.forEach((item) => {
    const link = document.createElement('a');
    link.href = '#';
    link.innerHTML = '<span class="dot"></span>' + item.label;
    link.addEventListener('click', (event) => {
      event.preventDefault();
      navigateUrl(item.url);
    });
    $('quick').appendChild(link);
  });

  if (window.ResizeObserver) {
    new ResizeObserver(() => syncViewport()).observe($('pageHost'));
    new ResizeObserver(() => syncViewport()).observe($('stage'));
  }
  window.addEventListener('resize', syncViewport);

  syncHomeVisibility();
  syncNavButtons();
  syncStar();

  if (webview) {
    call('system.info').then((payload) => payload && payload.cpu && renderMachine(payload)).catch(() => {});
    refreshLibrary();
    refreshSaveDir();
    // 宿主会先把已有标签推过来（界面崩溃重建时会恢复标签），
    // 只有确实没有标签时才新建一个，避免每次重建都多出一个空白页。
    setTimeout(() => {
      if (!tabs.length) newTab();
    }, 600);
  } else {
    $('machine').textContent = '请通过 XunZai.exe 启动（当前在普通浏览器中打开）';
  }
})();
