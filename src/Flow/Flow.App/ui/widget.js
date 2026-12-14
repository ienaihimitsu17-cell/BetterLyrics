// Flow widget. C# sends: look, song, lyrics, volume, liked, visible, expanded, intro, measure.
// Motion is done by the compositor (CSS transitions / Web Animations); script only runs when something
// changes (a new line, an update from Flow), never every frame.
(() => {
  const $ = s => document.querySelector(s);
  const $$ = s => [...document.querySelectorAll(s)];
  const card = $('#card');

  const state = {
    size: 'normal', style: 'cover',
    song: null,            // {title, artist, art, duration, position, at, playing, isPear, palette}
    lines: [], synced: false, status: 'empty',
    volume: null, liked: false,
    visible: true, expanded: false,
  };
  let volFlashTimer = 0;

  // ---- lyrics engines: one for the full card, one for the small strip ----
  const fullCfg = size => size === 'large'
    ? { size: 24, before: 1, after: 2, dim: .667, above: [.45], below: [.45, .28], blur: [.5, 1.1], align: 'center', centerAt: .42, gap: 10, minFit: .62 }
    : { size: 18, before: 1, after: 0, dim: .667, above: [.55], below: [], gap: 4, minFit: .72 };
  const fullLyrics = new flow.Lyrics($('.s-full'), fullCfg('normal'));
  const smallLyrics = new flow.Lyrics($('.s-small'), { size: 14, before: 0, after: 0, dim: .8, gap: 4, minFit: .78 });
  const engines = [fullLyrics, smallLyrics];

  // ---- icons ----
  const setIcons = () => {
    const big = state.size === 'large';
    $$('.prevbtn').forEach(b => b.innerHTML = flow.icon('prev', big ? 20 : 18, 2, '이전 곡'));
    $$('.nextbtn').forEach(b => b.innerHTML = flow.icon('next', big ? 20 : 18, 2, '다음 곡'));
    $$('.heart').forEach(b => b.innerHTML = flow.icon('heart', 18, 2, '좋아요'));
    $$('.modes').forEach(b => b.innerHTML = flow.icon('layers', 18, 2, '모드'));
    $$('.volicon').forEach(b => b.innerHTML = flow.icon('vol', 16, 2, '볼륨'));
    const [menuBtn, hideBtn] = $$('.bar-top .tb');
    menuBtn.innerHTML = flow.icon('dots', 14, 2.4, '메뉴');
    hideBtn.innerHTML = flow.icon('close', 12, 2.4, '숨기기');
    setPlayIcon();
  };
  const setPlayIcon = () => {
    const playing = state.song?.playing;
    $$('.play').forEach(b => {
      const s = b.closest('.small') ? 14 : 16;
      b.innerHTML = playing ? flow.icon('pause', s, 2.4, '일시정지') : flow.icon('play', s, 0, '재생').replace('fill="none" stroke="currentColor"', 'fill="currentColor" stroke="none"');
      b.setAttribute('aria-label', playing ? '일시정지' : '재생');
    });
  };

  // ---- look ----
  const applyPalette = p => {
    const [p0, p1, p2] = p && p.length === 3 ? p : ['#E2553F', '#A83273', '#4A2384'];
    card.style.setProperty('--p0', p0);
    card.style.setProperty('--p1', p1);
    card.style.setProperty('--p2', p2);
    card.style.setProperty('--tint', flow.tint(p0));
  };

  flow.on('look', m => {
    const sizeChanged = state.size !== m.size;
    state.size = m.size; state.style = m.style;
    card.dataset.size = m.size;
    card.dataset.style = m.style;
    if (m.size !== 'small') { state.expanded = false; card.classList.remove('expanded'); }
    setIcons();
    if (sizeChanged) fullLyrics.cfg = fullCfg(m.size);
    // wait for the new size to settle, then re-measure the lines
    setTimeout(() => { engines.forEach(e => e.relayout()); sync(); regions(); }, sizeChanged ? 360 : 0);
  });

  // ---- motion: 'intro' once when Flow starts, then 'visible' animates show / hide ----
  const play = cls => {
    card.classList.remove('intro', 'showing', 'hiding');
    void card.offsetWidth; // restart the animation
    card.classList.add('ready', cls);
  };
  flow.on('intro', () => requestAnimationFrame(() => requestAnimationFrame(() => play('intro'))));

  // ---- song ----
  let artFlip = 0;
  const setArt = url => {
    const layers = $$('.bg .art');
    const css = url ? `url("${url}")` : '';
    $$('.cover').forEach(c => c.style.backgroundImage = css);
    if (!url) { layers.forEach(l => l.classList.remove('on')); return; }
    artFlip = 1 - artFlip;
    const next = layers[artFlip], prev = layers[1 - artFlip];
    const img = new Image();
    img.onload = () => { next.style.backgroundImage = css; next.classList.add('on'); prev.classList.remove('on'); };
    img.src = url;
  };

  const subText = () => {
    const s = state.song;
    return s?.title ? `${s.title} · ${s.artist}` : 'Pear에서 노래를 틀어 보세요';
  };

  flow.on('song', m => {
    const prev = state.song;
    const changed = !prev || prev.title !== m.title || prev.artist !== m.artist;
    state.song = m;
    if (changed || prev.art !== m.art) setArt(m.art);
    if (changed || String(prev.palette) !== String(m.palette)) applyPalette(m.palette);

    $$('.title').forEach(e => e.textContent = m.title || '재생 중인 곡 없음');
    $$('.artist').forEach(e => e.textContent = m.title ? (m.artist || '') : 'Pear에서 노래를 틀어 보세요');
    if (!volFlashTimer) $$('.small .sub').forEach(e => e.textContent = subText());
    $$('.heart').forEach(b => b.classList.toggle('off', !m.isPear));
    $$('.dur').forEach(e => e.textContent = flow.time(m.duration));
    setPlayIcon();
    if (changed) {
      state.liked = false;
      $$('.heart').forEach(b => b.classList.remove('liked'));
      if (!m.title) setLyrics([], false, 'empty');
    }
    kick();
  });

  // ---- lyrics ----
  const setLyrics = (lines, synced, status) => {
    state.lines = lines; state.synced = synced; state.status = status;
    engines.forEach(e => e.set(lines, synced, status));
  };
  flow.on('lyrics', m => {
    const status = m.loading ? 'loading' : (m.lines?.length ? null : 'none');
    setLyrics(m.lines || [], !!m.synced, status);
    kick();
  });

  const position = () => {
    const s = state.song;
    if (!s) return 0;
    const p = s.playing ? s.position + (Date.now() - s.at) : s.position;
    return Math.max(0, s.duration > 0 ? Math.min(p, s.duration) : p);
  };

  // ---- progress bar: one compositor animation over the whole song ----
  let progAnims = [], progDuration = 0;
  const ensureProgress = () => {
    const d = state.song?.duration || 0;
    if (d === progDuration && progAnims.length) return;
    progAnims.forEach(a => a.cancel());
    progDuration = d;
    progAnims = d > 0 ? $$('.progress .fill').map(f => f.animate([{ transform: 'scaleX(0)' }, { transform: 'scaleX(1)' }], { duration: d, fill: 'both', easing: 'linear' })) : [];
  };
  const drive = (a, t) => {
    const playing = !!state.song?.playing && state.visible;
    const end = a.effect.getComputedTiming().endTime;
    if (Math.abs((a.currentTime ?? -1e9) - t) > 60) a.currentTime = Math.max(0, t);
    if (playing && t < end) { if (a.playState !== 'running') a.play(); }
    else if (a.playState === 'running') a.pause();
  };

  // Brings everything to the right time; wakes itself up exactly at the next line.
  let lineTimer = 0, clockTimer = 0;
  function sync() {
    clearTimeout(lineTimer);
    const pos = position();
    const playing = !!state.song?.playing && state.visible;
    ensureProgress();
    progAnims.forEach(a => drive(a, pos));
    let wait = null;
    for (const e of engines) { const w = e.sync(pos, playing); if (w != null) wait = wait == null ? w : Math.min(wait, w); }
    if (wait != null && playing) lineTimer = setTimeout(sync, Math.max(10, wait));
    updateClock();
  }
  const updateClock = () => {
    const t = flow.time(position());
    $$('.cur').forEach(e => { if (e.textContent !== t) e.textContent = t; });
  };
  const kick = () => {
    sync();
    clearInterval(clockTimer);
    if (state.song?.playing && state.visible) clockTimer = setInterval(updateClock, 250);
  };

  flow.on('visible', m => {
    state.visible = m.value;
    if (m.value) { if (m.animate) play('showing'); else card.classList.add('ready'); }
    else if (m.animate) play('hiding');
    kick(); // pauses everything while hidden
    regions();
  });

  // Real refresh rate the widget is drawing at (shown in the tray's 사용량).
  flow.on('measure', () => {
    let n = 0;
    const t0 = performance.now();
    const step = () => {
      n++;
      const t = performance.now() - t0;
      if (t < 1000) requestAnimationFrame(step);
      else flow.send('fps', { value: Math.round(n * 1000 / t) });
    };
    requestAnimationFrame(step);
  });

  // ---- volume, like ----
  flow.on('volume', m => {
    state.volume = m.value;
    $$('.vol .fill').forEach(f => f.style.transform = `scaleX(${m.value / 100})`);
    if (m.show) {
      $$('.vol').forEach(v => v.classList.add('flash'));
      $$('.small .sub').forEach(e => e.textContent = `볼륨 ${m.value}`);
      clearTimeout(volFlashTimer);
      volFlashTimer = setTimeout(() => {
        volFlashTimer = 0;
        $$('.vol').forEach(v => v.classList.remove('flash'));
        $$('.small .sub').forEach(e => e.textContent = subText());
      }, 1100);
    }
  });
  flow.on('liked', m => { state.liked = m.value; $$('.heart').forEach(b => b.classList.toggle('liked', m.value)); });

  // ---- input ----
  document.addEventListener('click', e => {
    const b = e.target.closest('button[data-cmd]');
    if (b) { flow.send(b.dataset.cmd); e.stopPropagation(); }
  });
  $$('.cover').forEach(c => c.addEventListener('dblclick', () => flow.send('cover')));

  $$('.seek').forEach(bar => bar.addEventListener('mousedown', e => {
    e.stopPropagation();
    const s = state.song;
    if (!s || !s.duration) return;
    const r = bar.getBoundingClientRect();
    const ms = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * s.duration;
    s.position = ms; s.at = Date.now();
    flow.send('seek', { ms });
    kick();
  }));

  let wheelAcc = 0;
  document.addEventListener('wheel', e => {
    e.preventDefault();
    wheelAcc += e.deltaY;
    while (Math.abs(wheelAcc) >= 50) {
      flow.send('wheel', { dy: Math.sign(wheelAcc) });
      wheelAcc -= Math.sign(wheelAcc) * 100;
      if (Math.abs(wheelAcc) < 50) wheelAcc = 0;
    }
  }, { passive: false });

  document.addEventListener('contextmenu', e => { e.preventDefault(); flow.send('menu'); });

  // Hover: shows the bar above the card; on 작게 it also opens the card like a dynamic island.
  let collapseTimer = 0, hoverOff = 0;
  const over = () => {
    clearTimeout(hoverOff);
    document.body.classList.add('hover');
    if (state.size !== 'small') return;
    clearTimeout(collapseTimer);
    if (!state.expanded) flow.send('expand', { on: true });
  };
  const out = () => {
    hoverOff = setTimeout(() => document.body.classList.remove('hover'), 250);
    if (state.size !== 'small' || !state.expanded) return;
    collapseTimer = setTimeout(() => {
      state.expanded = false;
      card.classList.remove('expanded');
      setTimeout(() => { if (!state.expanded) { flow.send('expand', { on: false }); regions(); } }, 340);
    }, 380);
  };
  card.addEventListener('mouseenter', over);
  card.addEventListener('mouseleave', out);
  $('#bartop').addEventListener('mouseenter', over);
  $('#bartop').addEventListener('mouseleave', out);
  document.addEventListener('mouseleave', out);

  flow.on('expanded', () => {
    state.expanded = true;
    requestAnimationFrame(() => card.classList.add('expanded'));
    setTimeout(() => { engines.forEach(e => e.relayout()); sync(); regions(); }, 340);
  });

  // ---- grab areas: the card can be dragged anywhere except its buttons and bars ----
  const rect = el => { const r = el.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; };
  function regions() {
    const visible = el => el.offsetParent !== null && getComputedStyle(el.closest('.layer') || el).opacity !== '0';
    const nodrag = $$('button, .seek, .vol .bar').filter(visible).map(rect);
    flow.send('regions', { drag: [rect(card), rect($('.bar-top .grip'))], nodrag });
  }
  new ResizeObserver(() => regions()).observe(card);
  card.addEventListener('transitionend', e => { if (e.target === card) regions(); });

  setIcons();

  // ---- demo (only when opened outside Flow, for checking the design) ----
  if (flow.demo) {
    const q = new URLSearchParams(location.search);
    if (q.get('bg')) document.body.style.background = q.get('bg');
    if (q.get('hover') != null) document.body.classList.add('hover');
    const art = (() => {
      const c = document.createElement('canvas'); c.width = c.height = 240;
      const g = c.getContext('2d');
      const lg = g.createLinearGradient(0, 0, 0, 240);
      lg.addColorStop(0, '#FF7A59'); lg.addColorStop(.55, '#C23B6F'); lg.addColorStop(1, '#3B1E6E');
      g.fillStyle = lg; g.fillRect(0, 0, 240, 240);
      g.fillStyle = '#FFD27A'; g.beginPath(); g.arc(120, 150, 40, 0, Math.PI * 2); g.fill();
      g.fillStyle = 'rgba(59,30,110,.35)';
      for (let y = 170; y < 240; y += 11) g.fillRect(0, y, 240, 2);
      return c.toDataURL();
    })();
    const lines = ['주황빛 오후가 창문을 넘어와', '멈춘 시계 위로 노래가 흘러', '오늘은 조금 천천히 걸어도 돼', '빛이 다 지기 전에', '너의 이름을 불러'];
    flow.palette(art).then(palette => {
      flow.emit({ type: 'look', size: q.get('size') || 'normal', style: q.get('style') || 'cover' });
      flow.emit({ type: 'song', title: 'Golden Hour Static', artist: 'Paper Moons', album: 'Afterglow', art, duration: 201000, position: Number(q.get('pos') || 84000), at: Date.now(), playing: q.get('paused') == null, isPear: true, palette: q.get('style') === 'minimal' ? ['#E2553F', '#A83273', '#4A2384'] : palette });
      flow.emit({ type: 'lyrics', key: 'demo', synced: true, lines: lines.map((text, i) => ({ t: 78000 + i * 4200, text })) });
      flow.emit({ type: 'volume', value: 66 });
      if (q.get('expanded') != null) flow.emit({ type: 'expanded' });
      if (q.get('intro') === '0') flow.emit({ type: 'visible', value: true }); else flow.emit({ type: 'intro' });
    });
    flow.demoCommand = (type, data) => {
      if (type === 'expand' && data.on) flow.emit({ type: 'expanded' });
      if (type === 'toggle') { const s = state.song; s.position = position(); s.at = Date.now(); s.playing = !s.playing; flow.emit({ type: 'song', ...s }); }
      if (type === 'like') flow.emit({ type: 'liked', value: !state.liked });
      if (type === 'wheel') flow.emit({ type: 'volume', value: Math.max(0, Math.min(100, (state.volume ?? 50) - data.dy * 4)), show: true });
    };
  }
})();
