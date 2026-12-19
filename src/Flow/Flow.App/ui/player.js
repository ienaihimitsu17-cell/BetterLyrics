// Shared by every Flow screen: song state, the clock, progress bars, lyrics timing, and the controls
// (play, prev/next, like, seek bar, volume bar, keyboard). Screens only decide how things look.
//
// The lyric timer follows line boundaries. The clock and progress bars share a slower tick so a song
// does not keep the compositor busy for a fraction of a pixel per frame.
(() => {
  const P = {
    song: null,         // {title, artist, album, art, duration, position, at, playing, isPear, palette}
    lyrics: null,       // last 'lyrics' message
    theme: {},          // last 'theme' message
    modes: {},          // last 'modes' message
    volume: null,
    liked: false,
    visible: flow.demo, // native screens can be prewarmed long before their first show
    engines: [],
    hooks: { song: [], lyrics: [], theme: [], modes: [], volume: [], liked: [], visible: [], next: [], barEnd: [] },
  };
  flow.player = P;
  document.body.classList.toggle('flow-visible', P.visible);

  P.on = (what, fn) => P.hooks[what].push(fn);
  const fire = (what, ...a) => P.hooks[what].forEach(fn => { try { fn(...a); } catch (e) { console.error(e); } });

  // A visible window can still have animated controls scrolled out of view.
  P.watchInView = el => {
    const observer = new IntersectionObserver(([entry]) => el.classList.toggle('in-view', entry.isIntersecting));
    observer.observe(el);
    return observer;
  };

  // A sample ahead of the local clock can leave the displayed position pinned to zero.
  // Keep that pre-roll in lyric deadlines instead of repeatedly waking at the first line.
  const songTime = () => {
    const s = P.song;
    if (!s) return 0;
    const p = s.playing ? s.position + (Date.now() - s.at) * (s.rate || 1) : s.position;
    return s.duration > 0 ? Math.min(p, s.duration) : p;
  };
  P.position = () => Math.max(0, songTime());

  // The window settles before its splash and staggered content. A new show/hide
  // cancels the previous sequence, so its completion must leave the new one alone.
  P.entrance = (root, done) => {
    let version = 0;
    return async cls => {
      const current = ++version;
      root.classList.remove('intro', 'showing', 'hiding');
      void root.offsetWidth;
      root.classList.add('ready', cls);
      if (cls === 'hiding') return;
      const animations = root.getAnimations({ subtree: true }).filter(a =>
        ['winIn', 'cardIn', 'rise', 'coverPop', 'splashOut'].includes(a.animationName));
      await Promise.allSettled(animations.map(a => a.finished));
      if (current !== version) return;
      root.classList.remove(cls);
      done?.();
    };
  };

  P.scrollStart = elements => {
    const behavior = matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth';
    for (const el of elements) el.scrollTo({ top: 0, left: 0, behavior });
  };

  // Each WebView owns its routes. Save small descriptors and scroll offsets,
  // never DOM trees, results or URLs in the browser's navigation history.
  P.navigation = (initial, capture, restore) => {
    const entries = [{ route: initial }];
    let index = 0, replaying = false;
    const save = () => { entries[index].position = capture(); };
    const move = delta => {
      if (document.querySelector('dialog[open]')) return false;
      const next = entries[index + delta];
      if (!next) return false;
      save();
      index += delta;
      replaying = true;
      try { restore(next.route, next.position); }
      finally { replaying = false; }
      return true;
    };
    flow.on('navigate', m => { if (m.delta === -1 || m.delta === 1) move(m.delta); });
    document.addEventListener('keydown', e => {
      const arrow = e.altKey && !e.ctrlKey && !e.shiftKey && !e.metaKey;
      const back = e.key === 'BrowserBack' || (arrow && e.key === 'ArrowLeft');
      if (!back && e.key !== 'BrowserForward' && !(arrow && e.key === 'ArrowRight')) return;
      if (e.isComposing || e.keyCode === 229) return;
      e.preventDefault();
      if (!e.repeat) move(back ? -1 : 1);
    });
    // In WebView2 the host consumes these before SendMouseInput.
    if (flow.demo) for (const type of ['mousedown', 'mouseup', 'auxclick']) {
      document.addEventListener(type, e => {
        if (e.button !== 3 && e.button !== 4) return;
        e.preventDefault();
        e.stopImmediatePropagation();
        if (type === 'mouseup') move(e.button === 3 ? -1 : 1);
      }, true);
    }
    return {
      get current() { return entries[index].route; },
      back: () => move(-1),
      record(route, replace = false) {
        if (replaying) return;
        const same = i => JSON.stringify(route) === JSON.stringify(entries[i].route);
        if (same(index)) return;
        if (!replace) { save(); index++; }
        else if (index && same(index - 1)) index--;
        entries.splice(index, entries.length, { route });
        if (entries.length > 30) { entries.shift(); index--; }
      },
    };
  };

  // Both pages receive search replies, even for queries the user has already dismissed.
  P.searchBox = (input, reset, loading, receive) => {
    let timer, requestId, composing = false;
    const cancel = () => {
      clearTimeout(timer);
      if (requestId) flow.send('cancelSearch', { page });
      requestId = null;
    };
    input.addEventListener('compositionstart', () => { composing = true; });
    input.addEventListener('compositionend', () => { composing = false; });
    input.addEventListener('keydown', e => {
      // Keep the IME's default Enter, Escape and arrow behaviour.
      if (composing || e.isComposing || e.keyCode === 229) e.stopImmediatePropagation();
    });
    const run = q => {
      loading(q);
      requestId = crypto.randomUUID();
      flow.send('search', { page, q, requestId });
    };
    input.addEventListener('input', () => {
      cancel();
      const q = input.value.trim();
      reset(q);
      if (q) timer = setTimeout(() => run(q), 280);
    });
    flow.on('results', m => {
      if (!requestId || m.requestId !== requestId || m.query !== input.value.trim()) return;
      requestId = null;
      receive(m);
    });
    return { cancel, restore(q) { cancel(); input.value = q; run(q); } };
  };

  // Render only the newly requested page, retaining scroll position and row indices.
  P.listPage = (box, list, m, row, empty) => {
    if (m.requestId && m.requestId !== list.requestId) return false;
    if (!m.continuation) { box.replaceChildren(); list.items = []; list.seen = new Set(); }
    else if (m.continuation !== list.next) return false;
    box.querySelector('.more-list')?.remove();
    const offset = list.items.length;
    const items = m.items || [];
    list.items.push(...items);
    box.insertAdjacentHTML('beforeend', items.map((it, i) => row(it, i + offset)).join(''));
    if (!m.error && m.continuation) list.seen.add(m.continuation);
    list.next = m.error ? m.continuation : m.next;
    if (list.next && !list.seen.has(list.next)) {
      const more = document.createElement('button');
      more.className = 'msg more-list';
      more.textContent = m.error ? '다시 불러오기' : '더 보기';
      more.onclick = () => {
        more.disabled = true;
        more.textContent = '불러오는 중…';
        flow.send('openList', { browseId: list.browseId, requestId: list.requestId, continuation: list.next });
      };
      box.append(more);
    } else if (!list.items.length) box.innerHTML = empty;
    return true;
  };

  // ---- lyrics engines ----
  P.offsetText = ms => (ms > 0 ? '+' : ms < 0 ? '−' : '') + (Math.abs(ms) / 1000).toFixed(1) + '초';
  P.fixSelection = target => {
    const engine = P.engines.find(e => e.stack.contains(target));
    const line = engine?.lineAt(target);
    return line >= 0 ? { line, revision: P.lyrics?.revision } : {};
  };
  P.addEngine = engine => {
    if (!P.engines.length) document.addEventListener('keydown', e => {
      if (!P.visible || !P.lyrics?.synced || e.isComposing || e.keyCode === 229 || e.ctrlKey || e.shiftKey ||
          e.altKey || e.metaKey || e.target.closest?.('input, textarea, [contenteditable="true"]')) return;
      if (e.code !== 'BracketLeft' && e.code !== 'BracketRight') return;
      e.preventDefault();
      flow.send('lyricsNudge', { delta: e.code === 'BracketLeft' ? -100 : 100, revision: P.lyrics.revision });
    });
    P.engines.push(engine);
    if (P.lyrics) engine.set(P.lyrics);
    engine.setExtras(P.theme.translation !== false, !!P.theme.romanization);
    return engine;
  };

  // ---- progress bars (.pfill inside a bar) ----
  const bars = [...document.querySelectorAll('.pfill')].map(fill => ({ fill, width: 0, scale: -1 }));
  const clocks = document.querySelectorAll('.pcur');
  let preview = null, cancelDrag;
  function updateClock(pos, exact = false) {
    const duration = P.song?.duration || 0;
    const fraction = preview ?? (duration > 0 ? pos / duration : 0);
    for (const bar of bars) {
      if (bar.scale === fraction) continue;
      if (!exact && Math.round(fraction * bar.width) === Math.round(bar.scale * bar.width)) continue;
      bar.scale = fraction;
      bar.fill.style.transform = `scaleX(${fraction})`;
    }
    const t = flow.time(preview == null ? pos : preview * duration);
    clocks.forEach(e => { if (e.textContent !== t) e.textContent = t; });
  }

  // Observe the unscaled box. This also catches layout changes inside a fixed-size window and DPI changes.
  const barSizes = new ResizeObserver(entries => {
    for (const entry of entries) {
      const bar = bars.find(b => b.fill === entry.target);
      bar.width = entry.devicePixelContentBoxSize?.[0]?.inlineSize ?? Math.round(entry.contentRect.width * devicePixelRatio);
    }
    updateClock(P.position());
    if (clockTimer) scheduleClock(true);
  });
  function watchBars() {
    barSizes.disconnect();
    if (P.visible) for (const { fill } of bars) barSizes.observe(fill, { box: 'device-pixel-content-box' });
  }
  watchBars();

  // ---- wake at the next lyric line, but never beyond the clamped playback position ----
  let lineTimer = 0, clockTimer = 0, clockStep = 0;
  function scheduleClock(running) {
    // Only short tracks on wide bars need more than four updates per second.
    const width = bars.reduce((w, b) => Math.max(w, b.width), 0);
    const duration = P.song?.duration;
    // A static game caption only needs the one-shot boundary timer in sync().
    const step = running && (bars.length || clocks.length || P.engines.some(e => !e.cfg?.lineOnly))
      ? (width && duration > 0 ? Math.max(80, Math.min(250, Math.floor(2 * duration / width))) : 250) : 0;
    if (step === clockStep) return;
    clearInterval(clockTimer);
    clockStep = step;
    clockTimer = step ? setInterval(tick, step) : 0;
  }
  const atEnd = pos => P.song?.duration > 0 && pos >= P.song.duration;
  function sync() {
    clearTimeout(lineTimer);
    const pos = songTime();
    const playing = !!P.song?.playing && P.visible && !P.covered && !atEnd(pos);
    const rate = P.song?.rate || 1;
    let wait = null;
    for (const e of P.engines) { const w = e.sync(pos, playing, rate); if (w != null) wait = wait == null ? w : Math.min(wait, w); }
    if (wait != null && playing) {
      const delay = Math.max(10, wait / rate);
      if (delay <= 0x7fffffff && (!(P.song.duration > 0) || pos + wait <= P.song.duration)) lineTimer = setTimeout(sync, delay);
    }
  }
  P.sync = sync;
  P.kick = (exact = false) => {
    sync();
    const pos = P.position();
    const running = P.song?.playing && P.visible && !P.covered && !atEnd(pos);
    updateClock(pos, exact || !running);
    scheduleClock(running);
  };
  // If the line timer was held back (a busy or covered window), catch up on the next clock tick.
  function tick() {
    const pos = songTime();
    if (atEnd(pos)) { P.kick(); return; }
    updateClock(Math.max(0, pos));
    for (const e of P.engines) {
      if (e.plain || !e.lines?.length) continue;
      const time = pos + (e.offset || 0);
      if (time >= e.nextWake || e.find(time) !== e.index) { sync(); break; }
    }
  }

  // An idle Pear mixer can be available before the first Windows song.
  const systemVolume = song => (song?.pearVolume ?? song?.isPear) === false;

  // ---- messages ----
  // These covers stay small even at 200% DPI. Keep full artwork for large views.
  const compactArt = /\/(island|strip|toast|caption|menu)\.html$/i.test(location.pathname);
  flow.on('song', m => {
    if (compactArt && m.smallArt) m = { ...m, art: m.smallArt };
    const prev = P.song;
    const changed = !prev || prev.playback !== m.playback || prev.title !== m.title || prev.artist !== m.artist;
    if (changed || !m.duration) cancelPreview();
    P.song = m;
    if (!prev || systemVolume(prev) !== systemVolume(m)) {
      document.body.classList.toggle('system-volume', systemVolume(m));
      clearTimeout(volSendTimer);
      volDragging = false;
      showLevel(P.volume);
      showMute();
    }
    document.querySelectorAll('.pdur').forEach(e => e.textContent = flow.time(m.duration));
    document.querySelectorAll('[data-play]').forEach(setPlayIcon);
    document.querySelectorAll('[data-like]').forEach(b => {
      b.disabled = !m.isPear;
      b.classList.toggle('off', !m.isPear);
    });
    if (changed) { P.liked = false; document.querySelectorAll('[data-like]').forEach(b => b.classList.remove('liked')); }
    fire('song', m, changed, prev);
    P.kick(changed || prev?.playing !== m.playing || prev?.duration !== m.duration);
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
    const prev = P.theme;
    P.theme = m;
    if (m.translation !== prev.translation || m.romanization !== prev.romanization)
      P.engines.forEach(e => e.setExtras(m.translation !== false, !!m.romanization));
    fire('theme', m, prev);
  });
  flow.on('modes', m => { P.modes = m; fire('modes', m); });
  P.modeKey = k => P.modes.modeKeys?.[k] ?? (flow.demo && !P.modes.modeKeys ? 'Ctrl+Alt+' + ('ABCD'.indexOf(k) + 1) : '');
  P.modeHint = () => {
    const keys = [...'ABCD'].map(P.modeKey);
    const prefix = keys[0].slice(0, -1);
    if (keys.every((key, i) => key === prefix + (i + 1))) return prefix + '1~4';
    const i = keys.findIndex(Boolean);
    return i < 0 ? '' : 'ABCD'[i] + ' · ' + keys[i];
  };
  P.muted = false;
  document.body.classList.add('volunknown');
  const showLevel = v => document.querySelectorAll('.vfill').forEach(f => f.style.transform = `scaleX(${(v ?? 0) / 100})`);
  const showMute = () => {
    const system = systemVolume(P.song);
    const muted = !system && P.muted;
    const label = system ? '시스템 음소거 전환' : muted ? '음소거 풀기' : '음소거';
    document.body.classList.toggle('muted', muted);
    document.querySelectorAll('[data-mute]').forEach(b => {
      b.innerHTML = flow.icon(muted ? 'volmute' : 'vol', +(b.dataset.size || 14), 2, label);
      b.ariaLabel = label;
    });
  };
  const page = location.pathname.split('/').pop().split('.')[0];
  const toggleMute = (key = false) => {
    if (!systemVolume(P.song)) { P.muted = !P.muted; showMute(); }
    flow.send('mute', key ? { page, key } : { page });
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
  flow.on('visible', m => {
    P.visible = m.value;
    document.body.classList.toggle('flow-visible', P.visible);
    if (!P.visible) cancelDrag?.();
    watchBars();
    fire('visible', m);
    P.kick(true);
  });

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
    P.kick(true);
  };

  // ---- controls ----
  function setPlayIcon(btn) {
    const size = +(btn.dataset.size || 16);
    const playing = !!P.song?.playing;
    btn.innerHTML = playing ? flow.icon('pause', size, 2.4, '일시정지') : flow.iconFilled('play', size, '재생');
    btn.setAttribute('aria-label', playing ? '일시정지' : '재생');
  }

  /** Wires every control inside `root`: [data-play] [data-prev] [data-next] [data-like] .seek .volbar. */
  P.bind = root => {
    root.querySelectorAll?.('button').forEach(b => b.addEventListener('mousedown', e => e.preventDefault()));
    root.querySelectorAll('[data-play]').forEach(b => { setPlayIcon(b); b.addEventListener('click', e => { e.stopPropagation(); flow.send('toggle'); }); });
    root.querySelectorAll('[data-prev]').forEach(b => { b.innerHTML = flow.icon('prev', +(b.dataset.size || 18), 2, '이전 곡'); b.ariaLabel = '이전 곡'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('prev'); }); });
    root.querySelectorAll('[data-next]').forEach(b => { b.innerHTML = flow.icon('next', +(b.dataset.size || 18), 2, '다음 곡'); b.ariaLabel = '다음 곡'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('next'); }); });
    root.querySelectorAll('[data-like]').forEach(b => { b.innerHTML = flow.icon('heart', +(b.dataset.size || 18), 2, '좋아요'); b.ariaLabel = '좋아요'; b.addEventListener('click', e => { e.stopPropagation(); flow.send('like'); }); });
    root.querySelectorAll('[data-mute]').forEach(b => b.addEventListener('click', e => { e.stopPropagation(); toggleMute(); }));
    showMute();
    root.querySelectorAll('.seek').forEach(bindSeek);
    root.querySelectorAll('.volbar').forEach(bindVolume);
  };

  // Drag along a bar: calls move(fraction) while dragging and end(fraction) on release.
  const dragBar = (bar, move, end, cancel) => {
    bar.addEventListener('mousedown', e => {
      if (e.button !== 0) return;
      e.preventDefault();
      e.stopPropagation();
      cancelDrag?.();
      const r = bar.getBoundingClientRect();
      const frac = x => Math.max(0, Math.min(1, (x - r.left) / r.width));
      bar.classList.add('dragging');
      move(frac(e.clientX), true, r);
      const mm = ev => move(frac(ev.clientX), false, r);
      const mu = ev => {
        window.removeEventListener('mousemove', mm, true);
        window.removeEventListener('mouseup', mu, true);
        window.removeEventListener('blur', mu);
        window.removeEventListener('pointercancel', mu);
        bar.classList.remove('dragging');
        cancelDrag = null;
        if (ev?.type === 'mouseup') end(frac(ev.clientX));
        else cancel();
        fire('barEnd');
      };
      cancelDrag = mu;
      window.addEventListener('mousemove', mm, true);
      window.addEventListener('mouseup', mu, true);
      window.addEventListener('blur', mu);
      window.addEventListener('pointercancel', mu);
    });
  };

  let previewFrame;
  function cancelPreview() {
    if (preview == null) return;
    cancelAnimationFrame(previewFrame);
    previewFrame = preview = null;
    flow.preview();
    updateClock(P.position(), true);
  }

  function bindSeek(bar) {
    dragBar(bar, (f, start, r) => {
      if (!P.song?.duration || (!start && preview == null)) return;
      preview = f;
      updateClock(P.position(), true);
      previewFrame ??= requestAnimationFrame(() => {
        previewFrame = null;
        const ms = preview * P.song.duration;
        flow.preview(r.left + preview * r.width, r.top, flow.time(ms), P.engines[0]?.previewAt(ms) || '');
      });
    }, f => {
      if (preview == null) return;
      cancelPreview();
      const s = P.song;
      const ms = f * s.duration;
      s.position = ms; s.at = Date.now();
      flow.send('seek', { ms });
      P.engines.forEach(e => { e.index = -2; });
      P.kick(true);
    }, cancelPreview);
  }

  let volDragging = false, volSendTimer = 0, lastVolumeSent = 0;
  function bindVolume(bar) {
    dragBar(bar, (f, start) => {
      if (systemVolume(P.song) || (!start && !volDragging)) return;
      volDragging = true;
      const v = Math.round(f * 100);
      showLevel(v);
      clearTimeout(volSendTimer);
      const send = () => {
        lastVolumeSent = performance.now();
        flow.send('volume', { page, value: v, live: true });
      };
      const wait = 40 - (performance.now() - lastVolumeSent);
      if (start || wait <= 0) send();
      else volSendTimer = setTimeout(send, wait);
    }, f => {
      if (!volDragging) return;
      volDragging = false;
      clearTimeout(volSendTimer);
      const v = Math.round(f * 100);
      P.volume = v;
      showLevel(v);
      flow.send('volume', { page, value: v });
    }, () => {
      clearTimeout(volSendTimer);
      volDragging = false;
      showLevel(P.volume);
    });
  }

  /**
   * Keys like the usual music apps, in screens that take the keyboard (main menu, lyrics window):
   * Space = play/pause, ←/→ = 5 s back/forward, Ctrl or Shift + ←/→ = previous/next song,
   * ↑/↓ = volume ±5, L = like, M = mute.
   */
  P.enableKeys = (when = () => true) => {
    P.keysEnabled = true;
    // Mouse playback controls leave Space on the player. A tabbed-to button
    // still owns Space and receives its normal keyboard click.
    document.addEventListener('click', e => {
      const button = e.target.closest?.('button');
      if (e.detail && button === document.activeElement && !button.closest('.pc-buttons, [data-pear]')) button.blur();
    }, true);
    document.addEventListener('keydown', e => {
      if (!when() || e.target.closest?.('.pc-buttons, [data-pear], .opop, input, textarea, [contenteditable="true"]') || e.altKey || e.metaKey) return;
      const k = e.key;
      if ((k === ' ' || k === 'Spacebar') && e.target.closest?.('button, select, [role="button"]')) return;
      let done = true;
      if (k === ' ' || k === 'Spacebar') { if (!e.repeat) flow.send('toggle'); }
      else if (k === 'ArrowLeft') { if (e.ctrlKey || e.shiftKey) { if (!e.repeat) flow.send('prev'); } else P.seekTo(P.position() - 5000); }
      else if (k === 'ArrowRight') { if (e.ctrlKey || e.shiftKey) { if (!e.repeat) flow.send('next'); } else P.seekTo(P.position() + 5000); }
      else if (k === 'ArrowUp' && !e.ctrlKey) P.volumeBy(5);
      else if (k === 'ArrowDown' && !e.ctrlKey) P.volumeBy(-5);
      else if (e.code === 'KeyL' && P.song?.isPear && !e.ctrlKey && !e.repeat) flow.send('like');
      else if (e.code === 'KeyM' && !e.ctrlKey && !e.repeat) toggleMute(true);
      else done = false;
      if (done) e.preventDefault();
    }, true);
  };

  P.volumeBy = d => {
    // Flow counts the step from its own value (a screen may have been asleep and missed a change); this only
    // moves the bar at once, Flow's answer follows.
    if (!systemVolume(P.song) && P.volume != null) {
      P.volume = Math.max(0, Math.min(100, Math.round(P.volume + d)));
      showLevel(P.volume);
    }
    flow.send('volumeStep', { page, d });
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
    let timer;
    const schedule = () => {
      clearTimeout(timer);
      if (!P.visible || (P.theme?.appearance || 'auto').toLowerCase() !== 'auto') return;
      const now = new Date(), boundary = new Date(now);
      const h = now.getHours();
      boundary.setHours(h < 7 ? 7 : h < 19 ? 19 : 31, 0, 0, 0);
      timer = setTimeout(() => { apply(); schedule(); }, boundary - now);
    };
    P.on('visible', () => { apply(); schedule(); });
    P.on('theme', schedule);
    schedule();
    apply();
  };

  // ---- grab areas ----
  // The time labels can gain or lose a digit without resizing the window.
  // Watch those labels, not the animated or user-resized track itself.
  P.watchSeekLabels = report => {
    const observer = new ResizeObserver(() => { if (P.visible) report(); });
    document.querySelectorAll('.pcur, .pdur').forEach(el => observer.observe(el));
  };

  // WM_NCHITTEST runs before the browser sees the press. Include the hit
  // surfaces outside the layout box, even before the first hover.
  function hitRect(el) {
    const r = el.getBoundingClientRect();
    const grow = (parseFloat(getComputedStyle(el).getPropertyValue('--hover-scale')) - 1) / 2 || 0;
    let x = grow * r.width, y = grow * r.height;
    if (el.matches('.seek, .volbar')) {
      // The track grows by 1 px on each side on hover. Keep the full pseudo-element too.
      const pad = -parseFloat(getComputedStyle(el, '::before').top);
      y = (pad + Math.max(0, (6 - el.offsetHeight) / 2)) * (el.currentCSSZoom || 1);
    } else if (el.matches('.slider')) {
      x = 9; // 14 px knob, scaled to 115% at the endpoints
    }
    const left = Math.floor(r.left - x), top = Math.floor(r.top - y);
    return [left, top, Math.ceil(r.right + x) - left, Math.ceil(r.bottom + y) - top];
  }
  P.regions = (drag, nodrag) => {
    const rect = el => {
      if (Array.isArray(el)) return el; // partial title bars
      const r = el.getBoundingClientRect();
      return [r.left, r.top, r.width, r.height];
    };
    const shown = el => {
      if (Array.isArray(el)) return true;
      if (!el?.getClientRects().length) return false;
      const cs = getComputedStyle(el);
      return cs.visibility !== 'hidden' && cs.pointerEvents !== 'none';
    };
    const areas = drag.filter(shown).map(rect);
    flow.send('regions', { drag: areas, nodrag: areas.length ? nodrag.filter(shown).map(hitRect) : [] });
  };
})();
