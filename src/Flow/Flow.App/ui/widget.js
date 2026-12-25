// Widget: the card in the corner. Song, lyrics and controls come from player.js; this file handles the look,
// the hover bar, edge sizing, the small size opening on hover, and telling Flow where the grab areas are.
(() => {
  const $ = id => document.getElementById(id);
  const card = $('card'), bar = $('bartop');
  const pad = parseFloat(getComputedStyle(card).bottom);
  const barHeight = h => { bar.style.bottom = (pad + h + 4) + 'px'; };
  const P = flow.player;
  let look = { size: 'normal', style: 'cover', locked: false, modeC: false, blur: 60, opacity: 15, radius: 26, mood: 'album' };

  // ---------- background (cover style uses the mood layers) ----------
  flow.mood($('bg'), { blurScale: .7 });

  // ---------- icons ----------
  $('homeBtn').innerHTML = flow.icon('home', 12, 2.4, '메인 메뉴') + '메인 메뉴';
  $('panelBtn').innerHTML = flow.icon('search', 12, 2.4, '음악 창') + '음악';
  $('panBtn2').innerHTML = flow.icon('search', 15, 2.2, '음악 창');
  $('menuBtn').innerHTML = flow.icon('dots', 14, 2.6, '메뉴');
  $('hideBtn').innerHTML = flow.icon('close', 12, 2.4, '숨기기');
  $('modesBtn').innerHTML = flow.icon('layers', 18, 2, '모드');
  P.bind(document);
  P.enableKeys(); // after a click on the widget: Space, arrows, M, L

  // 다음 곡 (Flow sends it about 10 s before the end of a song)
  let upT = 0;
  flow.on('clearNext', () => document.getElementById('upnext').classList.remove('on'));
  flow.on('upnext', m => {
    $('unT').textContent = [m.title, m.artist].filter(Boolean).join(' · ');
    $('unCv').style.backgroundImage = m.image ? `url("${String(m.image).replace(/"/g, '%22')}")` : '';
    $('upnext').classList.add('on'); clearTimeout(upT); upT = setTimeout(() => $('upnext').classList.remove('on'), m.ms ?? 6000);
  });

  // ---------- lyrics ----------
  // Lyrics size follows the card: measured from the room the lyrics get, times 설정 → 화면 → 글자 크기.
  const TEXT = { small: .88, normal: 1, large: 1.14 };
  // Anchor the same stack to either layout. Reparenting it would reflow every word.
  const stack = $('lyrFull');
  const anchored = CSS.supports('position-anchor', '--full') && CSS.supports('height', 'anchor-size(height)');
  const single = { size: 14, before: 0, after: 0, dim: .9, above: [], below: [], blur: [], align: 'top', centerAt: .5, gap: 4, minFit: 1, extra: false, wrap: false, scroll: false, seek: true };
  const lyrics = P.addEngine(new flow.Lyrics(stack, single));
  const fitLyrics = (preview = false) => {
    if (sizing && !preview) return;
    const compact = card.dataset.size === 'small' && !card.classList.contains('expanded');
    if (!anchored) { // older WebView2
      const slot = compact ? $('lyrSmall') : card.querySelector('.full .lyr');
      let x = 0, y = 0;
      for (let el = slot; el && el !== card; el = el.offsetParent) { x += el.offsetLeft; y += el.offsetTop; }
      Object.assign(stack.style, { left: x + 'px', top: y + 'px', width: slot.offsetWidth + 'px', height: slot.offsetHeight + 'px' });
    }
    const f = TEXT[P.theme?.textSize] || 1;
    const h = stack.clientHeight, w = stack.clientWidth;
    if (!h || !w) return;
    let cfg;
    if (compact) {
      cfg = { ...single, size: Math.max(12, Math.min(Math.round(14 * f), Math.floor(h / 1.32))) };
    } else if (card.dataset.size === 'large') {
      const size = Math.round(Math.max(20, Math.min(34, h / 10.5, w / 13)) * f);
      cfg = { ...single, size, before: 2, after: 4, dim: .8, above: [.5, .3], below: [.55, .4, .28, .16], blur: [0, .5, 1, 1.5], align: 'center', centerAt: .34, gap: Math.round(size * .45), minFit: .62, extra: true, wrap: true, scroll: true };
    } else {
      const size = Math.round(Math.max(14, Math.min(26, (h - 4) / 2.42, w / 16)) * f);
      const two = size * 1.3 * 1.86 + 4 <= h + 1;
      cfg = two
        ? { ...single, size, after: 1, dim: .86, below: [.42], minFit: .78, wrap: size * 1.3 * 2.8 + 4 <= h + 1, scroll: true }
        : { ...single, size: Math.max(1, Math.min(size, Math.floor(h / 1.32))), dim: .86, align: 'center', minFit: .72 };
    }
    if (preview) {
      // Crossing a breakpoint must not rebuild rows while the pointer is down.
      const { extra, wrap, scroll, ...geometry } = cfg;
      lyrics.configure(geometry, true);
    } else lyrics.configure(cfg);
  };
  P.on('theme', (t, prev) => { if (t.textSize !== prev.textSize) fitLyrics(); });

  // ---------- song ----------
  P.on('song', (m, changed, prev) => {
    flow.applyPalette(card, m.palette);
    const bgImage = m.art ? `url("${m.art.replace(/"/g, '%22')}")` : '';
    document.querySelectorAll('.cover').forEach(c => c.style.backgroundImage = bgImage);
    $('title').textContent = m.title || '재생 중인 곡 없음';
    $('artist').textContent = m.artist || '';
    $('subSmall').textContent = [m.title, m.artist].filter(Boolean).join(' · ') || '재생 중인 곡 없음';
    if (changed) $('upnext').classList.remove('on');
    if (changed || (m.pearVolume ?? m.isPear) !== (prev?.pearVolume ?? prev?.isPear)) requestAnimationFrame(reportRegions);
  });

  // ---------- look ----------
  const setCard = (w, h, size = h <= 110 ? 'small' : h >= 380 ? 'large' : 'normal') => {
    card.style.setProperty('--cw', w + 'px');
    card.style.setProperty('--ch', h + 'px');
    barHeight(expanded ? Math.min(236, area.maxH) : h);
    if (card.dataset.size !== size) card.dataset.size = size;
  };
  const applyLook = () => {
    if (sizing) return;
    const sizeChanged = card.dataset.size !== look.size || card.style.getPropertyValue('--cw') !== look.w + 'px' || card.style.getPropertyValue('--ch') !== look.h + 'px';
    if (sizeChanged) {
      holdShape(look.w || 400, look.h || 236, 380);
      clearTimeout(collapseTimer);
      expanded = false;
      card.classList.remove('expanded');
    }
    if (look.w && look.h) setCard(look.w, look.h);
    else card.dataset.size = look.size;
    card.dataset.style = look.style;
    card.classList.toggle('modeC', !!look.modeC);
    document.body.classList.toggle('locked', !!look.locked);
    // 모서리 둥글기: px (0–40). 위젯 투명도: % see-through (0–80) → background alpha 1–.2
    card.style.setProperty('--user-r', Math.max(0, Math.min(40, look.radius ?? 26)) + 'px');
    card.style.setProperty('--bg-alpha', (1 - Math.max(0, Math.min(80, look.opacity ?? 15)) / 100).toFixed(3));
    fitLyrics();
    reportRegions();
  };
  flow.on('look', m => { look = { ...look, ...m }; applyLook(); });

  // ---------- small size opens on hover ----------
  let expanded = false, collapseTimer = 0;
  const canExpand = () => !sizing && card.dataset.size === 'small';
  flow.on('expanded', () => {
    if (!expanded || sizing) return;
    const h = Math.min(236, area.maxH);
    holdShape(Math.min(400, area.maxW), h, 380);
    card.classList.add('expanded');
    barHeight(h);
    fitLyrics();
  });

  // ---------- hover bar ----------
  let hoverTimer = 0, barFading = false;
  const setHover = on => {
    clearTimeout(hoverTimer);
    if (on) {
      barFading = false;
      document.body.classList.add('hover');
    } else hoverTimer = setTimeout(() => {
      if (bar.querySelector(':focus-visible')) return;
      barFading = document.body.classList.contains('hover');
      document.body.classList.remove('hover');
      hoverTimer = setTimeout(() => { barFading = false; sendShape(); }, 240);
    }, 380);
  };
  // The native shape must include the toolbar when reached by Tab, too.
  bar.addEventListener('focusin', e => { if (e.target.matches(':focus-visible')) setHover(true); });
  bar.addEventListener('focusout', () => {
    if (!bar.matches(':hover') && !card.matches(':hover')) setHover(false);
  });
  const scheduleCollapse = () => {
    if (!expanded || sizing) return;
    clearTimeout(collapseTimer);
    collapseTimer = setTimeout(() => {
      if (card.querySelector('.bar.dragging')) return;
      holdShape(look.w, look.h, 380);
      expanded = false;
      card.classList.remove('expanded');
      barHeight(look.h);
      flow.send('expand', { on: false });
      fitLyrics();
    }, 500);
  };
  document.addEventListener('mouseover', e => {
    const inside = !!e.target.closest('.card, .bar-top');
    setHover(inside);
    if (!inside) { scheduleCollapse(); return; }
    clearTimeout(collapseTimer);
    if (canExpand() && !expanded) { expanded = true; flow.send('expand', { on: true }); }
  });
  P.on('barEnd', () => { if (!card.matches(':hover')) scheduleCollapse(); });
  document.documentElement.addEventListener('mouseleave', () => { setHover(false); scheduleCollapse(); });

  $('homeBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('home'); });
  $('panelBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('cover'); });
  $('panBtn2').addEventListener('click', e => { e.stopPropagation(); flow.send('cover'); });
  $('menuBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('menu'); });
  $('hideBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('hide'); });
  const rectOf = el => { const r = el.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; };
  $('modesBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('modes', { rect: rectOf($('modesBtn')) }); });
  document.querySelectorAll('.cover').forEach(c => c.addEventListener('click', e => { e.stopPropagation(); flow.send('cover'); }));
  // Right-click on the lyrics: 가사 고치기.
  document.querySelectorAll('.lyr-hit').forEach(el => el.addEventListener('mouseup', e => {
    if (e.button === 2) { e.stopPropagation(); flow.send('fix', { rect: rectOf(el), ...P.fixSelection(e.target) }); }
  }));

  // ---------- edge sizing: drag up/left = bigger, down/right = smaller ----------
  // The native reserve already fits every drag target. Only the card and the bar move.
  // A plain click on the top bar opens the menu.
  let sizing = null, area = { maxW: 1100, maxH: 1000 };
  flow.on('sizeArea', m => {
    area = m;
    card.style.maxWidth = m.maxW + 'px';
    card.style.maxHeight = m.maxH + 'px';
    lastShape = ''; // native placement may have changed the DPI even at the same CSS size
    reportRegions();
  });
  flow.on('sizeCancel', () => sizing?.cancel());
  const bindEdge = (el, mode) => el.addEventListener('mousedown', e => {
    if (e.button !== 0 || sizing || look.locked || look.modeC) return;
    e.preventDefault();
    e.stopPropagation();
    const r = card.getBoundingClientRect();
    clearTimeout(collapseTimer);
    const wasExpanded = expanded, initialSize = card.dataset.size;
    const s = sizing = { x: e.screenX, y: e.screenY, w: r.width, h: r.height, moved: 0, cw: r.width, ch: r.height };
    clearTimeout(shapeTimer);
    envelope = null;
    lastShape = '';
    el.classList.add('active');
    card.classList.add('sizing');
    bar.classList.add('sizing');
    flow.send('sizeStart');
    let frame = 0, dx = 0, dy = 0;
    const draw = () => {
      frame = 0;
      // Keep the untouched axis of a saved size. Hover expansion is temporary, so
      // both dimensions must fit before it can become a custom size.
      const maxW = area.dragW ?? area.maxW, maxH = area.dragH ?? area.maxH;
      const fixedH = mode === 'x' && s.h === look.h;
      let h = fixedH ? s.h : Math.min(maxH, s.h + (mode === 'x' ? 0 : dy));
      // Leave a dead band around each boundary so a shaky pointer cannot flip the layout back and forth.
      const prev = expanded ? 'normal' : card.dataset.size;
      const compact = h < (prev === 'small' ? 162 : 138);
      const large = h >= (prev === 'large' ? 368 : 392);
      if (!fixedH) h = Math.min(maxH, compact ? 84 : Math.max(190, h));
      const w = mode === 'y' && s.w === look.w ? s.w :
        Math.min(maxW, Math.max(compact ? 300 : 340, s.w + (mode === 'y' ? 0 : dx)));
      s.cw = Math.round(w); s.ch = Math.round(h);
      if (expanded) { expanded = false; card.classList.remove('expanded'); }
      setCard(s.cw, s.ch, compact ? 'small' : large ? 'large' : 'normal');
      fitLyrics(true);
    };
    const mm = ev => {
      dx = s.x - ev.screenX; dy = s.y - ev.screenY;
      s.moved = Math.max(s.moved, Math.abs(dx), Math.abs(dy));
      if (s.moved >= 4 && !frame) frame = requestAnimationFrame(draw);
    };
    const mu = ev => {
      if (sizing !== s || (ev?.type === 'mouseup' && ev.button !== 0)) return;
      window.removeEventListener('mousemove', mm, true);
      window.removeEventListener('mouseup', mu, true);
      window.removeEventListener('blur', mu);
      window.removeEventListener('pointercancel', mu, true);
      window.removeEventListener('lostpointercapture', mu, true);
      const commit = ev?.type === 'mouseup';
      if (frame) { cancelAnimationFrame(frame); if (commit) draw(); }
      sizing = null;
      el.classList.remove('active');
      if (!commit) {
        expanded = wasExpanded;
        card.classList.toggle('expanded', expanded);
        setCard(s.w, s.h, initialSize);
      } else if (s.moved >= 4) setCard(s.cw, s.ch); // the saved height determines the final layout
      // Restore click-through before the potentially expensive final text reflow.
      sendShape();
      card.classList.remove('sizing');
      bar.classList.remove('sizing');
      flow.send('sizeEnd', { w: s.cw, h: s.ch, moved: commit && s.moved >= 4 });
      if (s.moved < 4 && mode === 'y' && ev?.type === 'mouseup') flow.send('menu');
      fitLyrics();
      reportRegions();
    };
    s.cancel = mu;
    window.addEventListener('mousemove', mm, true);
    window.addEventListener('mouseup', mu, true);
    window.addEventListener('blur', mu);
    window.addEventListener('pointercancel', mu, true);
    window.addEventListener('lostpointercapture', mu, true);
  });
  bindEdge($('edgeTop'), 'y');
  bindEdge($('edgeLeft'), 'x');
  bindEdge($('edgeCorner'), 'xy');

  // ---------- show / hide motion ----------
  let first = true;
  const animateCard = P.entrance(card, reportRegions);
  let entrance;
  const restart = cls => {
    holdShape(card.offsetWidth, card.offsetHeight, cls === 'intro' ? 740 : cls === 'showing' ? 420 : 250);
    entrance = animateCard(cls);
  };
  flow.on('visible', m => {
    if (!m.value) {
      sizing?.cancel();
      clearTimeout(collapseTimer);
      clearTimeout(hoverTimer);
      barFading = false;
      document.body.classList.remove('hover');
      restart('hiding');
      if (expanded) {
        expanded = false;
        card.classList.remove('expanded');
        barHeight(look.h);
        flow.send('expand', { on: false });
      }
      return;
    }
    card.classList.add('ready');
    if (first) { first = false; restart(m.intro ? 'intro' : 'showing'); }
    else if (m.animate) restart('showing');
    setTimeout(() => { fitLyrics(); reportRegions(); }, 30);
  });
  flow.on('intro', () => { card.classList.add('ready'); first = false; restart('intro'); });

  // ---------- grab areas ----------
  // SetWindowRgn clips drawing too. Cover both endpoints before a transition, including
  // the bar above the card and the downward travel of the show/hide animation.
  let envelope = null, shapeTimer = 0, lastShape = '';
  function holdShape(w, h, ms) {
    const until = Math.max(performance.now() + ms, envelope?.until || 0);
    envelope = {
      w: Math.max(w, card.offsetWidth, envelope?.w || 0),
      h: Math.max(h, card.offsetHeight, envelope?.h || 0), until,
    };
    sendShape();
    // The old card's caption would intercept controls sliding through it.
    P.regions([], []);
    clearTimeout(shapeTimer);
    shapeTimer = setTimeout(() => {
      envelope = null;
      fitLyrics();
      reportRegions();
    }, until - performance.now());
  }

  function sendShape() {
    if (sizing) return; // only the native host can verify capture and open the reserve
    const right = innerWidth - pad, bottom = innerHeight - pad;
    let rects;
    if (envelope) {
      const { w, h } = envelope;
      rects = [[right - w - 12, bottom - h - pad, w + 24, h + 2 * pad, 0]];
    } else {
      const w = card.offsetWidth, h = card.offsetHeight;
      const r = parseFloat(getComputedStyle(card).borderTopLeftRadius) || 0;
      rects = [[right - w - 10, bottom - h - 10, w + 20, h + 20, r + 10]];
      if (barFading || document.body.classList.contains('hover'))
        rects.push([bar.offsetLeft - 4, bar.offsetTop - 4, bar.offsetWidth + 8, bar.offsetHeight + 18, 14]);
    }
    const key = JSON.stringify([look.locked, look.modeC, rects]);
    if (key === lastShape) return;
    lastShape = key;
    flow.send('shape', { rects });
  }
  new MutationObserver(sendShape).observe(document.body, { attributes: true, attributeFilter: ['class'] });

  function reportRegions() {
    sendShape();
    if (envelope || sizing || card.classList.contains('intro')) return;
    const buttons = [...document.querySelectorAll('button, .seek, .volbar, .cover, .edge, .lyr-hit')];
    const drag = look.locked || look.modeC ? [] : [card];
    P.regions(drag, look.locked ? [card, $('bartop')] : [...buttons, $('bartop')]);
  }
  P.watchSeekLabels(reportRegions);
  window.addEventListener('resize', () => { if (!sizing) { fitLyrics(); reportRegions(); } });

  // For the tour: where things are.
  flow.on('reportRects', async m => {
    // Measure after the real entrance and any preset transition, including a cold renderer.
    await document.fonts.ready;
    await new Promise(requestAnimationFrame);
    await Promise.allSettled([entrance, ...card.getAnimations().map(a => a.finished)]);
    if (!P.visible) return;
    flow.send('rects', {
      request: m.request, card: rectOf(card),
      cover: rectOf(card.querySelector(card.dataset.size === 'small' && !expanded ? '#coverSmall' : '#cover')),
      modes: rectOf($('modesBtn')), edge: rectOf($('edgeTop')), volume: rectOf($('vol')),
      lyrics: rectOf(stack), search: card.dataset.size === 'small' && !expanded ? null : rectOf($('panBtn2')),
    });
  });

  applyLook();

  // ---------- demo (opened in a browser) ----------
  if (flow.demo) {
    card.classList.add('ready');
    document.body.style.background = '#3a3f4a';
    flow.demoCommand = (type, d) => {
      const s = P.song;
      if (type === 'toggle') flow.emit({ type: 'song', ...s, position: P.position(), at: Date.now(), playing: !s.playing });
      if (type === 'seek') flow.emit({ type: 'song', ...s, position: d.ms, at: Date.now() });
      if (type === 'volume' && !d.live) flow.emit({ type: 'volume', value: d.value });
      if (type === 'like') flow.emit({ type: 'liked', value: !P.liked });
      if (type === 'expand' && d.on) flow.emit({ type: 'expanded', value: true });
      if (type === 'sizeEnd' && d.moved) flow.emit({ type: 'look', w: d.w, h: d.h, size: d.h <= 110 ? 'small' : d.h >= 380 ? 'large' : 'normal' });
      window.__sent = window.__sent || [];
      window.__sent.push({ type, ...d });
    };
    const q = new URLSearchParams(location.search);
    flow.emit({ type: 'theme', mood: 'album', translation: true });
    const preset = { small: [340, 84], normal: [400, 236], large: [420, 520] }[q.get('size') || 'normal'];
    flow.emit({ type: 'look', size: q.get('size') || 'normal', w: preset[0], h: preset[1], style: q.get('style') || 'cover' });
    flow.emit({ type: 'song', title: '밤양갱', artist: '비비 (BIBI)', duration: 146000, position: 20000, at: Date.now(), playing: true, isPear: true, palette: ['#E2553F', '#A83273', '#4A2384'] });
    flow.emit({ type: 'volume', value: 60 });
    flow.emit({ type: 'lyrics', status: 'ok', synced: true, lines: [
      { t: 15000, e: 19000, text: '떠나는 길에 니가 내게 말했지' },
      { t: 19000, e: 23000, text: '너는 바라는 게 너무나 많아' },
      { t: 23000, e: 27000, text: '잠깐 내 얘기 좀 들어볼래', tr: 'Just listen to me for a second' },
      { t: 27000, e: 31000, text: '달디달고 달디달고 달디단 밤양갱' },
      { t: 31000, e: 35000, text: '내가 먹고 싶었던 건' },
    ] });
  }
})();
