// Shared by every Flow screen: song state, the clock, progress bars, lyrics timing, and the controls
// (play, prev/next, like, seek bar, volume bar, mouse wheel). Screens only decide how things look.
//
// Nothing runs every frame: progress bars and lyrics are compositor animations; script wakes up when Flow sends
// an update, at each new lyric line, and four times a second for the clock text.
(() => {
  const P = {
    song: null,         // {title, artist, album, art, duration, position, at, playing, isPear, palette}
    lyrics: null,       // last 'lyrics' message
    theme: {},          // last 'theme' message
    modes: {},          // last 'modes' message
    volume: null,
    liked: false,
    visible: true,
    engines: [],
    hooks: { song: [], lyrics: [], theme: [], modes: [], volume: [], liked: [], visible: [], next: [] },
  };
  flow.player = P;

  P.on = (what, fn) => P.hooks[what].push(fn);
  const fire = (what, ...a) => P.hooks[what].forEach(fn => { try { fn(...a); } catch (e) { console.error(e); } });

  P.position = () => {
    const s = P.song;
    if (!s) return 0;
    const p = s.playing ? s.position + (Date.now() - s.at) : s.position;
    return Math.max(0, s.duration > 0 ? Math.min(p, s.duration) : p);
  };

  // ---- lyrics engines ----
  P.addEngine = engine => {
    P.engines.push(engine);
    if (P.lyrics) engine.set(P.lyrics);
    engine.setExtras(P.theme.translation !== false, !!P.theme.romanization);
    return engine;
  };

  // ---- progress bars (.pfill inside a bar) ----
  let progAnims = [], progDuration = -1;
  const ensureProgress = () => {
    const d = P.song?.duration || 0;
    const fills = [...document.querySelectorAll('.pfill')];
    if (d === progDuration && progAnims.length === fills.length) return;
    progAnims.forEach(a => a.cancel());
    progDuration = d;
    progAnims = d > 0 ? fills.map(f => f.animate([{ transform: 'scaleX(0)' }, { transform: 'scaleX(1)' }], { duration: d, fill: 'both', easing: 'linear' })) : [];
    if (!(d > 0)) fills.forEach(f => f.style.transform = 'scaleX(0)');
  };
  const drive = (a, t, playing) => {
    const end = a.effect.getComputedTiming().endTime;
    if (Math.abs((a.currentTime ?? -1e9) - t) > 60) a.currentTime = Math.max(0, Math.min(t, end));
    if (playing && t < end) { if (a.playState !== 'running') a.play(); }
    else if (a.playState === 'running') a.pause();
  };
  P.refreshBars = () => { progDuration = -1; sync(); };

  // ---- the one timer: wakes at the next lyric line ----
  let lineTimer = 0, clockTimer = 0;
  function sync() {
    clearTimeout(lineTimer);
    const pos = P.position();
    const playing = !!P.song?.playing && P.visible;
    ensureProgress();
    progAnims.forEach(a => drive(a, pos, playing));
    let wait = null;
    for (const e of P.engines) { const w = e.sync(pos, playing); if (w != null) wait = wait == null ? w : Math.min(wait, w); }
    if (wait != null && playing) lineTimer = setTimeout(sync, Math.max(10, wait));
    updateClock();
  }
  P.sync = sync;
  const updateClock = () => {
    const t = flow.time(P.position());
    document.querySelectorAll('.pcur').forEach(e => { if (e.textContent !== t) e.textContent = t; });
  };
  P.kick = () => {
    sync();
    clearInterval(clockTimer);
    if (P.song?.playing && P.visible) clockTimer = setInterval(tick, 250);
  };
  // 4 times a second: the clock, and a safety net — if the line timer was held back (a busy or covered
  // window), the lines catch up at once instead of lagging behind the song.
  function tick() {
    updateClock();
    const pos = P.position();
    for (const e of P.engines) {
      if (e.plain || !e.lines?.length) continue;
      if (e.find(pos + (e.offset || 0)) !== e.index) { sync(); break; }
    }
  }

  // ---- messages ----
  flow.on('song', m => {
    const prev = P.song;
    const changed = !prev || prev.title !== m.title || prev.artist !== m.artist;
    P.song = m;
    if (prev?.isPear !== m.isPear) {
      document.body.classList.toggle('system-volume', m.isPear === false);
      clearTimeout(volSendTimer);
      volDragging = false;
      showLevel(P.volume);
      showMute();
    }
    document.querySelectorAll('.pdur').forEach(e => e.textContent = flow.time(m.duration));
    document.querySelectorAll('[data-play]').forEach(setPlayIcon);
    document.querySelectorAll('[data-like]').forEach(b => b.classList.toggle('off', !m.isPear));
    if (changed) { P.liked = false; document.querySelectorAll('[data-like]').forEach(b => b.classList.remove('liked')); }
    fire('song', m, changed, prev);
    P.kick();
  });
  flow.on('lyrics', m => {
    P.lyrics = m;
    P.engines.forEach(e => e.set(m));
    fire('lyrics', m);
    P.kick();
  });
  flow.on('lyricsOffset', m => {
    if (!P.lyrics) return;
    P.lyrics.offset = m.offset;
    P.engines.forEach(e => e.setOffset(m.offset));
    P.sync();
  });
  flow.on('theme', m => {
    P.theme = m;
    P.engines.forEach(e => e.setExtras(m.translation !== false, !!m.romanization));
    fire('theme', m);
    P.kick();
  });
  flow.on('modes', m => { P.modes = m; fire('modes', m); });
  P.muted = false;
  const showLevel = v => document.querySelectorAll('.vfill').forEach(f => f.style.transform = `scaleX(${(v ?? 0) / 100})`);
  const showMute = () => {
    const system = P.song?.isPear === false;
    const muted = !system && P.muted;
    const label = system ? '시스템 음소거 전환' : muted ? '음소거 풀기' : '음소거';
    document.body.classList.toggle('muted', muted);
    document.querySelectorAll('[data-mute]').forEach(b => {
      b.innerHTML = flow.icon(muted ? 'volmute' : 'vol', +(b.dataset.size || 14), 2, label);
      b.title = label + ' (M)';
    });
  };
  const toggleMute = () => {
    if (P.song?.isPear !== false) { P.muted = !P.muted; showMute(); }
    flow.send('mute');
  };
  flow.on('volume', m => {
    const known = typeof m.value === 'number' && m.value >= 0;
    P.volume = known ? m.value : null;
    if (typeof m.muted === 'boolean') P.muted = m.muted;
    document.body.classList.toggle('volunknown', !known);
    if (!volDragging) showLevel(P.volume);
    showMute();
    fire('volume', m);
  });
  flow.on('liked', m => { P.liked = !!m.value; document.querySelectorAll('[data-like]').forEach(b => b.classList.toggle('liked', P.liked)); fire('liked', m); });
  flow.on('next', m => fire('next', m));
  flow.on('visible', m => { P.visible = m.value; fire('visible', m); P.kick(); });

  // Real refresh rate (tray → 사용량).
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

  /** Jumps the song to `ms` (lyric click). The lyrics glide to the new line. */
  P.seekTo = ms => {
    const s = P.song;
    if (!s) return;
    if (s.duration > 0) ms = Math.min(ms, s.duration - 500);
    ms = Math.max(0, ms);
    s.position = ms; s.at = Date.now();
    flow.send('seek', { ms });
    P.kick();
  };

  // ---- controls ----
  function setPlayIcon(btn) {
    const size = +(btn.dataset.size || 16);
    const playing = !!P.song?.playing;
    btn.innerHTML = playing ? flow.icon('pause', size, 2.4, '일시정지') : flow.iconFilled('play', size, '재생');
    btn.setAttribute('aria-label', playing ? '일시정지' : '재생');
    btn.title = playing ? '일시정지' : '재생';
  }

  /** Wires every control inside `root`: [data-play] [data-prev] [data-next] [data-like] .seek .volbar. */
  P.bind = root => {
    root.querySelectorAll?.('button').forEach(b => b.addEventListener('mousedown', e => e.preventDefault()));
    root.querySelectorAll('[data-play]').forEach(b => { setPlayIcon(b); b.addEventListener('click', e => { e.stopPropagation(); flow.send('toggle'); }); });
    root.querySelectorAll('[data-prev]').forEach(b => { b.innerHTML = flow.icon('prev', +(b.dataset.size || 18), 2, '이전 곡'); b.title = '이전 곡'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('prev'); }); });
    root.querySelectorAll('[data-next]').forEach(b => { b.innerHTML = flow.icon('next', +(b.dataset.size || 18), 2, '다음 곡'); b.title = '다음 곡'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('next'); }); });
    root.querySelectorAll('[data-like]').forEach(b => { b.innerHTML = flow.icon('heart', +(b.dataset.size || 18), 2, '좋아요'); b.title = '좋아요'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('like'); }); });
    root.querySelectorAll('[data-mute]').forEach(b => b.addEventListener('click', e => { e.stopPropagation(); toggleMute(); }));
    showMute();
    root.querySelectorAll('.seek').forEach(bindSeek);
    root.querySelectorAll('.volbar').forEach(bindVolume);
  };

  // Drag along a bar: calls move(fraction) while dragging and end(fraction) on release.
  const dragBar = (bar, move, end) => {
    bar.addEventListener('mousedown', e => {
      if (e.button !== 0) return;
      e.preventDefault();
      e.stopPropagation();
      const r = bar.getBoundingClientRect();
      const frac = x => Math.max(0, Math.min(1, (x - r.left) / r.width));
      bar.classList.add('dragging');
      move(frac(e.clientX));
      const mm = ev => move(frac(ev.clientX));
      const mu = ev => {
        window.removeEventListener('mousemove', mm, true);
        window.removeEventListener('mouseup', mu, true);
        bar.classList.remove('dragging');
        end(frac(ev.clientX));
      };
      window.addEventListener('mousemove', mm, true);
      window.addEventListener('mouseup', mu, true);
    });
  };

  function bindSeek(bar) {
    dragBar(bar, f => {
      const s = P.song;
      if (!s?.duration) return;
      progAnims.forEach(a => { a.pause(); a.currentTime = f * s.duration; });
      document.querySelectorAll('.pcur').forEach(e => e.textContent = flow.time(f * s.duration));
    }, f => {
      const s = P.song;
      if (!s?.duration) return;
      const ms = f * s.duration;
      s.position = ms; s.at = Date.now();
      flow.send('seek', { ms });
      P.engines.forEach(e => { e.index = -2; });
      P.kick();
    });
  }

  let volDragging = false, volSendTimer = 0;
  function bindVolume(bar) {
    dragBar(bar, f => {
      if (P.song?.isPear === false) return;
      volDragging = true;
      const v = Math.round(f * 100);
      showLevel(v);
      clearTimeout(volSendTimer);
      volSendTimer = setTimeout(() => flow.send('volume', { value: v, live: true }), 40);
    }, f => {
      if (!volDragging) return;
      volDragging = false;
      clearTimeout(volSendTimer);
      const v = Math.round(f * 100);
      P.volume = v;
      flow.send('volume', { value: v });
    });
  }

  /**
   * Keys like the usual music apps, in screens that take the keyboard (main menu, lyrics window):
   * Space = play/pause, ←/→ = 5 s back/forward, Ctrl or Shift + ←/→ = previous/next song,
   * ↑/↓ = volume ±5, L = like, M = mute.
   */
  P.enableKeys = (when = () => true) => document.addEventListener('keydown', e => {
    if (!when() || e.target.closest?.('input, textarea, [contenteditable="true"]') || e.altKey || e.metaKey) return;
    const k = e.key;
    let done = true;
    if (k === ' ' || k === 'Spacebar') { if (!e.repeat) flow.send('toggle'); }
    else if (k === 'ArrowLeft') { if (e.ctrlKey || e.shiftKey) { if (!e.repeat) flow.send('prev'); } else P.seekTo(P.position() - 5000); }
    else if (k === 'ArrowRight') { if (e.ctrlKey || e.shiftKey) { if (!e.repeat) flow.send('next'); } else P.seekTo(P.position() + 5000); }
    else if (k === 'ArrowUp' && !e.ctrlKey) P.volumeBy(5);
    else if (k === 'ArrowDown' && !e.ctrlKey) P.volumeBy(-5);
    else if (e.code === 'KeyL' && !e.ctrlKey && !e.repeat) flow.send('like');
    else if (e.code === 'KeyM' && !e.ctrlKey && !e.repeat) toggleMute();
    else done = false;
    if (done) e.preventDefault(); // also stops Space from pressing a focused button again
  }, true);

  P.volumeBy = d => {
    // Flow counts the step from its own value (a screen may have been asleep and missed a change); this only
    // moves the bar at once, Flow's answer follows.
    if (P.song?.isPear !== false && P.volume != null) {
      P.volume = Math.max(0, Math.min(100, Math.round(P.volume + d)));
      showLevel(P.volume);
    }
    flow.send('volumeStep', { d });
  };

  /**
   * 밝기 테마 (설정 → 화면): light in the daytime when set to 시간에 맞춰, or always light / dark.
   * Screens that use it call this once; body gets the class "light".
   */
  P.followAppearance = () => {
    const apply = () => {
      const a = String(P.theme?.appearance || 'auto').toLowerCase();
      const h = new Date().getHours();
      const light = a === 'light' || (a === 'auto' && h >= 7 && h < 19);
      document.body.classList.toggle('light', light);
      document.body.classList.toggle('dark', !light);
    };
    P.on('theme', apply);
    setInterval(apply, 60 * 1000);
    apply();
  };

  // ---- grab areas ----
  /** Tells Flow which parts move the window (drag) and which are buttons (nodrag). Rects in CSS px. */
  P.regions = (drag, nodrag) => {
    const rect = el => { const r = el.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; };
    const shown = el => { if (!el || !el.getClientRects().length) return false; const cs = getComputedStyle(el); return cs.visibility !== 'hidden' && cs.pointerEvents !== 'none' && cs.display !== 'none'; };
    flow.send('regions', { drag: drag.filter(shown).map(rect), nodrag: nodrag.filter(shown).map(rect) });
  };
})();
