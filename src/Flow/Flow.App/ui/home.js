// Flow main menu. Song, lyrics and playback controls come from player.js. Flow also sends: intro, visible, feed,
// results, modes, theme, toast, next. The page sends search, play, mode, auto, widgetStyle/Size, open… and close.
(() => {
  const $ = s => document.querySelector(s);
  const $$ = s => [...document.querySelectorAll(s)];
  const P = flow.player;
  const win = $('#win');
  // Fit both columns and the fixed footer together. Zoom only the card so
  // pointer positions, drag regions and the page-level tooltip stay in viewport pixels.
  function fitHome() {
    const zoom = Math.min(1, innerWidth / 1260, innerHeight / 868);
    if (zoom > 0) win.style.zoom = zoom < 1 ? String(zoom) : '';
  }
  fitHome();
  window.addEventListener('resize', fitHome);
  const ART = 'radial-gradient(circle at 50% 62%, #FFD27A 0 17%, transparent 18%), repeating-linear-gradient(180deg, transparent 0 9px, rgba(59,30,110,.35) 9px 11px) 0 70% / 100% 30% no-repeat, linear-gradient(180deg, #FF7A59 0%, #C23B6F 55%, #3B1E6E 100%)';
  const state = { mode: 'B', auto: true, look: { size: 'normal', style: 'cover' } };

  // ---- static pieces ----
  $$('[data-icon]').forEach(e => e.innerHTML = flow.icon(e.dataset.icon, e.closest('.ctrl') ? 22 : (e.closest('.iconbtn') ? 17 : 16), 2));
  P.bind(document);
  P.enableKeys();
  P.followAppearance();
  const greet = () => {
    const h = new Date().getHours();
    $('#greet').textContent = h < 5 ? '좋은 새벽이에요' : h < 11 ? '좋은 아침이에요' : h < 17 ? '좋은 오후예요' : h < 21 ? '좋은 저녁이에요' : '좋은 밤이에요';
  };
  greet();
  flow.mood($('#hbg'));
  P.watchInView($('#hero'));

  const MODES = [
    ['A', '감상형', '바탕화면에 크게'],
    ['B', '작업형', '위젯 + 작업표시줄'],
    ['C', '게임형', '게임 위에 자막처럼'],
    ['D', '숨김', '전부 숨기기'],
  ];
  const sketch = k => {
    const bar = '<div style="position:absolute;left:0;right:0;bottom:0;height:9px;background:rgba(0,0,0,.45)"></div>';
    if (k === 'A') return `<div style="position:absolute;inset:0;background:${ART};opacity:.6;filter:blur(6px)"></div><div style="position:absolute;left:14px;top:28px;display:flex;flex-direction:column;gap:5px"><div style="width:70px;height:6px;border-radius:3px;background:rgba(255,255,255,.4)"></div><div style="width:110px;height:10px;border-radius:5px;background:#fff"></div><div style="width:80px;height:6px;border-radius:3px;background:rgba(255,255,255,.4)"></div></div>${bar}`;
    if (k === 'B') return `<div style="position:absolute;left:10px;top:10px;width:96px;height:58px;border-radius:5px;background:rgba(255,255,255,.1)"></div><div style="position:absolute;right:8px;bottom:15px;width:54px;height:30px;border-radius:7px;background:${ART};box-shadow:0 3px 8px rgba(0,0,0,.4)"></div><div style="position:absolute;left:0;right:0;bottom:0;height:9px;background:rgba(0,0,0,.45)"><div style="position:absolute;left:30px;top:3px;width:46px;height:3px;border-radius:2px;background:#FFD27A"></div></div>`;
    if (k === 'C') return `<div style="position:absolute;inset:0;background:linear-gradient(160deg,#3A5A2A,#14240F)"></div><div style="position:absolute;left:22px;top:26px;width:26px;height:26px;border-radius:4px;background:rgba(255,255,255,.16);transform:rotate(45deg)"></div><div style="position:absolute;right:8px;top:8px;padding:2px 6px;border-radius:4px;background:rgba(0,0,0,.5);font-size:8px;font-weight:700;color:#9FE89C">게임 중</div><div style="position:absolute;left:0;right:0;bottom:12px;display:flex;flex-direction:column;align-items:center;gap:4px"><div style="width:62%;height:7px;border-radius:4px;background:#fff;box-shadow:0 0 6px rgba(0,0,0,.6)"></div><div style="width:40%;height:4px;border-radius:2px;background:rgba(255,255,255,.5)"></div></div>`;
    return `<div style="position:absolute;left:10px;top:10px;width:124px;height:62px;border-radius:5px;background:rgba(255,255,255,.1)"></div><div style="position:absolute;right:12px;top:12px;width:26px;height:26px;border-radius:13px;border:2px solid rgba(255,255,255,.55);display:flex;align-items:center;justify-content:center"><div style="width:14px;height:2px;background:rgba(255,255,255,.7);transform:rotate(-45deg)"></div></div>${bar}`;
  };
  $('#mgrid').innerHTML = MODES.map(([k, name, desc]) => `
    <button class="mcard" data-mode="${k}">
      <div class="mscr"><span class="key"></span>${sketch(k)}</div>
      <div class="mrow"><span class="mletter">${k}</span><span class="mname"><b>${name}</b><span>${desc}</span></span><span class="mnow">지금</span></div>
    </button>`).join('');

  // ---- modes ----
  P.on('modes', m => {
    state.mode = m.mode; state.auto = !!m.auto;
    $$('.mcard').forEach(c => {
      c.classList.toggle('on', c.dataset.mode === m.mode);
      c.querySelector('.key').textContent = P.modeKey(c.dataset.mode).replaceAll('+', ' ');
    });
    $('#auto').classList.toggle('on', state.auto);
    // One line under the four cards: what the current mode shows, its key, and what 자동 does.
    const now = MODES.find(([k]) => k === m.mode);
    const key = P.modeKey(m.mode);
    $('#modeHint').textContent = [now ? `${now[0]} ${now[1]} · ${now[2]}` : '', key, state.auto ? '자동: 게임하면 C, 쉬면 A' : '자동 꺼짐'].filter(Boolean).join(' · ');
  });

  // ---- motion ----
  const playAnim = P.entrance(win, regions);
  flow.on('intro', () => playAnim('intro'));
  P.on('visible', m => {
    if (m.value) {
      greet();
      if (m.animate) playAnim('showing');
      else requestAnimationFrame(() => requestAnimationFrame(() => { if (!win.classList.contains('intro')) win.classList.add('ready'); }));
      setTimeout(() => { lyrics.relayout(); P.sync(); regions(); }, 50);
    } else { closeResults(); if (m.animate) playAnim('hiding'); }
  });
  // ---- song ----
  P.on('song', (m, changed, prev) => {
    $('#hcover').style.backgroundImage = m.art ? `url("${m.art.replace(/"/g, '%22')}")` : '';
    $('#htitle').textContent = m.title || '재생 중인 곡 없음';
    $('#hsub').textContent = m.title ? [m.artist, m.album].filter(Boolean).join(' · ') : 'Pear에서 노래를 틀어 보세요';
    const st = $('#pearStatus');
    st.classList.toggle('ok', !!m.isPear);
    st.querySelector('span').textContent = m.isPear ? 'Pear 연결됨' : (m.title ? '다른 앱 재생 중' : 'Pear 대기 중');
    if (changed) $('#upnext').hidden = true;
  });
  P.on('next', m => {
    const box = $('#upnext');
    if (!m.title) { box.hidden = true; return; }
    box.hidden = false;
    box.querySelector('b').textContent = m.artist ? `${m.title} · ${m.artist}` : m.title;
    box.querySelector('.ucover').style.backgroundImage = m.image ? `url("${m.image.replace(/"/g, '%22')}")` : '';
  });

  // ---- lyrics (same engine as the widget) ----
  // Two lines: the line being sung, then the one coming next (reading ahead, like a karaoke screen).
  // A long line goes on to a second row (between words) instead of being cut off.
  const lyrics = P.addEngine(new flow.Lyrics($('#hlyr'), { size: 25, before: 0, after: 1, dim: .62, above: [], below: [.55], align: 'top', gap: 6, minFit: .86, extra: false, wrap: true, seek: true }));
  $('#hlyr').classList.add('lyr-hit');
  $('#hlyr').addEventListener('mouseup', e => { if (e.button === 2) flow.send('openFix', P.fixSelection(e.target)); });

  // ---- 바로 듣기 cards ----
  const paintCache = {};
  const playIcon = () => flow.iconFilled('play', 14, '재생');
  flow.on('feed', async m => {
    try { await document.fonts.load("900 40px 'Noto Sans KR'"); } catch { }
    const cards = m.cards || [];
    $('#cards').innerHTML = cards.map((c, i) => {
      const playable = c.videoId || c.playlistId;
      let artHtml;
      if (c.art === 'continue') {
        const img = c.image ? `url('${c.image.replace(/'/g, '%27')}')` : ART;
        artHtml = `<div class="qart cont"><div class="blur" style="background:${flow.esc(img)} center / cover"></div><div class="sq" style="background:${flow.esc(img)} center / cover"></div><span class="lab">이어서 듣기</span>${playable ? `<span class="pbtn">${playIcon()}</span>` : ''}</div>`;
      } else {
        const kind = String(c.art || 'mix').startsWith('mood-') ? c.art.slice(5) : (c.art || 'mix');
        const key = kind + '|' + (c.playlistId || '');
        const url = paintCache[key] ||= flow.art(kind, { seed: c.playlistId || '' });
        artHtml = `<div class="qart" style="background-image:url('${url}')">${playable ? `<span class="pbtn">${playIcon()}</span>` : ''}</div>`;
      }
      return `<div class="qcard${i === 0 ? ' first' : ''}" data-video="${flow.esc(c.videoId || '')}" data-list="${flow.esc(c.playlistId || '')}" data-browse="${flow.esc(c.browseId || '')}" aria-label="${flow.esc(c.title)}">${artHtml}<div class="qtext"><b>${flow.esc(c.title)}</b><span>${flow.esc(c.sub)}</span></div></div>`;
    }).join('');
    regions();
  });

  // ---- search ----
  const q = $('#q'), results = $('#results');
  let sel = -1, items = [];
  let resultTop = 0;
  const navHistory = P.navigation({}, () => ({
    top: $('.left').scrollTop, rows: $$('.shelf .row').map(el => el.scrollLeft),
    list: $('#slist').scrollTop, results: results.scrollTop,
  }), ({ sheet, query }, pos) => {
    q.value = '';
    hideResults();
    if (!sheet) hideList();
    else if (list?.route !== sheet) showList(sheet, pos.list);
    flow.stopShelves();
    $('.left').scrollTop = pos.top;
    $$('.shelf .row').forEach((el, i) => el.scrollLeft = pos.rows[i] || 0);
    if (query) { resultTop = pos.results; search.restore(query); }
  });
  const closeResults = () => {
    if (!navHistory.current.query || !navHistory.back()) hideResults();
  };
  const hideResults = () => {
    search.cancel();
    resultTop = 0;
    items = []; sel = -1;
    if (!results.hidden) { results.hidden = true; regions(); }
  };
  const search = P.searchBox(q, query => {
    if (!query) { closeResults(); return; }
    navHistory.record({ sheet: navHistory.current.sheet, query }, !!navHistory.current.query);
    hideResults();
  }, () => {
    results.classList.remove('returning');
    results.hidden = false;
    results.innerHTML = '<div class="empty">찾는 중…</div>';
    regions();
  }, m => {
    items = m.items || [];
    sel = -1;
    results.hidden = false;
    results.innerHTML = items.length
      ? items.map((it, i) => `<div class="row" data-i="${i}"><div class="thumb" style="background-image:url('${flow.esc(it.image || '')}')"></div><div class="t"><b>${flow.esc(it.title)}</b><span>${flow.esc(it.sub)}${it.duration ? ' · ' + flow.esc(it.duration) : ''}</span></div>${it.kind ? `<span class="kind">${flow.esc(it.kind)}</span>` : ''}</div>`).join('')
      : `<div class="empty">${m.error ? 'Pear에 연결하지 못했어요. Pear가 켜져 있는지 확인해 주세요.' : '찾는 결과가 없어요'}</div>`;
    results.scrollTop = resultTop;
    regions();
  });
  const playItem = it => {
    if (!it) return;
    flow.send('play', { videoId: it.videoId || null, playlistId: it.playlistId || null });
    q.value = ''; q.blur(); closeResults();
  };
  results.addEventListener('click', e => { const r = e.target.closest('.row'); if (r) playItem(items[+r.dataset.i]); });
  q.addEventListener('keydown', e => {
    if (e.key === 'Escape') { e.stopPropagation(); q.value = ''; q.blur(); closeResults(); return; }
    if (!items.length || results.hidden) return;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      sel = (sel + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
      $$('.results .row').forEach((r, i) => r.classList.toggle('sel', i === sel));
      $$('.results .row')[sel]?.scrollIntoView({ block: 'nearest' });
    }
    if (e.key === 'Enter') playItem(items[Math.max(0, sel)]);
  });
  // ---- 폰으로 조작 ----
  // The bubble shows a fresh pairing QR each time it opens (Flow keeps a code for 10 minutes).
  const ph = { state: null, open: false, renew: 0 };
  const phonePop = $('#phonepop');
  function togglePhone(force) {
    const open = force ?? phonePop.hidden;
    if (open === !phonePop.hidden && !phonePop.classList.contains('out')) return;
    $('#phoneBtn').setAttribute('aria-expanded', String(open));
    clearInterval(ph.renew);
    if (open) {
      hideUpdate();
      const btn = $('#phoneBtn').getBoundingClientRect(), wr = win.getBoundingClientRect();
      const zoom = parseFloat(win.style.zoom) || 1;
      phonePop.style.setProperty('--arrow', Math.round((wr.right - (btn.left + btn.width / 2)) / zoom - 22) + 'px');
      phonePop.classList.remove('out');
      phonePop.hidden = false;
      flow.send('remoteOpen');
      ph.renew = setInterval(() => flow.send('remoteNewCode'), 9 * 60 * 1000);
    } else {
      flow.send('remoteClose');
      if (matchMedia('(prefers-reduced-motion: reduce)').matches) phonePop.hidden = true;
      else {
        phonePop.classList.add('out');
        phonePop.addEventListener('animationend', () => { if (phonePop.classList.contains('out')) { phonePop.hidden = true; phonePop.classList.remove('out'); } }, { once: true });
      }
    }
    regions();
  }
  let qrFor = null;
  flow.on('remote', m => {
    ph.state = m;
    const connected = (m.devices || []).some(d => d.connected);
    $('#phoneBtn .pdot').hidden = !(m.on && connected);
    $('#phOn').setAttribute('aria-checked', String(!!m.on));
    $('#phOff').hidden = !!m.on;
    $('#phOnBox').hidden = !m.on;
    $('#phErr').hidden = !m.error;
    $('#phErr').textContent = m.error || '';
    $('#phUrl').textContent = m.url ? m.url.replace(/^http:\/\//, '').replace(/\/$/, '') : '';
    const code = (m.pair || '').split('#p=')[1];
    $('#phCode').textContent = code ? `코드 ${code.slice(0, 5)}-${code.slice(5)}` : '';
    const qr = $('#phQr');
    if (m.pair && m.pair !== qrFor && typeof qrcode === 'function') {
      const code = qrcode(0, 'M');
      code.addData(m.pair);
      code.make();
      qr.innerHTML = code.createSvgTag({ cellSize: 4, margin: 0, scalable: true });
      qr.classList.remove('wait');
      qrFor = m.pair;
    } else if (!m.pair) { qr.innerHTML = ''; qr.classList.add('wait'); qrFor = null; }
    $('#phList').innerHTML = (m.devices || []).map(d => `<div class="ph"><i class="${d.connected ? 'on' : ''}"></i>${flow.esc(d.name)}<em>· ${d.connected ? '지금 연결됨' : flow.esc(d.seen)}</em><button data-forget="${flow.esc(d.id)}" aria-label="${flow.esc(d.name)} 등록 지우기">지우기</button></div>`).join('');
  });
  $('#phOn').addEventListener('click', () => flow.send('remoteOn', { value: !(ph.state?.on) }));
  $('#phList').addEventListener('click', e => { const b = e.target.closest('[data-forget]'); if (b) flow.send('remoteForget', { id: b.dataset.forget }); });
  document.addEventListener('mousedown', e => {
    if (!phonePop.hidden && !e.target.closest('#phonepop, #phoneBtn')) togglePhone(false);
  });
  document.addEventListener('keydown', e => { if (e.key === 'Escape' && !phonePop.hidden) { e.stopImmediatePropagation(); togglePhone(false); } }, true);

  // ---- 이어서 재생 · 내 음악 (the card beside the modes) ----
  // The same requests as the music panel; Flow sends a new queue whenever the song or the queue changes.
  let qtab = 'queue', queue = { items: [] }, qmix = [], qlib = null, qrecent = [];
  const cssUrl = u => flow.esc(String(u || '').replace(/'/g, '%27').replace(/\(/g, '%28').replace(/\)/g, '%29'));
  const qrow = (it, attrs) => `<div class="qr${it.current ? ' now' : ''}" ${attrs}><i class="th" style="background-image:url('${cssUrl(it.image)}')"></i><div><b>${flow.esc(it.title)}</b><small>${flow.esc(it.current ? '지금 재생 중 · ' + (it.sub || '') : it.sub || '')}</small></div><em>${flow.esc(it.duration || '')}</em><span class="pl" aria-hidden="true">${flow.iconFilled ? flow.iconFilled('play', 11) : flow.icon('play', 11, 2.4)}</span></div>`;
  function drawQueue() {
    const items = queue.items || [];
    const cur = Math.max(0, items.findIndex(i => i.current));
    const shown = items.slice(cur, cur + 6);
    $('#qqueue').innerHTML = shown.length ? shown.map(it => qrow(it, `data-q="${it.index}"`)).join('') +
        (qmix.length && shown.length < 6 ? '<h4>이어서 나올 추천</h4>' + qmix.slice(0, 6 - shown.length).map((it, i) => qrow(it, `data-m="${i}"`)).join('') : '')
      : `<div class="msg">${queue.error ? 'Pear에 연결되면 대기열이 보여요' : '대기열이 비어 있어요'}</div>`;
    if (qtab === 'queue') $('#qmore').textContent = items.length > shown.length ? `음악 창에서 전체 보기 (${items.length}곡)` : '음악 창에서 전체 보기';
  }
  flow.on('queue', m => { queue = m; qmix = []; drawQueue(); $('#qlive').classList.toggle('off', !!m.error); });
  flow.on('automix', m => { if (m.request !== queue.request) return; qmix = m.items || []; drawQueue(); });
  function drawMine() {
    if (!qlib) { $('#qmine').innerHTML = '<div class="msg">불러오는 중…</div>'; return; }
    const lists = [{ title: '좋아요 표시한 곡', sub: '내 보관함', browseId: 'VLLM', playlistId: 'LM', liked: true }, ...(qlib.playlists || []), ...(qlib.albums || [])];
    $('#qmine').innerHTML = lists.slice(0, 5).map((it, i) => it.liked
      ? qrow(it, `data-l="${i}"`).replace(/<i class="th"[^>]*><\/i>/, `<i class="th liked">${flow.icon('heart', 18, 2.4)}</i>`)
      : qrow(it, `data-l="${i}"`)).join('') +
      (qrecent.length ? '<h4>최근 들은 곡</h4>' + qrecent.slice(0, 3).map((it, i) => qrow(it, `data-r="${i}"`)).join('') : '');
    qlib.lists = lists;
  }
  flow.on('library', m => { qlib = m; drawMine(); });
  flow.on('recent', m => { qrecent = m.items || []; if (qlib) drawMine(); });
  $('#queuecard').addEventListener('click', e => {
    const t = e.target.closest('[data-qt]');
    if (t) {
      qtab = t.dataset.qt;
      $$('.qtabs [data-qt]').forEach(b => { b.classList.toggle('on', b === t); b.setAttribute('aria-selected', String(b === t)); });
      $('#qqueue').hidden = qtab !== 'queue';
      $('#qmine').hidden = qtab !== 'mine';
      if (qtab === 'mine') { drawMine(); flow.send('library'); } else flow.send('queue');
      $('#qmore').textContent = qtab === 'mine' ? '음악 창에서 내 음악 보기' : '음악 창에서 전체 보기';
      return;
    }
    if (e.target.closest('#qmore')) { flow.send('openPanel'); return; }
    const q = e.target.closest('[data-q]');
    if (q) { if (!q.classList.contains('now')) flow.send('queuePlay', { index: +q.dataset.q }); return; }
    const mx = e.target.closest('[data-m]');
    if (mx) { flow.send('play', { videoId: qmix[+mx.dataset.m].videoId }); return; }
    const l = e.target.closest('[data-l]');
    if (l) { const it = qlib.lists[+l.dataset.l]; openList(it.browseId, it.title, it.playlistId); return; }
    const r = e.target.closest('[data-r]');
    if (r) flow.send('play', { videoId: qrecent[+r.dataset.r].videoId });
  });
  P.on('visible', m => { if (m.value) flow.send(qtab === 'mine' ? 'library' : 'queue'); else if (!phonePop.hidden) togglePhone(false); });

  // ---- 업데이트 알림 ----
  // A downloaded update: a bubble under the gear when the menu opens (unless "다음에 켤 때" was chosen for that
  // version), and a dot on the gear; with the dot, the gear opens the bubble again.
  const upd = { ready: false, latest: null, dismissed: false, closedThisTime: false };
  const gear = document.querySelector('[data-cmd="settings"]');
  $('#updX').innerHTML = flow.icon('close', 12, 2, '닫기');
  function showUpdate() {
    if (!phonePop.hidden) togglePhone(false);
    const pop = $('#updpop');
    $('#updTitle').textContent = `새 버전 ${upd.latest}이 준비됐어요`;
    pop.classList.remove('out');
    pop.hidden = false;
    $('#updGo').disabled = false;
    $('#updGo').textContent = '지금 업데이트';
  }
  function hideUpdate() {
    const pop = $('#updpop');
    if (pop.hidden || pop.classList.contains('out')) return;
    const done = () => { if (pop.classList.contains('out')) { pop.hidden = true; pop.classList.remove('out'); } };
    pop.classList.add('out');
    // With Windows animations off there is no animation (and no animationend): close at once.
    if (matchMedia('(prefers-reduced-motion: reduce)').matches || !pop.getAnimations().length) { done(); return; }
    pop.addEventListener('animationend', done, { once: true });
    setTimeout(done, 300);
  }
  flow.on('update', m => {
    const was = upd.ready && upd.latest;
    upd.ready = m.state === 'ready' && !!m.latest;
    upd.latest = m.latest;
    upd.dismissed = !!m.dismissed;
    gear.classList.toggle('hasupd', upd.ready);
    gear.setAttribute('aria-label', upd.ready ? `설정 · 새 버전 ${m.latest} 준비됨` : '설정');
    $('#updNotes').innerHTML = (m.notes || []).map(n => `<li>${flow.esc(n)}</li>`).join('');
    // an answer from Flow: "지금 업데이트" can be pressed again (e.g. it had to wait for the music app)
    $('#updGo').disabled = false;
    $('#updGo').textContent = '지금 업데이트';
    if (!upd.ready) { $('#updpop').hidden = true; return; }
    if (was !== upd.latest) upd.closedThisTime = false;
    if (!upd.dismissed && !upd.closedThisTime && P.visible) showUpdate();
  });
  P.on('visible', m => {
    if (!m.value) { upd.closedThisTime = false; $('#updpop').hidden = true; }
    else if (upd.ready && !upd.dismissed && !upd.closedThisTime) setTimeout(() => { if (P.visible && upd.ready) showUpdate(); }, 450); // after the window has arrived
  });
  $('#updX').addEventListener('click', () => { upd.closedThisTime = true; hideUpdate(); });
  $('#updLater').addEventListener('click', () => { upd.closedThisTime = true; hideUpdate(); flow.send('updateLater', { version: upd.latest }); });
  $('#updGo').addEventListener('click', () => {
    $('#updGo').disabled = true;
    $('#updGo').textContent = '바꾸는 중…';
    flow.send('updateNow');
  });
  document.addEventListener('pointerdown', e => {
    if (!$('#updpop').hidden && !e.target.closest('#updpop, [data-cmd="settings"]')) { upd.closedThisTime = true; hideUpdate(); }
  });

  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && !$('#updpop').hidden) { e.preventDefault(); upd.closedThisTime = true; hideUpdate(); return; }
    if (e.ctrlKey && (e.key === 'k' || e.key === 'K')) { e.preventDefault(); q.focus(); q.select(); }
    else if (e.key === 'Escape' && document.activeElement !== q) { if (navHistory.current.query) closeResults(); else if (list) closeList(); else flow.send('close'); }
  });

  // ---- YouTube Music rows (빠른 선곡, 다시 듣기 …) ----
  let shelfItems = [];
  flow.bindRefresh($('#refreshFeed'), 12);
  const big = url => url ? url.replace(/=w\d+-h\d+/, '=w320-h320').replace(/=s\d+/, '=s320') : '';
  $('#shelves').innerHTML = `<div class="shelf"><div class="row">${'<div class="skel"></div>'.repeat(5)}</div></div>`;
  flow.on('shelves', m => {
    shelfItems = [];
    const colors = ['#5EC8FF', '#FFB36B', '#7EE0A1', '#FF8DC7', '#B48CFF', '#FFD27A'];
    const html = (m.shelves || []).map((sh, k) => `<div class="shelf"><div class="shead"><h2><i class="dot" style="--c:${colors[k % colors.length]}"></i>${flow.esc(sh.title)}</h2></div><div class="row">${
      sh.items.map(it => {
        const i = shelfItems.push(it) - 1;
        const canPlay = it.videoId || it.playlistId;
        return `<div class="it ${it.kind}" data-i="${i}" aria-label="${flow.esc(it.title)}"><div class="im" style="background-image:url('${flow.esc(big(it.image)).replace(/'/g, '%27')}')">${canPlay ? `<span class="pb">${flow.iconFilled('play', 13)}</span>` : ''}</div><b>${flow.esc(it.title)}</b><span>${flow.esc(it.sub)}</span></div>`;
      }).join('')}</div></div>`).join('');
    $('#shelves').innerHTML = html || `<div class="shelf"><p class="empty">${m.error ? 'Pear에 연결되면 YouTube Music 홈의 추천이 여기 떠요.' : '보여 줄 추천이 아직 없어요.'}</p></div>`;
    flow.bindShelves($('#shelves'));
  });
  const clickItem = (it, playButton) => {
    if (!it) return;
    // songs play; playlists/albums/artists open their song list (▶ plays them right away)
    if (it.kind === 'song' || (playButton && (it.videoId || it.playlistId)) || !it.browseId) {
      if (!it.videoId && !it.playlistId) return;
      flow.send('play', { videoId: it.videoId || null, playlistId: it.kind === 'song' ? null : it.playlistId || null });
    } else openList(it.browseId, it.title, it.playlistId);
  };

  // ---- song list sheet ----
  let list = null, closeTimer;
  $('#playallIc').innerHTML = flow.iconFilled('play', 13);
  const openList = (browseId, title, playlistId) => {
    const sheet = { browseId, title, playlistId };
    navHistory.record({ sheet });
    showList(sheet);
  };
  const showList = (route, top = 0) => {
    const { browseId, title, playlistId } = route;
    list = { route, browseId, playlistId, items: [], top };
    $('#playall').hidden = !playlistId;
    const sh = $('#sheet');
    clearTimeout(closeTimer);
    sh.hidden = false; sh.classList.remove('out');
    $('#stitle').textContent = title || '';
    $('#ssub').textContent = '';
    $('#skind').textContent = browseId === 'VLLM' ? '내 보관함' : '재생목록';
    $('#simg').style.backgroundImage = '';
    $('#slist').innerHTML = '<div class="msg">곡을 불러오는 중…</div>';
    list.requestId = crypto.randomUUID();
    flow.send('openList', { browseId, title, playlistId: playlistId || null, requestId: list.requestId });
    regions();
  };
  const closeList = () => {
    if (list && !navHistory.back()) hideList();
  };
  const hideList = () => {
    const sh = $('#sheet');
    if (!list) return;
    sh.classList.add('out');
    clearTimeout(closeTimer);
    closeTimer = setTimeout(() => { sh.hidden = true; sh.classList.remove('out'); regions(); }, 200);
    list = null;
  };
  flow.on('list', m => {
    if (!list || m.browseId !== list.browseId) return;
    if (!P.listPage($('#slist'), list, m, (it, i) => `<div class="srow${P.song && it.title === P.song.title ? ' now' : ''}" data-i="${i}"><span class="n">${i + 1}</span><div class="th" style="background-image:url('${flow.esc(it.image || '').replace(/'/g, '%27')}')"></div><div class="t"><b>${flow.esc(it.title)}</b><span>${flow.esc(it.sub)}</span></div><span class="d">${flow.esc(it.duration || '')}</span></div>`, `<div class="msg">${m.error ? 'Pear에서 목록을 받지 못했어요. Pear가 켜져 있고 로그인돼 있는지 확인해 주세요.' : '곡이 없어요.'}</div>`)) return;
    if (!m.continuation) { list.sub = m.sub; $('#slist').scrollTop = list.top; }
    if (!m.continuation) list.playlistId = m.playlistId || list.playlistId;
    $('#playall').hidden = !list.playlistId;
    if (!m.continuation && m.title) $('#stitle').textContent = m.title;
    $('#ssub').textContent = [list.sub, list.items.length ? `${list.items.length}곡${list.next && !list.seen.has(list.next) ? " 이상" : ""}` : ''].filter(Boolean).join(' · ');
    if (m.image) $('#simg').style.backgroundImage = `url('${m.image.replace(/'/g, '%27')}')`;
    else if (list.items[0]?.image) $('#simg').style.backgroundImage = `url('${big(list.items[0].image).replace(/'/g, '%27')}')`;
  });
  const playFromList = i => {
    if (!list || (i < 0 && !list.playlistId)) return;
    const it = i >= 0 ? list.items[i] : list.items[0];
    if (!it && !list.playlistId) return;
    flow.send('play', { videoId: it?.videoId || null, playlistId: list.playlistId || null });
  };
  document.addEventListener('mousedown', e => { if (e.button === 0 && !e.target.closest('.searchwrap, #brand')) closeResults(); });

  // ---- toast ----
  let toastTimer = 0;
  const toast = text => { const t = $('#toast'); t.textContent = text; t.classList.add('on'); clearTimeout(toastTimer); toastTimer = setTimeout(() => t.classList.remove('on'), 2400); };
  flow.on('toast', m => toast(m.text));

  $('#brand').addEventListener('click', () => {
    results.classList.add('returning');
    navHistory.record({});
    q.value = ''; q.blur(); hideResults();
    hideList();
    flow.stopShelves();
    P.scrollStart($$('.left, .shelf .row'));
  });

  // ---- clicks ----
  const TILE_ACTION = {
    fix: () => flow.send('openFix'),
    mood: () => flow.send('openSettings', { page: 'screen' }),
    keys: () => flow.send('openSettings', { page: 'keys' }),
    tour: () => flow.send('openTour'),
    settings: () => flow.send('openSettings', { page: 'general' }),
  };
  document.addEventListener('click', e => {
    const b = e.target.closest('button[data-cmd]');
    if (b) {
      const cmd = b.dataset.cmd;
      if (cmd === 'settings') { if (upd.ready && $('#updpop').hidden) showUpdate(); else flow.send('openSettings', { page: 'general' }); }
      else if (cmd === 'lyricsWindow') flow.send('openLyricsWindow');
      else if (cmd === 'phone') togglePhone();
      else flow.send(cmd); // close, minimize
      return;
    }
    const mode = e.target.closest('.mcard');
    if (mode) { flow.send('mode', { mode: mode.dataset.mode }); return; }
    if (e.target.closest('#auto')) { flow.send('auto', { value: !state.auto }); return; }
    const tile = e.target.closest('.tile');
    if (tile) { TILE_ACTION[tile.dataset.tile]?.(); return; }
    const card = e.target.closest('.qcard');
    if (card) {
      // ▶ plays it all; the card itself opens the song list (if it has one)
      if (card.dataset.browse && !e.target.closest('.pbtn')) { openList(card.dataset.browse, card.ariaLabel, card.dataset.list); return; }
      if (card.dataset.video || card.dataset.list) {
        flow.send('play', { videoId: card.dataset.video || null, playlistId: card.dataset.list || null });
      }
      return;
    }
    const it = e.target.closest('.it');
    if (it) { clickItem(shelfItems[+it.dataset.i], !!e.target.closest('.pb')); return; }
    const sr = e.target.closest('.srow');
    if (sr) { playFromList(+sr.dataset.i); return; }
    if (e.target.closest('#playall')) { playFromList(-1); return; }
    if (e.target.closest('#sclose')) closeList();
  });
  $('#hcover').addEventListener('dblclick', () => flow.send('toggle'));

  // ---- grab area: the header, except the search box and buttons ----
  function regions() {
    if (win.classList.contains('intro') || win.classList.contains('showing')) return; // wait for animationend
    P.regions([$('#top')], $$('.top button, .top .search, #results, #phonepop:not([hidden]), #updpop:not([hidden])'));
  }
  const headerSize = new ResizeObserver(regions);
  headerSize.observe(win);
  headerSize.observe($('#pearStatus')); // moves the search field when the player changes
  // A proportional resize can change zoom without changing the layout box.
  window.addEventListener('resize', regions);


  // ---- demo (opened outside Flow, for checking the design) ----
  if (flow.demo) {
    const qs = new URLSearchParams(location.search);
    document.body.style.background = '#1d2433';
    const art = (() => { const c = document.createElement('canvas'); c.width = c.height = 300; const g = c.getContext('2d'); const lg = g.createLinearGradient(0, 0, 0, 300); lg.addColorStop(0, '#FF7A59'); lg.addColorStop(.55, '#C23B6F'); lg.addColorStop(1, '#3B1E6E'); g.fillStyle = lg; g.fillRect(0, 0, 300, 300); g.fillStyle = '#FFD27A'; g.beginPath(); g.arc(150, 185, 48, 0, 7); g.fill(); g.fillStyle = 'rgba(59,30,110,.35)'; for (let y = 210; y < 300; y += 12) g.fillRect(0, y, 300, 2); return c.toDataURL(); })();
    const cover2 = (() => { const c = document.createElement('canvas'); c.width = c.height = 300; const g = c.getContext('2d'); const lg = g.createLinearGradient(0, 0, 300, 300); lg.addColorStop(0, '#0E2A47'); lg.addColorStop(1, '#2D6A8F'); g.fillStyle = lg; g.fillRect(0, 0, 300, 300); g.strokeStyle = 'rgba(255,255,255,.85)'; g.lineWidth = 3; g.beginPath(); g.arc(150, 140, 60, 0, 7); g.stroke(); g.font = '900 28px sans-serif'; g.fillStyle = '#fff'; g.fillText('ATLAS', 105, 255); return c.toDataURL(); })();
    window.__sent = [];
    flow.demoCommand = (type, data) => {
      window.__sent.push({ type, ...data });
      const s = P.song;
      if (type === 'search') setTimeout(() => flow.emit({ type: 'results', requestId: data.requestId, query: data.q, items: [
        { title: data.q + ' (Live)', sub: 'Paper Moons', image: cover2, videoId: 'a', kind: '노래', duration: '3:41' },
        { title: data.q, sub: 'Lumen · Afterglow', image: art, videoId: 'b', kind: '노래', duration: '3:21' },
        { title: data.q + ' 모음', sub: 'Flow', image: art, playlistId: 'c', kind: '재생목록' }] }), 300);
      if (type === 'mode') flow.emit({ type: 'modes', mode: data.mode, auto: false });
      if (type === 'auto') flow.emit({ type: 'modes', mode: state.mode, auto: data.value });
      if (type === 'toggle') flow.emit({ type: 'song', ...s, position: P.position(), at: Date.now(), playing: !s.playing });
      if (type === 'seek') flow.emit({ type: 'song', ...s, position: data.ms, at: Date.now() });
      if (type === 'volume' && !data.live) flow.emit({ type: 'volume', value: data.value });
      if (type === 'like') flow.emit({ type: 'liked', value: !P.liked });
      if (type === 'widgetStyle') flow.emit({ type: 'theme', ...P.theme, style: data.value });
      if (type === 'widgetSize') flow.emit({ type: 'theme', ...P.theme, size: data.value });
      if (type === 'refreshFeed') flow.demoRefresh();
      if (type === 'queue') flow.emit({ type: 'queue', playback: 1, request: 1, items: [['Golden Hour Static', 'Paper Moons', '3:21'], ['Neon Tide', 'Lumen', '3:04'], ['Supernova', 'aespa', '2:58'], ['밤양갱', 'BIBI', '2:26'], ['Hype Boy', 'NewJeans', '2:59'], ['Ditto', 'Lumen', '3:05'], ['Revolution', 'Paper Moons', '3:40']].map(([title, sub, duration], i) => ({ title, sub, duration, index: i, current: i === 0, videoId: 'v' + i })) });
      if (type === 'library') { flow.emit({ type: 'library', playlists: [{ title: '드라이브 플레이리스트', sub: '재생목록 · 32곡', browseId: 'VLPL1', playlistId: 'PL1' }, { title: '집중 모드', sub: '재생목록', browseId: 'VLPL2', playlistId: 'PL2' }], albums: [{ title: 'Afterglow', sub: '앨범 · Paper Moons', browseId: 'MPRE1' }] }); flow.emit({ type: 'recent', items: [{ title: 'Ditto', sub: 'Lumen', videoId: 'v9' }] }); }
      if (type.startsWith('remote')) {
        const on = type === 'remoteOn' ? data.value : (flow.demoRemoteOn ?? false);
        flow.demoRemoteOn = on;
        flow.emit({ type: 'remote', on, running: on, url: on ? 'http://192.168.0.12:47213/' : null, pair: on ? 'http://192.168.0.12:47213/#p=K7QM2XRH9C' : null,
          devices: on ? [{ id: 'a', name: 'iPhone', connected: true, seen: '방금' }, { id: 'b', name: 'Galaxy S24', connected: false, seen: '어제' }] : [] });
      }
      if (type === 'openList') setTimeout(() => flow.emit({ type: 'list', requestId: data.requestId, browseId: data.browseId, title: data.title, sub: '내 보관함', playlistId: data.playlistId || 'LM',
        items: Array.from({ length: 14 }, (_, i) => ({ title: ['Neon Tide', 'Golden Hour Static', 'Supernova', '밤양갱', 'Revolution'][i % 5] + (i > 4 ? ` ${i}` : ''), sub: ['Lumen', 'Paper Moons', 'aespa', 'BIBI', 'The Score'][i % 5], image: i % 2 ? art : cover2, videoId: 'v' + i, duration: `3:${String(10 + i).padStart(2, '0')}` })) }), 300);
    };
    flow.emit({ type: 'theme', style: 'cover', size: 'normal', mood: qs.get('mood') || 'album', blur: 60, translation: true });
    flow.emit({ type: 'modes', mode: 'B', auto: true });
    flow.emit({ type: 'song', title: 'Golden Hour Static', artist: 'Paper Moons', album: 'Afterglow', art, duration: 201000, position: 85500, at: Date.now(), playing: true, isPear: true, palette: ['#E2553F', '#A83273', '#4A2384'] });
    flow.emit({ type: 'lyrics', status: 'ok', synced: true, lines: ['주황빛 오후가 창문을 넘어와', '멈춘 시계 위로 노래가 흘러', '오늘은 조금 천천히 걸어도 돼', '빛이 다 지기 전에'].map((text, i) => ({ t: 78000 + i * 4200, e: 82000 + i * 4200, text })) });
    flow.emit({ type: 'volume', value: 66 });
    flow.emit({ type: 'liked', value: true });
    flow.emit({ type: 'next', title: 'Neon Tide', artist: 'Lumen', image: cover2 });
    flow.emit({ type: 'feed', cards: [
      { id: 'continue', title: 'Revolution (Stripped)', sub: 'The Score', image: cover2, videoId: 'x', art: 'continue' },
      { id: 'liked', title: '좋아요 표시한 곡', sub: '누르면 곡 목록 · ▶ 전체 재생', playlistId: 'LM', art: 'liked', browseId: 'VLLM' },
      { id: 'mix', title: '슈퍼믹스', sub: 'Pear 추천', playlistId: 'RDTMAK', art: 'mix', browseId: 'VLRDTMAK' },
      { id: 'mood', title: '새벽 감성', sub: '새벽 감성 플레이리스트', playlistId: 'PLx', art: 'mood-새벽' },
    ] });
    const shelfItem = (t, sub, kind, i) => ({ title: t, sub, kind, image: i % 2 ? art : cover2, videoId: kind === 'song' ? 'sv' + i : null, playlistId: kind === 'song' ? null : 'PL' + i, browseId: kind === 'song' ? null : 'VLPL' + i });
    setTimeout(() => flow.emit({ type: 'shelves', shelves: [
      { title: '빠른 선곡', items: ['Neon Tide', 'Supernova', '밤양갱', 'Hype Boy', 'Ditto', 'Love wins all', 'Magnetic', 'How Sweet'].map((t, i) => shelfItem(t, ['Lumen', 'aespa', 'BIBI', 'NewJeans'][i % 4], 'song', i)) },
      { title: '다시 듣기', items: ['나의 믹스 1', 'Afterglow', '2024 히트곡', '드라이브 플레이리스트', '집중 모드'].map((t, i) => shelfItem(t, i % 2 ? '앨범 · Paper Moons' : '재생목록', i % 2 ? 'album' : 'playlist', i + 10)) },
      { title: '자주 듣는 음악', items: ['Golden Hour Static', 'Revolution', 'Paper Moons', 'Neon Tide', 'Supernova', 'Ditto'].map((t, i) => shelfItem(t, 'Paper Moons', i === 2 ? 'artist' : 'song', i + 20)) },
    ] }), 500);
    if (qs.get('light')) flow.emit({ type: 'theme', ...P.theme, appearance: qs.get('light') === '1' ? 'light' : 'dark' });
    if (qs.get('intro') === '0') flow.emit({ type: 'visible', value: true }); else flow.emit({ type: 'intro' });
    flow.send('queue');
  }
})();
