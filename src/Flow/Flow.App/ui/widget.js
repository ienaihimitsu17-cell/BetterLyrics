// Flow widget. C# sends: look, song, lyrics, volume, liked, visible, expanded.
// The page moves the clock forward itself (requestAnimationFrame), so it stays smooth between updates.
(() => {
  const $ = s => document.querySelector(s);
  const $$ = s => [...document.querySelectorAll(s)];
  const card = $('#card');

  const state = {
    size: 'normal', style: 'cover',
    song: null,            // {title, artist, art, duration, position, at, playing, isPear, palette}
    lines: [], synced: false, loading: false, lyricsKey: '',
    index: -2,             // current line index, -1 = before the first line
    volume: null, liked: false,
    visible: true, expanded: false,
  };

  let volFlashTimer = 0;

  // ---- icons ----
  const setIcons = () => {
    const big = state.size === 'large';
    $$('.prevbtn').forEach(b => b.innerHTML = flow.icon('prev', big ? 20 : 18, 2, '이전 곡'));
    $$('.nextbtn').forEach(b => b.innerHTML = flow.icon('next', big ? 20 : 18, 2, '다음 곡'));
    $$('.heart').forEach(b => b.innerHTML = flow.icon('heart', 18, 2, '좋아요'));
    $$('.modes').forEach(b => b.innerHTML = flow.icon('layers', 18, 2, '모드'));
    $$('.volicon').forEach(b => b.innerHTML = flow.icon('vol', 16, 2, '볼륨'));
    setPlayIcon();
  };
  const setPlayIcon = () => {
    const playing = state.song?.playing;
    $$('.play').forEach(b => {
      const small = b.closest('.small');
      const s = small ? 14 : (state.size === 'large' ? 16 : 16);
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
    state.size = m.size; state.style = m.style;
    card.dataset.size = m.size;
    card.dataset.style = m.style;
    if (m.size !== 'small') { state.expanded = false; card.classList.remove('expanded'); }
    setIcons();
    renderLyrics(true);
    kick();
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

  flow.on('song', m => {
    const prev = state.song;
    const changed = !prev || prev.title !== m.title || prev.artist !== m.artist;
    state.song = m;
    if (changed || prev.art !== m.art) setArt(m.art);
    if (changed || String(prev.palette) !== String(m.palette)) applyPalette(m.palette);

    const title = m.title || '재생 중인 곡 없음';
    const artist = m.title ? (m.artist || '') : 'Pear에서 노래를 틀어 보세요';
    $$('.title').forEach(e => e.textContent = title);
    $$('.artist').forEach(e => e.textContent = artist);
    if (!volFlashTimer) $$('.small .sub').forEach(e => e.textContent = m.title ? `${title} · ${artist}` : artist);
    $$('.heart').forEach(b => b.classList.toggle('off', !m.isPear));
    $$('.dur').forEach(e => e.textContent = flow.time(m.duration));
    setPlayIcon();
    if (changed) { state.liked = false; $$('.heart').forEach(b => b.classList.remove('liked')); }
    kick();
  });

  // ---- lyrics ----
  flow.on('lyrics', m => {
    state.lines = m.lines || [];
    state.synced = !!m.synced;
    state.loading = !!m.loading;
    state.lyricsKey = m.key;
    state.index = -2;
    renderLyrics(true);
    kick();
  });

  const position = () => {
    const s = state.song;
    if (!s) return 0;
    const p = s.playing ? s.position + (Date.now() - s.at) : s.position;
    return Math.max(0, s.duration > 0 ? Math.min(p, s.duration) : p);
  };

  const findIndex = pos => {
    const L = state.lines;
    let lo = 0, hi = L.length - 1, ans = -1;
    while (lo <= hi) { const mid = (lo + hi) >> 1; if (L[mid].t <= pos + 120) { ans = mid; lo = mid + 1; } else hi = mid - 1; }
    return ans;
  };

  const lineText = i => (i >= 0 && i < state.lines.length ? state.lines[i].text : '') || (i >= 0 && i < state.lines.length ? '♪' : '');

  const fit = el => {
    // Long lines shrink before they get cut (to 75%, or 62% on the large card).
    el.style.fontSize = '';
    if (el.scrollWidth <= el.clientWidth + 1) return;
    const base = parseFloat(getComputedStyle(el).fontSize);
    const floor = state.size === 'large' ? .62 : .75;
    el.style.fontSize = Math.max(base * floor, base * el.clientWidth / el.scrollWidth) + 'px';
  };

  // A karaoke line is two copies of the text: a dim one, and a lit one whose window slides open.
  // Both moves are transforms run by the compositor (Web Animations), so the wipe stays smooth at any
  // refresh rate (144 / 240 / 500 Hz) without running script every frame.
  const setNow = (e, text, mode) => {
    e.classList.toggle('plain', mode !== 'karaoke');
    e.classList.toggle('note', mode === 'note');
    e.replaceChildren();
    const base = document.createElement('span');
    base.className = 'base';
    base.textContent = text;
    e.append(base);
    if (mode === 'karaoke') {
      const lit = document.createElement('span'), inner = document.createElement('span');
      lit.className = 'lit'; inner.className = 'in';
      lit.setAttribute('aria-hidden', 'true');
      inner.textContent = text;
      lit.append(inner);
      e.append(lit);
    }
    fit(e);
  };

  let lineAnims = [], progAnims = [], lineStart = 0, lineTimer = 0, clockTimer = 0;

  const drive = (a, t) => {
    // Move an animation to time t (ms) and let it run only while the song plays.
    const playing = !!state.song?.playing && state.visible;
    const end = a.effect.getTiming().duration;
    if (Math.abs((a.currentTime ?? -1e9) - t) > 60) a.currentTime = Math.max(0, t);
    if (playing && t < end) { if (a.playState !== 'running') a.play(); }
    else if (a.playState === 'running') a.pause();
  };

  function renderLyrics(force) {
    const nows = $$('.now'), prevs = $$('.lyr .prev'), n1 = $$('.lyr .next1'), n2 = $$('.lyr .next2');
    if (!state.song || !state.song.title) {
      lineAnims = [];
      nows.forEach(e => setNow(e, '', 'plain'));
      prevs.concat(n1, n2).forEach(e => e.textContent = '');
      return;
    }
    if (state.loading || !state.synced || state.lines.length === 0) {
      lineAnims = [];
      const msg = state.loading ? '가사 찾는 중…' : (state.lines.length ? state.lines[0].text : '가사를 찾지 못했어요');
      nows.forEach(e => setNow(e, msg, state.lines.length ? 'plain' : 'note'));
      prevs.forEach(e => e.textContent = state.song.album || '');
      n1.forEach(e => e.textContent = state.lines[1]?.text || '');
      n2.forEach(e => e.textContent = state.lines[2]?.text || '');
      return;
    }
    const i = findIndex(position());
    if (i === state.index && !force) return;
    const moved = i !== state.index;
    state.index = i;
    lineAnims.forEach(a => a.cancel());
    lineAnims = [];
    const text = i < 0 ? '♪' : lineText(i);
    lineStart = i >= 0 ? state.lines[i].t : 0;
    const next = i + 1 < state.lines.length ? state.lines[i + 1].t : (state.song.duration || lineStart + 4000);
    // Fill over the first ~85% of the line, so it is fully lit a beat before the next one.
    const duration = Math.max(400, (next - lineStart) * .85);
    nows.forEach(e => {
      setNow(e, text, i < 0 ? 'plain' : 'karaoke');
      if (moved && !force) { e.classList.remove('enter'); void e.offsetWidth; e.classList.add('enter'); }
      const lit = e.querySelector('.lit'), inner = e.querySelector('.in');
      if (!lit) return;
      const opts = { duration, fill: 'both', easing: 'linear' };
      lineAnims.push(lit.animate([{ transform: 'translateX(-100%)' }, { transform: 'translateX(0)' }], opts));
      lineAnims.push(inner.animate([{ transform: 'translateX(100%)' }, { transform: 'translateX(0)' }], opts));
    });
    prevs.forEach(e => e.textContent = i > 0 ? lineText(i - 1) : (state.song.album || ''));
    n1.forEach(e => e.textContent = lineText(i + 1));
    n2.forEach(e => e.textContent = lineText(i + 2));
  }

  let progDuration = 0;
  const ensureProgress = () => {
    const d = state.song?.duration || 0;
    if (d === progDuration && progAnims.length) return;
    progAnims.forEach(a => a.cancel());
    progDuration = d;
    progAnims = d > 0 ? $$('.progress .fill').map(f => f.animate([{ transform: 'scaleX(0)' }, { transform: 'scaleX(1)' }], { duration: d, fill: 'both', easing: 'linear' })) : [];
  };

  // Brings every moving part to the right time. Called on each update from Flow, at each line change,
  // and when the widget is shown again. Nothing runs per frame.
  function sync() {
    clearTimeout(lineTimer);
    const s = state.song;
    const pos = position();
    ensureProgress();
    progAnims.forEach(a => drive(a, pos));
    if (state.synced && state.lines.length) {
      renderLyrics(false);
      lineAnims.forEach(a => drive(a, pos - lineStart));
      // Wake up exactly when the next line begins.
      const nextLine = state.lines[state.index + 1];
      if (nextLine && s?.playing && state.visible) lineTimer = setTimeout(sync, Math.max(10, nextLine.t - 120 - pos));
    }
    updateClock();
  }

  const updateClock = () => {
    const t = flow.time(position());
    $$('.cur').forEach(e => { if (e.textContent !== t) e.textContent = t; });
  };
  const startClock = () => {
    clearInterval(clockTimer);
    if (state.song?.playing && state.visible) clockTimer = setInterval(updateClock, 250);
  };
  const kick = () => { sync(); startClock(); };

  flow.on('visible', m => {
    state.visible = m.value;
    if (m.value) {
      if (m.animate) play('showing');
      renderLyrics(true);
    } else if (m.animate) play('hiding');
    kick(); // pauses everything while hidden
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
        const s = state.song;
        $$('.small .sub').forEach(e => e.textContent = s?.title ? `${s.title} · ${s.artist}` : 'Pear에서 노래를 틀어 보세요');
      }, 1100);
    }
  });
  flow.on('liked', m => { state.liked = m.value; $$('.heart').forEach(b => b.classList.toggle('liked', m.value)); });

  // ---- input ----
  card.addEventListener('click', e => {
    const b = e.target.closest('button[data-cmd]');
    if (b) { flow.send(b.dataset.cmd); e.stopPropagation(); }
  });

  $$('.seek').forEach(bar => bar.addEventListener('mousedown', e => {
    e.stopPropagation();
    const s = state.song;
    if (!s || !s.duration) return;
    const r = bar.getBoundingClientRect();
    const ms = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * s.duration;
    s.position = ms; s.at = Date.now();
    flow.send('seek', { ms });
    state.index = -2;
    renderLyrics(true);
    kick();
  }));

  card.addEventListener('mousedown', e => {
    if (e.button !== 0 || e.target.closest('button, .seek')) return;
    flow.send('drag');
  });

  let wheelAcc = 0;
  card.addEventListener('wheel', e => {
    e.preventDefault();
    wheelAcc += e.deltaY;
    while (Math.abs(wheelAcc) >= 50) {
      flow.send('wheel', { dy: Math.sign(wheelAcc) });
      wheelAcc -= Math.sign(wheelAcc) * 100;
      if (Math.abs(wheelAcc) < 50) wheelAcc = 0;
    }
  }, { passive: false });

  card.addEventListener('contextmenu', e => { e.preventDefault(); flow.send('menu'); });

  // 작게: hover opens it like a dynamic island. C# grows the window first, then says 'expanded'.
  let collapseTimer = 0;
  card.addEventListener('mouseenter', () => {
    if (state.size !== 'small') return;
    clearTimeout(collapseTimer);
    if (!state.expanded) flow.send('expand', { on: true });
  });
  card.addEventListener('mouseleave', () => {
    if (state.size !== 'small' || !state.expanded) return;
    collapseTimer = setTimeout(() => {
      state.expanded = false;
      card.classList.remove('expanded');
      setTimeout(() => { if (!state.expanded) flow.send('expand', { on: false }); }, 330);
    }, 350);
  });
  flow.on('expanded', () => {
    state.expanded = true;
    requestAnimationFrame(() => card.classList.add('expanded'));
    renderLyrics(true);
    kick();
  });

  setIcons();

  // ---- demo (only when opened outside Flow, for checking the design) ----
  if (flow.demo) {
    const q = new URLSearchParams(location.search);
    if (q.get('bg')) document.body.style.background = q.get('bg');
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
      flow.emit({ type: 'song', title: 'Golden Hour Static', artist: 'Paper Moons', album: 'Afterglow', art, duration: 201000, position: 84000, at: Date.now(), playing: q.get('paused') == null, isPear: true, palette: q.get('style') === 'minimal' ? ['#E2553F', '#A83273', '#4A2384'] : palette });
      flow.emit({ type: 'lyrics', key: 'demo', synced: true, lines: lines.map((text, i) => ({ t: 78000 + i * 4200, text })) });
      flow.emit({ type: 'volume', value: 66 });
      if (q.get('expanded') != null) flow.emit({ type: 'expanded' });
      if (q.get('intro') === '0') card.classList.add('ready'); else flow.emit({ type: 'intro' });
    });
    flow.demoCommand = (type, data) => {
      if (type === 'expand' && data.on) flow.emit({ type: 'expanded' });
      if (type === 'toggle') { const s = state.song; s.position = position(); s.at = Date.now(); s.playing = !s.playing; flow.emit({ type: 'song', ...s }); }
      if (type === 'like') flow.emit({ type: 'liked', value: !state.liked });
      if (type === 'wheel') flow.emit({ type: 'volume', value: Math.max(0, Math.min(100, (state.volume ?? 50) - data.dy * 4)), show: true });
    };
  }
})();
