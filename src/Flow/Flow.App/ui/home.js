// Flow main menu. C# sends: intro, visible, song, lyrics, volume, liked, next, feed, results, modes,
// widgetLook, toast. The page sends playback commands, search, play, mode, widgetStyle/Size, close.
(() => {
  const $ = s => document.querySelector(s);
  const $$ = s => [...document.querySelectorAll(s)];
  const win = $('#win');
  const ART = 'radial-gradient(circle at 50% 62%, #FFD27A 0 17%, transparent 18%), repeating-linear-gradient(180deg, transparent 0 9px, rgba(59,30,110,.35) 9px 11px) 0 70% / 100% 30% no-repeat, linear-gradient(180deg, #FF7A59 0%, #C23B6F 55%, #3B1E6E 100%)';

  const state = { song: null, visible: true, volume: null, liked: false, mode: 'B', auto: true, look: { size: 'normal', style: 'cover' } };

  // ---- static pieces ----
  $$('[data-icon]').forEach(e => e.innerHTML = flow.icon(e.dataset.icon, e.closest('.ctrl') ? 22 : (e.closest('.iconbtn') ? 17 : 16), 2));
  const hour = new Date().getHours();
  $('#greet').textContent = hour < 5 ? '좋은 새벽이에요' : hour < 11 ? '좋은 아침이에요' : hour < 17 ? '좋은 오후예요' : hour < 21 ? '좋은 저녁이에요' : '좋은 밤이에요';

  const MODES = [
    ['A', '배경 가사', '바탕화면에 크게', 'Ctrl Alt 1'],
    ['B', '작업형', '위젯 + 작업표시줄', 'Ctrl Alt 2'],
    ['C', '게임형', '게임 옆 모니터에', 'Ctrl Alt 3'],
    ['D', '집중', '전부 숨기기', 'Ctrl Alt 4'],
  ];
  const sketch = k => {
    const bar = '<div style="position:absolute;left:0;right:0;bottom:0;height:9px;background:rgba(0,0,0,.45)"></div>';
    if (k === 'A') return `<div style="position:absolute;inset:0;background:${ART};opacity:.6;filter:blur(6px)"></div><div style="position:absolute;left:14px;top:28px;display:flex;flex-direction:column;gap:5px"><div style="width:70px;height:6px;border-radius:3px;background:rgba(255,255,255,.4)"></div><div style="width:110px;height:10px;border-radius:5px;background:#fff"></div><div style="width:80px;height:6px;border-radius:3px;background:rgba(255,255,255,.4)"></div></div>${bar}`;
    if (k === 'B') return `<div style="position:absolute;left:10px;top:10px;width:96px;height:58px;border-radius:5px;background:rgba(255,255,255,.1)"></div><div style="position:absolute;right:8px;bottom:15px;width:54px;height:30px;border-radius:7px;background:${ART};box-shadow:0 3px 8px rgba(0,0,0,.4)"></div><div style="position:absolute;left:0;right:0;bottom:0;height:9px;background:rgba(0,0,0,.45)"><div style="position:absolute;left:30px;top:3px;width:46px;height:3px;border-radius:2px;background:#FFD27A"></div></div>`;
    if (k === 'C') return `<div style="position:absolute;inset:0;background:linear-gradient(160deg,#3A5A2A,#14240F)"></div><div style="position:absolute;left:18px;bottom:22px;width:30px;height:30px;border-radius:4px;background:rgba(255,255,255,.18);transform:rotate(45deg)"></div><div style="position:absolute;right:8px;top:8px;padding:2px 6px;border-radius:4px;background:rgba(0,0,0,.5);font-size:8px;font-weight:700;color:#9FE89C">게임 중</div><div style="position:absolute;right:8px;bottom:14px;width:40px;height:52px;border-radius:6px;background:${ART};opacity:.9"></div>${bar}`;
    return `<div style="position:absolute;left:10px;top:10px;width:124px;height:62px;border-radius:5px;background:rgba(255,255,255,.1)"></div><div style="position:absolute;right:12px;top:12px;width:26px;height:26px;border-radius:13px;border:2px solid rgba(255,255,255,.55);display:flex;align-items:center;justify-content:center"><div style="width:14px;height:2px;background:rgba(255,255,255,.7);transform:rotate(-45deg)"></div></div>${bar}`;
  };
  $('#mgrid').innerHTML = MODES.map(([k, name, desc, key]) => `
    <button class="mcard" data-mode="${k}">
      <div class="mscr"><span class="key">${key}</span>${sketch(k)}</div>
      <div class="mrow"><span class="mletter">${k}</span><span class="mname"><b>${name}</b><span>${desc}</span></span><span class="mnow">지금</span></div>
    </button>`).join('');

  const STYLES = [['cover', '앨범 배경'], ['album', '앨범 색'], ['minimal', '미니멀'], ['glass', '글래스']];
  const SIZES = [['small', '작게'], ['normal', '보통'], ['large', '크게']];
  $('#sizes').innerHTML = '<span class="pill"></span>' + SIZES.map(([k, n]) => `<button data-size="${k}">${n}</button>`).join('');

  const TILES = [
    ['#E39A1C', 'pen', '가사 고치기', '틀린 싱크·가사', 'fix'],
    ['#C2407A', 'brush', '배경 무드', '앨범 · 시간대', 'mood'],
    ['#2F9E5B', 'key', '단축키', 'Ctrl Alt 1~4', 'keys'],
    ['#9B4DCA', 'compass', '둘러보기', '1분 사용법', 'tour'],
    ['#5B7BD9', 'gear', '설정', '모든 설정', 'settings'],
  ];
  $('#tiles').innerHTML = TILES.map(([c, i, a, b, id]) => `
    <button class="tile" data-tile="${id}" style="--c:${c}"><span class="tchip">${flow.icon(i, 17, 2)}</span>
      <span class="tt"><b>${a}</b><span>${b}</span></span><span class="chev">${flow.icon('chev', 14, 2)}</span></button>`).join('');

  // ---- palette and swatches (follow the song) ----
  const applyPalette = p => {
    const [p0, p1, p2] = p && p.length === 3 ? p : ['#E2553F', '#A83273', '#4A2384'];
    for (const [k, v] of [['--p0', p0], ['--p1', p1], ['--p2', p2]]) document.documentElement.style.setProperty(k, v);
    renderSwatches();
  };
  const renderSwatches = () => {
    const cs = getComputedStyle(document.documentElement);
    const p0 = cs.getPropertyValue('--p0') || '#E2553F', p1 = cs.getPropertyValue('--p1') || '#A83273', p2 = cs.getPropertyValue('--p2') || '#4A2384';
    const art = state.song?.art ? `url('${state.song.art}') center / cover` : ART;
    const bg = { cover: `linear-gradient(rgba(16,8,20,.25), rgba(16,8,20,.45)), ${art}`, album: `linear-gradient(150deg, ${p0}, ${p1} 55%, ${p2})`, minimal: '#F4F2EE', glass: 'linear-gradient(135deg, rgba(255,255,255,.32), rgba(255,255,255,.08))' };
    $('#swatches').innerHTML = STYLES.map(([k, n]) => `<button class="sw${state.look.style === k ? ' on' : ''}" data-style="${k}"><span class="chip" style="background:${bg[k]}"></span>${n}</button>`).join('');
  };
  const renderSizes = () => {
    const btns = $$('#sizes button');
    btns.forEach(b => b.classList.toggle('on', b.dataset.size === state.look.size));
    const on = btns.find(b => b.classList.contains('on'));
    const pill = $('#sizes .pill');
    if (on) { pill.style.left = on.offsetLeft + 'px'; pill.style.width = on.offsetWidth + 'px'; }
  };
  flow.on('widgetLook', m => { state.look = { size: m.size, style: m.style }; renderSwatches(); renderSizes(); });

  // ---- modes ----
  flow.on('modes', m => {
    state.mode = m.mode; state.auto = m.auto;
    $$('.mcard').forEach(c => c.classList.toggle('on', c.dataset.mode === m.mode));
    $('#auto').classList.toggle('on', !!m.auto);
  });

  // ---- motion ----
  const play = cls => { win.classList.remove('intro', 'showing', 'hiding'); void win.offsetWidth; win.classList.add('ready', cls); };
  flow.on('intro', () => requestAnimationFrame(() => requestAnimationFrame(() => play('intro'))));
  flow.on('visible', m => {
    state.visible = m.value;
    if (m.value) { if (m.animate) play('showing'); else win.classList.add('ready'); setTimeout(() => { renderSizes(); lyrics.relayout(); }, 50); }
    else if (m.animate) play('hiding');
    kick();
    regions();
  });

  // ---- song ----
  let flip = 0;
  const setArt = url => {
    const css = url ? `url("${url}")` : '';
    $('#hcover').style.backgroundImage = css;
    const layers = $$('.hbg .art');
    if (!url) { layers.forEach(l => l.classList.remove('on')); return; }
    flip = 1 - flip;
    const img = new Image();
    img.onload = () => { layers[flip].style.backgroundImage = css; layers[flip].classList.add('on'); layers[1 - flip].classList.remove('on'); };
    img.src = url;
  };
  flow.on('song', m => {
    const prev = state.song;
    const changed = !prev || prev.title !== m.title || prev.artist !== m.artist;
    state.song = m;
    if (changed || prev.art !== m.art) setArt(m.art);
    if (changed || String(prev.palette) !== String(m.palette)) applyPalette(m.palette);
    $('#htitle').textContent = m.title || '재생 중인 곡 없음';
    $('#hsub').textContent = m.title ? [m.artist, m.album].filter(Boolean).join(' · ') : 'Pear에서 노래를 틀어 보세요';
    $('.dur').textContent = flow.time(m.duration);
    $('.heart').classList.toggle('off', !m.isPear);
    const st = $('#pearStatus');
    st.classList.toggle('ok', !!m.isPear);
    st.querySelector('span').textContent = m.isPear ? 'Pear 연결됨' : (m.title ? '다른 앱 재생 중' : 'Pear 대기 중');
    const playBtn = $('.ctrl .play');
    playBtn.innerHTML = m.playing ? flow.icon('pause', 22, 2.6) : flow.icon('play', 22, 0).replace('fill="none" stroke="currentColor"', 'fill="currentColor" stroke="none"');
    if (changed) { $('.heart').classList.remove('liked'); if (!m.title) lyrics.set([], false, 'empty'); }
    kick();
  });
  flow.on('liked', m => $('.heart').classList.toggle('liked', !!m.value));
  flow.on('volume', m => { state.volume = m.value; $('.volbar .fill').style.transform = `scaleX(${m.value / 100})`; });
  flow.on('next', m => {
    const box = $('#upnext');
    if (!m.title) { box.hidden = true; return; }
    box.hidden = false;
    box.querySelector('b').textContent = m.artist ? `${m.title} · ${m.artist}` : m.title;
    box.querySelector('.ucover').style.backgroundImage = m.image ? `url("${m.image}")` : '';
  });

  // ---- lyrics (same engine as the widget) ----
  const lyrics = new flow.Lyrics($('#hlyr'), { size: 25, before: 1, after: 0, dim: .56, above: [.55], below: [], gap: 5, minFit: .7 });
  lyrics.set([], false, 'empty');
  flow.on('lyrics', m => { lyrics.set(m.lines || [], !!m.synced, m.loading ? 'loading' : (m.lines?.length ? null : 'none')); kick(); });

  const position = () => {
    const s = state.song;
    if (!s) return 0;
    const p = s.playing ? s.position + (Date.now() - s.at) : s.position;
    return Math.max(0, s.duration > 0 ? Math.min(p, s.duration) : p);
  };
  let prog = null, progDur = 0, lineTimer = 0, clockTimer = 0;
  function sync() {
    clearTimeout(lineTimer);
    const s = state.song, pos = position(), playing = !!s?.playing && state.visible;
    if ((s?.duration || 0) !== progDur) {
      prog?.cancel();
      progDur = s?.duration || 0;
      prog = progDur > 0 ? $('.progress .fill').animate([{ transform: 'scaleX(0)' }, { transform: 'scaleX(1)' }], { duration: progDur, fill: 'both' }) : null;
    }
    if (prog) {
      if (Math.abs((prog.currentTime ?? -1e9) - pos) > 60) prog.currentTime = pos;
      if (playing && pos < progDur) { if (prog.playState !== 'running') prog.play(); } else if (prog.playState === 'running') prog.pause();
    }
    const wait = lyrics.sync(pos, playing);
    if (wait != null && playing) lineTimer = setTimeout(sync, Math.max(10, wait));
    $('.cur').textContent = flow.time(pos);
  }
  const kick = () => {
    sync();
    clearInterval(clockTimer);
    if (state.song?.playing && state.visible) clockTimer = setInterval(() => { $('.cur').textContent = flow.time(position()); }, 250);
  };

  // ---- 바로 듣기 cards ----
  const paintCache = {};
  flow.on('feed', async m => {
    try { await document.fonts.load("900 40px 'Noto Sans KR'"); } catch { }
    $('#cards').innerHTML = m.cards.map((c, i) => {
      const playable = c.videoId || c.playlistId;
      let artHtml;
      if (c.art === 'continue') {
        const img = c.image ? `url('${c.image}')` : ART;
        artHtml = `<div class="qart cont"><div class="blur" style="background:${img} center / cover"></div><div class="sq" style="background:${img} center / cover"></div><span class="lab">이어서 듣기</span>${playable ? `<span class="pbtn">${flow.icon('play', 14, 0).replace('fill="none" stroke="currentColor"', 'fill="currentColor" stroke="none"')}</span>` : ''}</div>`;
      } else {
        const kind = c.art.startsWith('mood-') ? c.art.slice(5) : c.art;
        const key = kind + '|' + (c.playlistId || '');
        const url = paintCache[key] ||= flow.art(kind, { seed: c.playlistId || '' });
        artHtml = `<div class="qart" style="background-image:url('${url}')">${playable ? `<span class="pbtn">${flow.icon('play', 14, 0).replace('fill="none" stroke="currentColor"', 'fill="currentColor" stroke="none"')}</span>` : ''}</div>`;
      }
      return `<div class="qcard${i === 0 ? ' first' : ''}" data-video="${c.videoId || ''}" data-list="${c.playlistId || ''}" title="${(c.title || '').replace(/"/g, '&quot;')}">${artHtml}<div class="qtext"><b>${esc(c.title)}</b><span>${esc(c.sub)}</span></div></div>`;
    }).join('');
    regions();
  });
  const esc = s => String(s ?? '').replace(/[&<>"]/g, ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[ch]));

  // ---- search ----
  const q = $('#q'), results = $('#results');
  let searchTimer = 0, sel = -1, items = [];
  q.addEventListener('input', () => {
    clearTimeout(searchTimer);
    const text = q.value.trim();
    if (!text) { results.hidden = true; regions(); return; }
    searchTimer = setTimeout(() => {
      results.hidden = false;
      results.innerHTML = '<div class="empty">찾는 중…</div>';
      regions();
      flow.send('search', { q: text });
    }, 280);
  });
  flow.on('results', m => {
    if (m.query !== q.value.trim()) return;
    items = m.items || [];
    sel = -1;
    results.hidden = false;
    results.innerHTML = items.length
      ? items.map((it, i) => `<div class="row" data-i="${i}"><div class="thumb" style="background-image:url('${it.image || ''}')"></div><div class="t"><b>${esc(it.title)}</b><span>${esc(it.sub)}${it.duration ? ' · ' + esc(it.duration) : ''}</span></div>${it.kind ? `<span class="kind">${it.kind}</span>` : ''}</div>`).join('')
      : `<div class="empty">${m.error ? 'Pear에 연결하지 못했어요. Pear가 켜져 있는지 확인해 주세요.' : '찾는 결과가 없어요'}</div>`;
    regions();
  });
  const playItem = it => { flow.send('play', { videoId: it.videoId, playlistId: it.playlistId }); results.hidden = true; q.value = ''; q.blur(); toast(`${it.title} 재생`); regions(); };
  results.addEventListener('click', e => { const r = e.target.closest('.row'); if (r) playItem(items[+r.dataset.i]); });
  q.addEventListener('keydown', e => {
    if (e.key === 'Escape') { q.value = ''; results.hidden = true; q.blur(); regions(); return; }
    if (!items.length || results.hidden) return;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      sel = (sel + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
      $$('.results .row').forEach((r, i) => r.classList.toggle('sel', i === sel));
      $$('.results .row')[sel]?.scrollIntoView({ block: 'nearest' });
    }
    if (e.key === 'Enter') playItem(items[Math.max(0, sel)]);
  });
  document.addEventListener('keydown', e => { if (e.ctrlKey && (e.key === 'k' || e.key === 'K')) { e.preventDefault(); q.focus(); } });
  document.addEventListener('mousedown', e => { if (!e.target.closest('.searchwrap')) { results.hidden = true; regions(); } });

  // ---- toast ----
  let toastTimer = 0;
  const toast = text => { const t = $('#toast'); t.textContent = text; t.classList.add('on'); clearTimeout(toastTimer); toastTimer = setTimeout(() => t.classList.remove('on'), 2200); };
  flow.on('toast', m => toast(m.text));

  // ---- clicks ----
  document.addEventListener('click', e => {
    const b = e.target.closest('button[data-cmd]');
    if (b) {
      const cmd = b.dataset.cmd;
      if (cmd === 'settings') flow.send('soon', { what: '설정' });
      else if (cmd === 'panel') flow.send('soon', { what: '음악 패널' });
      else flow.send(cmd);
      return;
    }
    const mode = e.target.closest('.mcard');
    if (mode) { flow.send('mode', { mode: mode.dataset.mode }); return; }
    const sw = e.target.closest('.sw');
    if (sw) { state.look.style = sw.dataset.style; renderSwatches(); flow.send('widgetStyle', { value: sw.dataset.style }); return; }
    const sz = e.target.closest('#sizes button');
    if (sz) { state.look.size = sz.dataset.size; renderSizes(); flow.send('widgetSize', { value: sz.dataset.size }); return; }
    if (e.target.closest('#auto')) { flow.send('auto', { value: !state.auto }); return; }
    const tile = e.target.closest('.tile');
    if (tile) {
      if (tile.dataset.tile === 'keys') toast('Ctrl+Alt+2 위젯 켜고 끄기 · Ctrl+K 노래 찾기');
      else flow.send('soon', { what: tile.querySelector('b').textContent });
      return;
    }
    const card = e.target.closest('.qcard');
    if (card && (card.dataset.video || card.dataset.list)) {
      flow.send('play', { videoId: card.dataset.video || null, playlistId: card.dataset.list || null });
      toast(`${card.title} 재생`);
    }
  });
  $('#hcover').addEventListener('dblclick', () => flow.send('toggle'));

  // seek and volume bars
  $('.seek').addEventListener('mousedown', e => {
    const s = state.song;
    if (!s?.duration) return;
    const r = e.currentTarget.getBoundingClientRect();
    const ms = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * s.duration;
    s.position = ms; s.at = Date.now();
    flow.send('seek', { ms });
    kick();
  });
  $('.volbar').addEventListener('mousedown', e => {
    const r = e.currentTarget.getBoundingClientRect();
    const v = Math.round(Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * 100);
    $('.volbar .fill').style.transform = `scaleX(${v / 100})`;
    flow.send('volume', { value: v });
  });
  $('#hero').addEventListener('wheel', e => { e.preventDefault(); if (Math.abs(e.deltaY) >= 30) flow.send('wheel', { dy: Math.sign(e.deltaY) }); }, { passive: false });

  // ---- grab area: the header, except the search box and buttons ----
  const rect = el => { const r = el.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; };
  function regions() {
    const nodrag = [...$$('.top button, .top .search'), ...(results.hidden ? [] : [results])].map(rect);
    flow.send('regions', { drag: [rect($('#top'))], nodrag });
  }
  new ResizeObserver(() => { regions(); renderSizes(); }).observe(win);

  renderSwatches();
  renderSizes();

  // ---- demo (opened outside Flow, for checking the design) ----
  if (flow.demo) {
    const qs = new URLSearchParams(location.search);
    document.body.style.background = '#1d2433';
    const art = (() => { const c = document.createElement('canvas'); c.width = c.height = 300; const g = c.getContext('2d'); const lg = g.createLinearGradient(0, 0, 0, 300); lg.addColorStop(0, '#FF7A59'); lg.addColorStop(.55, '#C23B6F'); lg.addColorStop(1, '#3B1E6E'); g.fillStyle = lg; g.fillRect(0, 0, 300, 300); g.fillStyle = '#FFD27A'; g.beginPath(); g.arc(150, 185, 48, 0, 7); g.fill(); g.fillStyle = 'rgba(59,30,110,.35)'; for (let y = 210; y < 300; y += 12) g.fillRect(0, y, 300, 2); return c.toDataURL(); })();
    const cover2 = (() => { const c = document.createElement('canvas'); c.width = c.height = 300; const g = c.getContext('2d'); const lg = g.createLinearGradient(0, 0, 300, 300); lg.addColorStop(0, '#0E2A47'); lg.addColorStop(1, '#2D6A8F'); g.fillStyle = lg; g.fillRect(0, 0, 300, 300); g.strokeStyle = 'rgba(255,255,255,.85)'; g.lineWidth = 3; g.beginPath(); g.arc(150, 140, 60, 0, 7); g.stroke(); g.font = '900 28px sans-serif'; g.fillStyle = '#fff'; g.fillText('ATLAS', 105, 255); return c.toDataURL(); })();
    flow.emit({ type: 'modes', mode: 'B', auto: true });
    flow.emit({ type: 'widgetLook', size: 'normal', style: 'cover' });
    flow.emit({ type: 'song', title: 'Golden Hour Static', artist: 'Paper Moons', album: 'Afterglow', art, duration: 201000, position: 85500, at: Date.now(), playing: true, isPear: true, palette: ['#E2553F', '#A83273', '#4A2384'] });
    flow.emit({ type: 'lyrics', synced: true, lines: ['주황빛 오후가 창문을 넘어와', '멈춘 시계 위로 노래가 흘러', '오늘은 조금 천천히 걸어도 돼', '빛이 다 지기 전에'].map((text, i) => ({ t: 78000 + i * 4200, text })) });
    flow.emit({ type: 'volume', value: 66 });
    flow.emit({ type: 'liked', value: true });
    flow.emit({ type: 'next', title: 'Neon Tide', artist: 'Lumen', image: cover2 });
    flow.emit({ type: 'feed', cards: [
      { id: 'continue', title: 'Revolution (Stripped)', sub: 'The Score', image: cover2, videoId: 'x', art: 'continue' },
      { id: 'liked', title: '좋아요 표시한 곡', sub: '내가 좋아한 노래 전부', playlistId: 'LM', art: 'liked' },
      { id: 'mix', title: '슈퍼믹스', sub: 'Pear 추천', playlistId: 'RDTMAK', art: 'mix' },
      { id: 'mood', title: '새벽 감성', sub: '새벽 감성 플레이리스트', playlistId: 'PLx', art: 'mood-새벽' },
    ] });
    if (qs.get('intro') === '0') flow.emit({ type: 'visible', value: true }); else flow.emit({ type: 'intro' });
    flow.demoCommand = (type, data) => {
      if (type === 'search') setTimeout(() => flow.emit({ type: 'results', query: data.q, items: [
        { title: data.q + ' (Live)', sub: 'Paper Moons', image: cover2, videoId: 'a', kind: '노래', duration: '3:41' },
        { title: data.q, sub: 'Lumen · Afterglow', image: art, videoId: 'b', kind: '노래', duration: '3:21' },
        { title: data.q + ' 모음', sub: 'Flow', image: art, playlistId: 'c', kind: '재생목록' }] }), 300);
      if (type === 'mode') flow.emit({ type: 'modes', mode: data.mode, auto: state.auto });
      if (type === 'auto') flow.emit({ type: 'modes', mode: state.mode, auto: data.value });
      if (type === 'soon') flow.emit({ type: 'toast', text: `${data.what}은(는) 다음 업데이트에서 열려요` });
    };
  }
})();
