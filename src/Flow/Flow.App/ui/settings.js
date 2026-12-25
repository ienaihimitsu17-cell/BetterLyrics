// Settings window (mockup "Flow 설정"). Flow sends: settings, pearStatus, page, toast, modes, theme.
// The page sends set {key, value}, capture {on}, close, and the common open… commands.
(() => {
  const $ = s => document.querySelector(s);
  const $$ = s => [...document.querySelectorAll(s)];
  const P = flow.player;
  const win = $('#win');
  let S = {}, data = {}, page = 'general', mode = 'B';

  const PAGES = [
    ['general', '일반', 'sliders', '#5B7BD9'], ['modes', '화면 모드', 'layers', '#E2553F'], ['screen', '모양', 'brush', '#C2407A'],
    ['lyrics', '가사', 'text', '#E39A1C'], ['connect', '음악 앱', 'music', '#1C7ED6'], ['keys', '단축키', 'key', '#2F9E5B'],
    ['about', '정보', 'info', '#6A7A8C'],
  ];
  const MOVED = { help: 'about' }; // pages that were merged into another
  $('#nav').innerHTML = PAGES.map(([id, name, icon, c]) => `<button class="nav" data-go="${id}" aria-label="${name}" style="--c:${c}"><span class="ni">${flow.icon(icon, 15, 2)}</span><span class="nav-label">${name}</span></button>`).join('');
  $('#close').innerHTML = flow.icon('close', 14, 2.4, '닫기');

  const navHistory = P.navigation(page, () => $('.page.on').scrollTop, (id, top) => {
    go(id);
    $('.page.on').scrollTop = top;
    flow.send('settingsPage', { value: page });
  });
  const go = id => {
    id = MOVED[id] || id;
    if (!PAGES.some(p => p[0] === id)) id = 'general';
    navHistory.record(id);
    if (id !== 'keys') stopRecording();
    if (page === 'connect' && id !== page && status) repair(status.state, !!status.busy);
    page = id;
    $$('.nav').forEach(n => n.classList.toggle('on', n.dataset.go === id));
    $$('.page').forEach(p => p.classList.toggle('on', p.dataset.page === id));
    requestAnimationFrame(regions);
  };
  $('#brand').addEventListener('click', () => {
    go('general');
    flow.send('settingsPage', { value: page });
    P.scrollStart([$('.page.on'), $('#nav')]);
  });
  flow.on('page', m => {
    go(m.value);
    if (m.value === 'connect') $('.page[data-page="connect"]').scrollTop = 0;
  });

  const send = (key, value, extra = {}) => flow.send('set', { key, value, ...extra });

  // ---------- toggles and pills ----------
  const toggleState = (t, on) => {
    t.classList.toggle('on', on);
    t.setAttribute('aria-checked', String(on));
  };
  const nameControl = (el, role, label) => {
    el.setAttribute('role', role);
    el.setAttribute('aria-label', label.trim());
    el.tabIndex = el.classList.contains('disabled') ? -1 : 0;
  };
  $$('.tog[data-key]').forEach(t => nameControl(t, 'switch', t.parentElement.querySelector(':scope > span')?.textContent || t.parentElement.textContent));
  document.addEventListener('keydown', e => {
    if (!e.target.matches('.tog') || ![' ', 'Enter'].includes(e.key)) return;
    e.preventDefault();
    if (!e.repeat) e.target.click();
  });
  const fieldOf = el => el.dataset.field || el.dataset.key;
  $$('.tog[data-key]').forEach(t => t.addEventListener('click', () => {
    const on = !t.classList.contains('on');
    if (plug[t.dataset.key]) { propose(t.dataset.key, on); return; }
    toggleState(t, on);
    S[fieldOf(t)] = on;
    send(t.dataset.key, on);
  }));
  const PILL_FIELD = { gameCompanion: 'gameCompanion', appearance: 'appearance', mood: 'mood', coverSlot: 'coverSlot', lyricsAlign: 'lyricsAlign', lyricsTextSize: 'lyricsTextSize', toastPosition: 'toastPosition', widgetSize: 'widgetSize' };
  $$('.pills[data-key]').forEach(box => {
    box.innerHTML = box.dataset.options.split(',').map(o => { const [v, n] = o.split(':'); return `<button class="pill" data-v="${v}">${n}</button>`; }).join('');
    box.addEventListener('click', e => {
      const b = e.target.closest('.pill');
      if (!b) return;
      box.querySelectorAll('.pill').forEach(x => x.classList.toggle('on', x === b));
      S[PILL_FIELD[box.dataset.key]] = b.dataset.v;
      send(box.dataset.key, b.dataset.v);
    });
  });

  // ---------- sliders ----------
  const SLIDER_FIELD = { blur: 'blurPercent', opacity: 'opacityPercent', radius: 'cornerRadius', captionSize: 'captionSize' };
  const unit = k => k === 'radius' || k === 'captionSize' ? 'px' : '%';
  // 자막 크기 follows 글자 크기 until it is set: show the size it has now.
  const sliderValue = key => key === 'captionSize' ? S.captionSize ?? data.caption?.size ?? 34 : S[SLIDER_FIELD[key]] ?? 0;
  let draggingSlider = null;
  const setSlider = (el, v) => {
    const min = +el.dataset.min || 0, max = +el.dataset.max, f = Math.max(0, Math.min(1, (v - min) / (max - min)));
    el.setAttribute('aria-valuenow', v);
    el.setAttribute('aria-valuetext', Math.round(v) + unit(el.dataset.key));
    el.querySelector('.val').style.width = (f * 100) + '%';
    el.querySelector('.knob').style.left = (f * 100) + '%';
    $(`[data-out="${el.dataset.key}"]`).textContent = Math.round(v) + unit(el.dataset.key);
  };
  $$('.slider').forEach(el => {
    const min = +el.dataset.min || 0, max = +el.dataset.max, key = el.dataset.key;
    nameControl(el, 'slider', el.previousElementSibling.textContent);
    el.setAttribute('aria-valuemin', min);
    el.setAttribute('aria-valuemax', max);
    el.addEventListener('keydown', e => {
      if (e.altKey) return;
      const cur = +el.getAttribute('aria-valuenow');
      const v = { ArrowLeft: cur - 1, ArrowDown: cur - 1, ArrowRight: cur + 1, ArrowUp: cur + 1,
        Home: min, End: max, PageUp: cur + 10, PageDown: cur - 10 }[e.key];
      if (typeof v !== 'number') return;
      e.preventDefault();
      const value = Math.max(min, Math.min(max, v));
      setSlider(el, value);
      S[SLIDER_FIELD[key]] = value;
      send(key, value);
    });
  });
  $$('.slider').forEach(el => el.addEventListener('mousedown', e => {
    if (e.button !== 0) return;
    e.preventDefault();
    const r = el.getBoundingClientRect(), min = +el.dataset.min || 0, max = +el.dataset.max, key = el.dataset.key;
    const at = x => Math.round(min + Math.max(0, Math.min(1, (x - r.left) / r.width)) * (max - min));
    let last = -1, timer = 0;
    draggingSlider = key;
    el.classList.add('dragging');
    const move = x => {
      const v = at(x);
      setSlider(el, v);
      if (v === last) return;
      last = v;
      clearTimeout(timer);
      timer = setTimeout(() => send(key, v), 60); // live preview on the widget
    };
    move(e.clientX);
    const mm = ev => move(ev.clientX);
    const mu = ev => {
      window.removeEventListener('mousemove', mm, true);
      window.removeEventListener('mouseup', mu, true);
      window.removeEventListener('blur', mu);
      el.classList.remove('dragging');
      clearTimeout(timer);
      const v = ev.type === 'blur' ? last : at(ev.clientX);
      S[SLIDER_FIELD[key]] = v;
      send(key, v);
      draggingSlider = null;
    };
    window.addEventListener('mousemove', mm, true);
    window.addEventListener('mouseup', mu, true);
    window.addEventListener('blur', mu);
  }));

  // ---------- 게임 자막 위치 ----------
  // The preview is the game monitor in its own shape; the bars are the sung line and the next one.
  const capWhere = c => {
    const side = Math.round(Math.abs(c.x - .5) * 100);
    return `아래에서 ${Math.round((1 - c.y) * 100)}% · ${side < 1 ? '가운데' : `${c.x < .5 ? '왼쪽' : '오른쪽'}으로 ${side}%`}`;
  };
  function paintCaption() {
    const c = data.caption;
    if (!c) return;
    const mon = $('#capMon'), portrait = c.h > c.w;
    const W = portrait ? Math.round(110 * c.w / c.h) : 168, H = portrait ? 110 : Math.round(168 * c.h / c.w);
    Object.assign(mon.style, { width: W + 'px', height: H + 'px' });
    const size = draggingSlider === 'captionSize' ? +$('.slider[data-key="captionSize"]').getAttribute('aria-valuenow') : c.size;
    const k = W / c.w * (c.scale || 1); // CSS px on the monitor to preview px
    const cx = Math.max(.2, Math.min(.8, c.x)) * W, cy = c.y * H;
    const [a, b] = mon.querySelectorAll('.cb');
    const lh = Math.max(4, Math.min(14, size * k * 1.15)), w = Math.min(W * .8, size * k * 14);
    Object.assign(a.style, { left: cx + 'px', top: cy + 'px', width: w + 'px', height: lh + 'px' });
    Object.assign(b.style, { left: cx + 'px', top: cy + lh * 1.25 + 'px', width: w * .75 + 'px', height: lh * .7 + 'px' });
    mon.querySelector('.tag').style.opacity = cy < 24 ? 0 : '';
    $('#capWhere').textContent = capWhere(c);
    $('#capAuto').textContent = c.auto ? '게임 자막만 · 지금은 글자 크기에 맞춰요' : '게임 자막만';
  }
  $('#capEdit').addEventListener('click', () => send('captionEdit', true));
  $('#capHome').addEventListener('click', () => send('captionHome', true));

  // ---------- mode cards ----------
  const MODES = [
    ['A', '감상형', () => `자리 비움 ${S.idleMinutes || 5}분이면 자동`, ['바탕화면 가사']],
    ['B', '작업형', () => '평소 · 기본', ['위젯', '작업표시줄 가사']],
    ['C', '게임형', () => '게임 전체화면이면 자동', ['게임 화면 아래 자막', '클릭은 게임으로']],
    ['D', '숨김', () => ['modeD', 'hideAll'].map(id => hotkeys.find(h => h.id === id && !h.failed)?.keys).filter(Boolean).join(' · ') || '단축키 없음', ['섬은 설정에 따라 표시']],
  ];
  let modesKey, screensKey;
  const renderModes = () => {
    const key = JSON.stringify([mode, S.idleMinutes, MODES[3][2]()]);
    if (key === modesKey) return;
    modesKey = key;
    $('#mcards').innerHTML = MODES.map(([k, n, d, tags]) => `<button class="mc${k === mode ? ' on' : ''}" data-mode="${k}">
      <span class="t"><span class="lt">${k}</span><b>${n}</b><span class="ck">${flow.icon('check', 16, 2.4)}</span></span>
      <span class="d">${flow.esc(d())}</span><span class="tags">${tags.map(t => `<span>${t}</span>`).join('')}</span></button>`).join('');
  };
  $('#mcards').addEventListener('click', e => { const b = e.target.closest('.mc'); if (b) { mode = b.dataset.mode; renderModes(); send('mode', mode); } });
  P.on('modes', m => { mode = m.mode; renderModes(); });

  // monitors
  const renderScreens = () => {
    const key = JSON.stringify([data.monitors, data.work, data.game, S.modeMonitors, S.widgetMonitor, S.stripMonitor, S.workMonitor, S.gameMonitor, S.islandMonitor, S.islandOn]);
    if (key === screensKey) return;
    screensKey = key;
    const mons = [...(data.monitors || [])].sort((a, b) => a.x - b.x);
    const stacked = mons.some((m, i) => i && m.x < mons[i - 1].x + mons[i - 1].w);
    const pos = i => mons.length === 1 ? '' : stacked || mons.length > 3 ? (i + 1) + '번 · '
      : i === 0 ? '왼쪽 · ' : i === mons.length - 1 ? '오른쪽 · ' : '가운데 · ';
    const mm = S.modeMonitors || {};
    const onA = mm.A || data.work, onB = mm.B || data.work, onC = mm.C || data.game;
    $('#screens').innerHTML = mons.map((m, i) => {
      const ratio = m.h / m.w, w = 230, h = Math.round(Math.max(90, Math.min(160, w * ratio)));
      const tags = [m.device === onA && 'A 바탕화면 가사', m.device === onC && mons.length > 1 && 'C 게임 자막'].filter(Boolean);
      return `<div class="scr"><div class="box" style="height:${h}px">${tags.length ? `<span class="g">${tags.join(' · ')}</span>` : ''}${m.device === (S.widgetMonitor || onB) ? '<div class="w">B 위젯</div>' : ''}${m.device === (S.stripMonitor || onB) ? '<div class="tb">작업표시줄 가사</div>' : ''}${m.device === onC && mons.length > 1 ? '<div class="cap"></div>' : ''}</div><span>${pos(i)}${flow.esc(m.name)}${m.primary ? ' · 주 모니터' : ''}</span></div>`;
    }).join('') || '<div class="note">모니터 정보를 읽는 중…</div>';
    const pick = (box, field, key) => {
      box.innerHTML = `<button class="pill${!S[field] ? ' on' : ''}" data-v="">자동</button>` + mons.map(m => `<button class="pill${S[field] === m.device ? ' on' : ''}" data-v="${flow.esc(m.device)}">${flow.esc(m.name)}</button>`).join('');
      box.onclick = e => { const b = e.target.closest('.pill'); if (b) { box.querySelectorAll('.pill').forEach(x => x.classList.toggle('on', x === b)); send(key, b.dataset.v); } };
    };
    pick($('#workPick'), 'workMonitor', 'workMonitor');
    pick($('#gamePick'), 'gameMonitor', 'gameMonitor');
    // 섬: 위젯 따라가기 · one monitor · 모든 모니터
    $('#islandWhere').hidden = mons.length < 2 || !S.islandOn;
    const isl = S.islandMonitor || '';
    const opts = [['', '위젯 따라가기'], ...mons.map((m, i) => [m.device, pos(i) + m.name]), ['all', '모든 모니터']];
    $('#islandPick').innerHTML = opts.map(([v, n]) => `<button class="pill${isl === v ? ' on' : ''}" data-v="${flow.esc(v)}">${flow.esc(n)}</button>`).join('');
    $('#islandPick').onclick = e => {
      const b = e.target.closest('.pill');
      if (!b) return;
      $('#islandPick').querySelectorAll('.pill').forEach(x => x.classList.toggle('on', x === b));
      S.islandMonitor = b.dataset.v;
      send('islandMonitor', b.dataset.v);
    };
  };
  $$('[data-step]').forEach(b => b.addEventListener('click', () => {
    const v = Math.max(1, Math.min(120, (S.idleMinutes || 5) + +b.dataset.step));
    S.idleMinutes = v;
    $('#idleVal').textContent = v; $('#idleLabel').textContent = v + '분';
    renderModes();
    send('idleMinutes', v);
  }));

  // ---------- lyrics timing for every song ----------
  const showGoff = v => { const x = (v || 0) / 1000; $('#goff').textContent = (x > 0 ? '+' : x < 0 ? '−' : '') + Math.abs(x).toFixed(1) + '초'; };
  $$('[data-goff]').forEach(b => b.addEventListener('click', () => {
    const v = Math.max(-3000, Math.min(3000, (S.lyricsGlobalOffset || 0) + +b.dataset.goff));
    S.lyricsGlobalOffset = v; showGoff(v); send('lyricsGlobalOffset', v);
  }));

  // ---------- styles ----------
  const STYLES = [
    ['cover', '앨범 배경', 'linear-gradient(rgba(16,8,20,.2), rgba(16,8,20,.5)), radial-gradient(circle at 30% 40%, #E2553F, transparent 60%), radial-gradient(circle at 70% 70%, #4A2384, transparent 60%), #1a1020', 'linear-gradient(150deg, rgba(226,85,63,.85), rgba(74,35,132,.9))', 'none'],
    ['glass', '글래스', 'radial-gradient(circle at 30% 20%, #FFB36B, transparent 45%), linear-gradient(135deg, #E2553F, #4A2384)', 'rgba(255,255,255,.18)', 'inset 0 0 0 1px rgba(255,255,255,.4)'],
    ['album', '앨범 색', 'linear-gradient(135deg, #2a1220, #1a1020)', 'linear-gradient(150deg, #E2553F, #A83273 55%, #4A2384)', '0 0 18px rgba(226,85,63,.5)'],
    ['minimal', '미니멀', '#EDEAE4', '#FBFAF8', '0 4px 12px rgba(0,0,0,.12), inset 0 0 0 1px #DEDCD6'],
  ];
  $('#styles').innerHTML = STYLES.map(([k, n, bg, card, sh]) => `<button class="st" data-style="${k}">
    <span class="pv" style="background:${bg}"><span class="card" style="background:${card};box-shadow:${sh};${k === 'minimal' ? 'border-radius:8px' : ''}"><span class="cv"></span><span class="ls">${k === 'minimal' ? '<i style="background:#1C1C1E"></i><i style="background:#1C1C1E"></i><i style="background:#1C1C1E"></i>' : '<i></i><i></i><i></i>'}</span></span></span>
    <span class="nm">${n}<span class="ck">${flow.icon('check', 15, 2.4)}</span></span></button>`).join('');
  $('#styles').addEventListener('click', e => {
    const b = e.target.closest('.st');
    if (!b) return;
    $$('.st').forEach(x => x.classList.toggle('on', x === b));
    S.widgetStyle = b.dataset.style;
    send('widgetStyle', b.dataset.style);
  });

  // ---------- lyric sources (drag to reorder) ----------
  let sources = [];
  const renderSources = () => {
    $('#sources').innerHTML = sources.map((s, i) => `<div class="src${s.available ? '' : ' na'}" data-i="${i}">
      <span class="hd" aria-label="끌어서 순서 바꾸기">${flow.icon('drag', 14, 2.6)}</span>
      <span class="tx"><b>${flow.esc(s.name)}</b><span>${flow.esc(s.desc)}</span></span>
      <i class="tog${s.on && s.available ? ' on' : ''}${s.available ? '' : ' disabled'}" data-src="${s.id}"></i></div>`).join('');
    $$('.tog[data-src]').forEach((t, i) => {
      nameControl(t, 'switch', sources[i].name || sources[i].id);
      t.setAttribute('aria-disabled', String(!sources[i].available));
      toggleState(t, t.classList.contains('on'));
    });
  };
  $('#sources').addEventListener('click', e => {
    const t = e.target.closest('.tog[data-src]');
    if (!t || t.classList.contains('disabled')) return;
    const s = sources.find(x => x.id === t.dataset.src);
    s.on = !s.on;
    toggleState(t, s.on);
    send('lyricsSource', s.on, { source: s.id });
  });
  $('#sources').addEventListener('mousedown', e => {
    const h = e.target.closest('.hd');
    if (!h || e.button !== 0) return;
    e.preventDefault();
    const row = h.closest('.src'), rows = [...$('#sources').children];
    const from = +row.dataset.i, y0 = e.clientY;
    const heights = rows.map(r => r.getBoundingClientRect().height + 8);
    let to = from;
    row.classList.add('dragging');
    const mm = ev => {
      const dy = ev.clientY - y0;
      row.style.transform = `translateY(${dy}px)`;
      // where the dragged row would land
      let acc = 0; to = from;
      if (dy > 0) for (let i = from + 1; i < rows.length && dy > acc + heights[i] / 2; i++) { acc += heights[i]; to = i; }
      else for (let i = from - 1; i >= 0 && -dy > acc + heights[i] / 2; i--) { acc += heights[i]; to = i; }
      rows.forEach((r, i) => {
        if (r === row) return;
        const shift = from < to && i > from && i <= to ? -heights[from] : from > to && i < from && i >= to ? heights[from] : 0;
        r.style.transform = shift ? `translateY(${shift}px)` : '';
      });
    };
    const mu = ev => {
      window.removeEventListener('blur', mu);
      window.removeEventListener('mousemove', mm, true);
      window.removeEventListener('mouseup', mu, true);
      if (ev.type === 'mouseup' && to !== from) {
        const [moved] = sources.splice(from, 1);
        sources.splice(to, 0, moved);
        send('lyricsOrder', sources.map(s => s.id));
      }
      renderSources();
    };
    window.addEventListener('mousemove', mm, true);
    window.addEventListener('mouseup', mu, true);
    window.addEventListener('blur', mu);
  });

  // ---------- shortcuts ----------
  let hotkeys = [], recording = null;
  const KEYNAME = { ArrowLeft: 'Left', ArrowRight: 'Right', ArrowUp: 'Up', ArrowDown: 'Down', ' ': 'Space', Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown' };
  const CAP = { Left: '←', Right: '→', Up: '↑', Down: '↓' };
  const caps = text => text ? text.split('+').map(k => `<kbd>${flow.esc(CAP[k] || k)}</kbd>`).join('') : '<span class="none">없음</span>';
  const renderKeys = () => {
    const inApp = [['음악 검색', 'Ctrl+K', '메인 메뉴'], ['재생 · 일시정지', 'Space'], ['5초 뒤로 · 앞으로', 'Left+Right'], ['이전 곡 · 다음 곡', 'Ctrl+Left+Right'], ['볼륨', 'Up+Down'], ['음소거', 'M'], ['좋아요', 'L'], ['가사 0.1초 늦게 · 빠르게', '[+]', '플레이어']];
    const fixed = inApp.map(([n, k, where]) => `<div class="krow"><span>${n}<em>${where || '메인 메뉴 · 가사 창'} 안에서</em></span><span class="keybtn fixed">${caps(k)}</span></div>`).join('');
    $('#keys').innerHTML = hotkeys.map(h => `<div class="krow"><span>${flow.esc(h.label)}${/Shift\+.*Numpad/i.test(h.keys) ? '<span class="fail">Shift 없이 다시 지정해 주세요</span>' : h.failed ? '<span class="fail">다른 앱이 쓰는 중</span>' : ''}</span>
      <button class="keybtn${recording === h.id ? ' rec' : ''}" data-hk="${h.id}">${recording === h.id ? '<span class="wait">새 키를 누르세요…</span>' : caps(h.keys)}</button></div>`).join('');
    $('#keysFixed').innerHTML = fixed;
    setTimeout(regions, 0);
  };
  const stopRecording = () => { if (!recording) return; recording = null; flow.send('capture', { on: false }); renderKeys(); };
  window.addEventListener('blur', stopRecording);
  flow.on('cancelCapture', stopRecording);
  document.addEventListener('pointerdown', e => { if (!e.target.closest('[data-hk]')) stopRecording(); }, true);
  $('#keys').addEventListener('click', e => {
    const b = e.target.closest('[data-hk]');
    if (!b) return;
    if (recording === b.dataset.hk) { stopRecording(); return; }
    recording = b.dataset.hk;
    flow.send('capture', { on: true });
    renderKeys();
  });
  document.addEventListener('keydown', e => {
    if (!recording) {
      if (e.key === 'Escape' && document.activeElement?.tagName !== 'INPUT') flow.send('close');
      return;
    }
    e.preventDefault();
    e.stopImmediatePropagation(); // the last captured key must not also control playback
    if (e.repeat || e.isComposing || e.keyCode === 229) return;
    if (e.key === 'Escape') { stopRecording(); return; }
    // Windows may release Shift synthetically and send a navigation key.
    // Check the physical keypad first, including Decimal remapped to Delete.
    const numpad = /^Numpad[0-9]$/.test(e.code);
    if ((numpad && (e.shiftKey || !e.getModifierState('NumLock') || !/^[0-9]$/.test(e.key))) ||
        (e.code === 'NumpadDecimal' && e.key === 'Delete')) {
      toast('숫자 키패드는 Num Lock을 켜고 Shift 없이 눌러 주세요.');
      return;
    }
    if (e.key === 'Backspace' || e.key === 'Delete') { const id = recording; stopRecording(); setKey(id, ''); return; }
    if (['Control', 'Alt', 'Shift', 'Meta', 'OS', 'AltGraph'].includes(e.key)) return;
    let key = KEYNAME[e.key] || null;
    if (!key && /^Key[A-Z]$/.test(e.code)) key = e.code.slice(3);
    if (!key && /^Digit[0-9]$/.test(e.code)) key = e.code.slice(5);
    if (numpad) key = e.code;
    if (!key && /^F([1-9]|1[0-9]|2[0-4])$/.test(e.key)) key = e.key;
    if (!key) { toast('이 키는 쓸 수 없어요 · 글자, 숫자, F1~F24, 방향키, Space 중에서 골라 주세요'); return; }
    const mods = [e.ctrlKey && 'Ctrl', e.altKey && 'Alt', e.shiftKey && 'Shift', e.metaKey && 'Win'].filter(Boolean);
    if (!mods.length && !/^F\d+$/.test(key)) { toast('Ctrl · Alt · Shift · Win 중 하나와 같이 눌러 주세요'); return; }
    const text = [...mods, key].join('+');
    const id = recording;
    const clash = hotkeys.find(h => h.id !== id && h.keys === text);
    stopRecording();
    if (clash) {
      const target = hotkeys.find(h => h.id === id);
      if (!target) return;
      flow.confirm('단축키를 옮길까요?', text + ' 단축키를 ‘' + clash.label + '’에서 해제하고 ‘' + target.label + '’에 지정해요.', '옮기기').then(ok => {
        if (ok && hotkeys.includes(clash) && clash.keys === text) {
          clash.keys = '';
          setKey(id, text, clash.id);
        }
        $(`[data-hk="${id}"]`)?.focus({ preventScroll: true });
      });
    } else setKey(id, text);
  }, true);
  const setKey = (id, text, replace) => {
    const h = hotkeys.find(x => x.id === id);
    if (h) { h.keys = text; h.failed = false; }
    renderKeys();
    send('hotkey', text, { action: id, replace });
  };

  // ---------- connection ----------
  const issues = { Starting: '시작 지연', Authorizing: '승인 대기', Stopped: '음악 앱 꺼짐',
    Unresponsive: '응답 없음', ApiError: 'API 오류', ApiDisabled: 'API 서버 꺼짐',
    AccessDenied: '연결 거부', NotInstalled: '설치 확인 필요' };
  let status;
  const guide = $('#pearGuide');
  const repair = flow.pear.controls($('#pearAction'), () => {
    const info = flow.pear.info(status.state);
    guide.textContent = status.state === 'AccessDenied' ? info.steps.join(' ')
      : status.state === 'ApiDisabled' ? info.note + ' ' + info.steps[1]
      : status.state === 'NotInstalled' ? info.steps.join(' ') : '';
    guide.hidden = !guide.textContent;
    requestAnimationFrame(regions);
  }, null, () => flow.confirm('Pear의 API 서버를 켤까요?', '이 PC에서만 연결할 수 있게 설정하고 Pear를 다시 시작해요. 듣고 있는 음악이 멈출 수 있어요.', '켜고 다시 시작'));
  function issueText(m) {
    if (!m.at || !issues[m.issue]) return '없음';
    const d = new Date(m.at);
    const day = d.toDateString() === new Date().toDateString() ? '오늘' : (d.getMonth()+1) + '월 ' + d.getDate() + '일';
    const seconds = m.seconds || 0;
    const duration = seconds < 60 ? seconds + '초' : Math.floor(seconds / 60) + '분 ' + seconds % 60 + '초';
    return day + ' ' + d.toTimeString().slice(0, 5) + ' · ' + issues[m.issue] + ' · ' + (m.ongoing ? '진행 중' : duration);
  }
  flow.on('pearStatus', m => {
    const state = m.state || (m.ok ? 'Connected' : 'Checking');
    const info = flow.pear.info(state);
    const changed = state !== status?.state || m.busy !== status?.busy;
    status = { ...m, state };
    const field = (id, text, tone) => {
      const node = $(id);
      node.textContent = text;
      node.previousElementSibling.dataset.tone = tone;
    };
    field('#pearApp', (m.running ? 'Pear 실행 중' : m.installed ? 'Pear 꺼짐' : 'Pear 설치 확인 필요') +
      (m.version ? ' · v' + m.version : ''), m.running ? 'good' : 'bad');
    paintPear();
    const reply = m.enabling ? '적용 중…' : m.busy ? '연결 중…' : m.ok ? (m.ms == null ? '연결됨' : '응답 ' + m.ms + 'ms') :
      issues[state] || '확인 중…';
    field('#pearApi', reply + ' · 127.0.0.1', m.busy ? 'wait' : info.tone);
    field('#pearMode', m.mixer ? 'Windows 믹서' : 'Pear', m.mixer || m.ok ? 'good' : 'warn');
    $('#pearIssue').textContent = issueText(m);
    // The one-line summary; the details open by themselves when something needs doing.
    const fine = m.ok && m.running && !m.busy;
    $('#pearSum').textContent = m.busy ? '연결 중…' : fine ? `연결됨${m.version ? ' · Pear ' + m.version : ''}` : issues[state] || (m.running ? '연결 확인 중…' : 'Pear가 꺼져 있어요');
    $('#pearSum').previousElementSibling.dataset.tone = m.busy ? 'wait' : fine ? 'good' : info.tone;
    if (changed && !fine && !m.busy && state !== 'Checking') $('#pearMore').open = true;
    const reconnect = $('[data-act=pearReconnect]');
    reconnect.disabled = !!m.busy;
    reconnect.textContent = m.busy ? '연결 중…' : '다시 연결';
    if (changed) {
      $('#pearAction').hidden = !['ApiDisabled', 'NotInstalled', 'Stopped'].includes(state);
      repair(state, !!m.busy);
    }
  });
  P.on('visible', m => { if (!m.value && status) repair(status.state, !!status.busy); });
  const port = $('#port');
  const plug = { pearDiscord: 'Discord에 듣는 곡 표시', pearCrossfade: '크로스페이드' };
  const switches = $$('[data-key=pearDiscord], [data-key=pearCrossfade]');
  let preview, applying;
  function paintPear() {
    const pending = preview?.sent ? preview.key : applying;
    const busy = !!(pending || status?.busy);
    for (const t of switches) {
      const key = t.dataset.key;
      toggleState(t, preview?.key === key ? preview.value : !!S[key]);
      t.setAttribute('aria-disabled', String(busy));
    }
    port.readOnly = busy;
    if (preview?.key === 'pearPort') port.value = preview.value;
    else if (document.activeElement !== port || busy) port.value = S.pearPort ?? 26538;
    for (const el of $$('.applying')) el.hidden = el.dataset.for !== pending;
  }
  async function propose(key, value) {
    if (preview || applying || status?.busy) { paintPear(); return; }
    const old = S[key] ?? (key === 'pearPort' ? 26538 : false);
    preview = { key, value, old };
    paintPear();
    const ok = key === 'pearPort'
      ? await flow.confirm('새 포트로 연결할까요?', 'Flow에서 127.0.0.1:' + value + ' 주소로 다시 연결해요. Pear에서 승인을 요청할 수 있어요.', '다시 연결')
      : await flow.confirm('Pear를 다시 시작할까요?', '‘' + plug[key] + '’ 설정을 바꾸려면 Pear를 잠깐 껐다 켜야 해요. 듣고 있는 음악이 멈출 수 있어요.', '다시 시작');
    if (!ok || status?.busy || applying) {
      preview = null;
      if (key === 'pearPort') port.value = S.pearPort ?? old;
      paintPear();
      return;
    }
    preview.sent = true;
    paintPear();
    send(key, value);
  }
  flow.on('pearApplied', m => {
    if (preview?.key !== m.key || !preview.sent) return;
    S[m.key] = m.ok ? preview.value : preview.old;
    preview = applying = null;
    paintPear();
    toast(m.text);
  });
  const savePort = () => {
    const v = +port.value;
    if (!Number.isInteger(v) || v < 1 || v > 65535) { port.classList.add('bad'); return; }
    port.classList.remove('bad');
    if (v !== (S.pearPort ?? 26538)) propose('pearPort', v);
  };
  port.addEventListener('keydown', e => {
    if (e.isComposing || !['Enter', 'Escape'].includes(e.key)) return;
    // The same Enter must not activate the newly focused confirmation.
    e.preventDefault();
    if (e.key === 'Escape') port.value = S.pearPort ?? 26538;
    port.blur();
  });
  port.addEventListener('blur', savePort);
  port.addEventListener('input', () => { port.value = port.value.replace(/\D/g, '').slice(0, 5); port.classList.remove('bad'); });

  // ---------- help ----------

  // ---------- buttons ----------
  const SET_ACTIONS = ['resetLayout', 'saveLayoutB', 'clearCache', 'hotkeysDefault', 'pearReconnect', 'zipLogs', 'checkUpdate', 'updateNow', 'openLogs'];
  const confirmations = {
    resetLayout: ['기본 배치로 되돌릴까요?', '위젯과 작업표시줄 가사의 위치와 크기를 초기화해요.', '초기화'],
    clearCache: ['저장된 가사를 비울까요?', '다음에 들을 때 가사를 다시 찾아요. 직접 고른 가사와 맞춰 둔 싱크는 유지돼요.', '비우기'],
    hotkeysDefault: ['단축키를 초기화할까요?', '직접 지정한 단축키를 모두 기본값으로 되돌려요.', '초기화'],
    updateNow: ['지금 업데이트할까요?', 'Flow가 잠깐 꺼졌다가 새 버전으로 다시 켜져요. 듣던 음악은 계속 나와요.', '업데이트'],
  };
  document.addEventListener('click', async e => {
    const nav = e.target.closest('[data-go]');
    if (nav) { go(nav.dataset.go); flow.send('settingsPage', { value: page }); return; }
    const a = e.target.closest('[data-act]');
    if (a) {
      const act = a.dataset.act;
      if (SET_ACTIONS.includes(act)) {
        if (confirmations[act] && !await flow.confirm(...confirmations[act])) return;
        send(act, true);
        if (act === 'resetLayout') toast('위젯과 작업표시줄 가사를 기본 자리로 옮겼어요');
        if (act === 'hotkeysDefault') toast('단축키를 기본값으로 되돌렸어요');
      }
      else if (act === 'tour') flow.send('openTour');
      else if (act === 'diagnose') flow.pear.send('diagnose');
      else if (act === 'pearShow') flow.send('pearShow');
      else if (act === 'fix') flow.send('openFix');
      return;
    }
    const u = e.target.closest('[data-url]');
    if (u) flow.send('openUrl', { url: u.dataset.url });
  });
  $('#close').addEventListener('click', () => { stopRecording(); flow.send('close'); });

  // ---------- data from Flow ----------
  let dataReady = false;
  flow.on('settings', m => {
    data = m;
    S = m.s || {};
    mode = S.mode || mode;
    applying = m.applying;
    $$('.tog[data-key]').forEach(t => { if (!plug[t.dataset.key]) toggleState(t, !!S[fieldOf(t)]); });
    paintPear();
    $$('.pills[data-key]').forEach(box => {
      const v = String(S[PILL_FIELD[box.dataset.key]] ?? '');
      box.querySelectorAll('.pill').forEach(p => p.classList.toggle('on', p.dataset.v.toLowerCase() === v.toLowerCase()));
    });
    $$('.slider').forEach(el => { if (draggingSlider !== el.dataset.key) setSlider(el, sliderValue(el.dataset.key)); });
    paintCaption();
    $$('[data-needs]').forEach(r => r.classList.toggle('off', !S[r.dataset.needs]));
    $$('.st').forEach(x => x.classList.toggle('on', x.dataset.style === String(S.widgetStyle).toLowerCase()));
    showGoff(S.lyricsGlobalOffset);
    $('#idleVal').textContent = S.idleMinutes ?? 5;
    $('#idleLabel').textContent = (S.idleMinutes ?? 5) + '분';
    // Slider echoes must not replace the focused key button or the row being dragged.
    if (!dataReady || JSON.stringify(m.hotkeys || []) !== JSON.stringify(hotkeys)) {
      hotkeys = (m.hotkeys || []).map(h => ({ ...h }));
      renderKeys();
    }
    renderModes();
    renderScreens();
    if (!document.querySelector('.src.dragging') && (!dataReady || JSON.stringify(m.sources || []) !== JSON.stringify(sources))) {
      sources = (m.sources || []).map(s => ({ ...s }));
      renderSources();
    }
    dataReady = true;
    $('#cached').textContent = (m.cached ?? 0).toLocaleString('ko-KR');
    $('#ver').textContent = `버전 ${m.version || '0.1.0'}`;
    regions();
  });

  // ---------- YouTube Music account ----------
  flow.on('account', m => {
    const signed = m.state === 'signed-in';
    const name = m.name || '';
    $('#accName').textContent = signed ? (name || '로그인됨') : m.state === 'signed-out' ? '로그인하지 않았어요' : m.state === 'unsupported' ? 'Pear에서 확인해 주세요' : '확인 중…';
    $('#accSub').textContent = m.connecting ? '음악 앱 연결을 기다리는 중…' : m.waiting ? '로그인 창에서 계속해 주세요…'
      : signed ? (m.handle ? `${m.handle} · 연결됨` : '연결됨')
      : m.state === 'signed-out' ? '로그인하면 내 음악, 좋아요, 맞춤 추천을 쓸 수 있어요'
      : m.state === 'unsupported' ? '이 Pear 버전은 로그인 상태를 알려주지 않아요' : '음악 앱(Pear)이 연결되면 바로 확인해요';
    const av = $('#accAv');
    av.textContent = signed && !m.photo ? (name.trim()[0] || '♪') : signed ? '' : '';
    av.style.backgroundImage = signed && m.photo ? `url("${m.photo.replace(/["\\]/g, '')}")` : '';
    av.classList.toggle('empty', !signed);
    $('#accBtns').hidden = !signed;
    const login = $('#accLogin');
    login.hidden = signed || m.state === 'unknown';
    login.textContent = m.waiting ? '창 다시 열기' : m.state === 'unsupported' ? 'Pear 창 열기' : '로그인';
    login.dataset.acc = m.state === 'unsupported' ? 'pear' : 'login';
  });
  document.addEventListener('click', async e => {
    const b = e.target.closest('[data-acc]');
    if (!b) return;
    const act = b.dataset.acc;
    if (act === 'login') flow.send('accountLogin');
    else if (act === 'switch') flow.send('accountLogin', { choose: true });
    else if (act === 'pear') flow.send('pearShow');
    else if (act === 'logout' && await flow.confirm('YouTube Music에서 로그아웃할까요?', '이 PC의 음악 앱(Pear)에서 로그아웃돼요. 내 음악과 좋아요는 다시 로그인하면 돌아와요.', '로그아웃')) flow.send('accountLogout');
  });

  // ---------- update ----------
  flow.on('update', m => {
    const text = {
      dev: '개발용 빌드예요 · "Flow 실행.cmd"로 업데이트해요',
      checking: '새 버전을 확인하는 중…',
      latest: '최신 버전이에요',
      downloading: `새 버전 ${m.latest} 받는 중 · ${m.progress ?? 0}%`,
      ready: `새 버전 ${m.latest} 준비됨 · 다음에 켤 때 적용돼요`,
      failed: '업데이트를 확인하지 못했어요 · 인터넷 연결을 확인해 주세요',
      downloadFailed: `새 버전 ${m.latest || ''}을 받지 못했어요 · 나중에 다시 받아요`,
      installFailed: `새 버전 ${m.latest || ''} 설치가 끝나지 않았어요 · "지금 확인"으로 다시 받아 주세요`,
    }[m.state] || '';
    const upd = $('#upd');
    lastUpdate = { m, text };
    paintUpd();
    upd.classList.toggle('ready', m.state === 'ready');
    const btn = $('#updBtn');
    const ready = m.state === 'ready';
    btn.dataset.act = ready ? 'updateNow' : 'checkUpdate';
    btn.textContent = ready ? '지금 업데이트' : '지금 확인';
    btn.classList.toggle('primary', ready);
    btn.disabled = m.state === 'checking' || m.state === 'downloading';
  });

  // "3분 전 확인" counts on while the window stays open.
  let lastUpdate = null;
  function paintUpd() {
    if (!lastUpdate) return;
    const { m, text } = lastUpdate;
    const min = m.checkedAt ? Math.max(0, Math.floor((Date.now() - m.checkedAt) / 60000)) : null;
    const ago = min == null ? '' : min < 2 ? '방금 확인' : min < 60 ? `${min}분 전 확인` : `${Math.floor(min / 60)}시간 전 확인`;
    $('#upd').textContent = [`버전 ${m.current || ''}`.trim(), text, ['latest', 'idle'].includes(m.state) && ago ? ago : ''].filter(Boolean).join(' · ');
  }
  setInterval(paintUpd, 30000);

  flow.on('pearUpdate', m => {
    const now = m.installed ? `${m.installed}` : '';
    const text = {
      none: '설치되어 있지 않아요',
      checking: `${now} · 새 버전을 확인하는 중…`,
      latest: `${now} · 최신 버전이에요`,
      downloading: `${now} · 새 버전 ${m.latest} 받는 중 · ${m.progress ?? 0}%`,
      waiting: `${now} · 새 버전 ${m.latest} 준비됨 · 음악을 쉬는 동안 바꿔요`,
      installing: `새 버전 ${m.latest}으로 바꾸는 중…`,
      failed: `${now} · 업데이트하지 못했어요 · 나중에 다시 해요`,
      installFailed: `${now} · 새 버전 ${m.latest || ''} 설치가 끝나지 않았어요 · "지금 확인"으로 다시 받아 주세요`,
    }[m.state] || (now || '버전 확인 중…');
    $('#pearUpd').textContent = text;
  });

  // ---------- toast ----------
  let toastTimer = 0;
  const toast = text => { const t = $('#toast'); t.textContent = text; t.classList.add('on'); clearTimeout(toastTimer); toastTimer = setTimeout(() => t.classList.remove('on'), 2600); };
  flow.on('toast', m => toast(m.text));

  // ---------- window ----------
  P.followAppearance();
  P.enableKeys(() => !recording); // not while a new shortcut is being recorded
  // the time-based theme should switch right away when picked here, not only after Flow answers
  document.querySelector('.pills[data-key=appearance]').addEventListener('click', e => {
    const b = e.target.closest('.pill'); if (b) P.theme = { ...P.theme, appearance: b.dataset.v }, flow.emit({ type: 'theme', ...P.theme });
  });
  const anim = cls => { win.classList.remove('showing', 'hiding'); void win.offsetWidth; win.classList.add('ready', cls); };
  win.addEventListener('animationend', e => { if (e.target === win) { win.classList.remove('showing'); regions(); } });
  P.on('visible', m => { if (!m.value) stopRecording(); anim(m.value ? 'showing' : 'hiding'); if (m.value) setTimeout(regions, 60); });
  function regions() {
    const side = $('#side').getBoundingClientRect(), main = $('#main').getBoundingClientRect();
    const drag = [[side.left, side.top, side.width, Math.min(56, $('#nav').getBoundingClientRect().top - side.top)]];
    // After scrolling, settings controls move through the old title drag area.
    const active = $('.page.on');
    if (active && !active.scrollTop && !active.getAnimations().some(a => a.transitionProperty === 'transform')) {
      // On narrow screens the first controls can begin inside the usual 64 px title area.
      const heading = active.querySelector(':scope > h1, :scope > .h1row');
      const height = heading ? Math.min(64, heading.getBoundingClientRect().bottom - main.top) : 64;
      drag.push([main.left, main.top, main.width, height]);
    }
    P.regions(drag, $$('button, input, .tog, .slider, .pills, .src .hd'));
  }
  window.addEventListener('resize', regions);
  $$('.page').forEach(el => {
    el.addEventListener('transitionend', e => {
      if (e.target === el && e.propertyName === 'transform' && el.classList.contains('on')) regions();
    });
    let atTop = true;
    el.addEventListener('scroll', () => {
      const top = el.scrollTop === 0;
      if (atTop === top) return;
      atTop = top;
      if (el.classList.contains('on')) regions();
    });
  });

  go('general');

  FlowOutput.mount(document.getElementById('outSel'), { note: document.getElementById('outNote') });

  if (flow.demo) {
    document.body.style.background = '#121722';
    window.__sent = [];
    flow.demoCommand = (type, d) => { window.__sent.push({ type, ...d }); if (type === 'mode') flow.emit({ type: 'modes', mode: d.mode }); };
    flow.emit({ type: 'settings', s: { startWithWindows: true, pearHidden: true, hideWhenPaused: true, songToast: true, toastPosition: 'topRight', mediaFlyout: true, upNext: true, stageReactive: true, islandOn: false, widgetOn: true, stripOn: true, pearDiscord: false, pearCrossfade: false, checkUpdates: true, mode: 'B', autoMode: true, autoGame: true, gameCompanion: 'off', autoIdle: true, idleMinutes: 5, workMonitor: '', gameMonitor: '', widgetSize: 'normal', widgetStyle: 'cover', blurPercent: 60, opacityPercent: 15, cornerRadius: 26, mood: 'album', coverSlot: 'cover', lyricsAlign: 'auto', lyricsTextSize: 'normal', showTranslation: true, showRomanization: false, lyricsHideCredits: true, lyricsCache: true, pearPort: 26538, pearWithFlow: true, pearOnly: true, hints: true },
      monitors: [{ device: '\\\\.\\DISPLAY2', name: 'Q27G4KD', primary: false, w: 2560, h: 1440, x: 0 }, { device: '\\\\.\\DISPLAY1', name: 'TFG27Q32PM', primary: true, w: 2560, h: 1440, x: 2560 }],
      work: '\\\\.\\DISPLAY2', game: '\\\\.\\DISPLAY1',
      sources: [['YouTubeMusic', 'YouTube Music', '지금 듣는 곡의 공식 가사 · 원어 그대로'], ['LrcLib', 'LRCLIB', '공개 가사 모음 · 대부분의 팝'], ['QQ', 'QQ뮤직', '중국 · 한국 가요 노래방 싱크'], ['Netease', '넷이즈', '아시아 곡 · 번역 포함'], ['Kugou', '쿠거우', '중국 곡'], ['Amll', 'AMLL TTML DB', '글자 단위 정밀 싱크'], ['Local', '내 PC의 가사 파일', '음악 폴더의 .lrc · .ttml']].map(([id, name, desc]) => ({ id, name, desc, on: true, available: true })),
      hotkeys: [['modeA', '모드 A 감상형', 'Ctrl+Alt+1'], ['modeB', '모드 B 작업형', 'Ctrl+Alt+2'], ['modeC', '모드 C 게임형', 'Ctrl+Alt+3'], ['modeD', '모드 D 숨김', 'Ctrl+Alt+4'], ['hideAll', '가사 창 모두 숨기기 · 보이기', 'Ctrl+Alt+H'], ['toggle', '재생 · 일시정지', 'Ctrl+Alt+Space'], ['next', '다음 곡', 'Ctrl+Alt+Right'], ['prev', '이전 곡', 'Ctrl+Alt+Left']].map(([id, label, keys]) => ({ id, label, keys, failed: false })),
      cached: 1284, version: '0.1.0', pearInstalled: true });
    flow.emit({ type: 'pearStatus', state: 'Connected', mixer: true, ok: true, ms: 12, running: true, installed: true });
    flow.emit({ type: 'modes', mode: 'B', auto: true });
    go(new URLSearchParams(location.search).get('page') || 'general');
    flow.emit({ type: 'visible', value: true });
  }
})();
