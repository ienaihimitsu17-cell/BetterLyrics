// Widget: the card in the corner. Song, lyrics and controls come from player.js; this file handles the look,
// the hover bar, edge sizing, the small size opening on hover, and telling Flow where the grab areas are.
(() => {
  const $ = id => document.getElementById(id);
  const card = $('card');
  const P = flow.player;
  let look = { size: 'normal', style: 'cover', locked: false, modeC: false, blur: 60, opacity: 15, radius: 26, mood: 'album' };

  // ---------- background (cover style uses the mood layers) ----------
  flow.mood($('bg'), { blurScale: .7 });

  // ---------- icons ----------
  $('homeBtn').innerHTML = flow.icon('home', 12, 2.4, '메인 메뉴') + '메인 메뉴';
  $('panelBtn').innerHTML = flow.icon('layers', 12, 2.4, '음악 패널') + '음악';
  $('menuBtn').innerHTML = flow.icon('dots', 14, 2.6, '메뉴');
  $('hideBtn').innerHTML = flow.icon('close', 12, 2.4, '숨기기');
  $('modesBtn').innerHTML = flow.icon('layers', 18, 2, '모드');
  P.bind(document);
  P.enableKeys(); // after a click on the widget: Space, arrows, M, L

  // 다음 곡 (Flow sends it about 10 s before the end of a song)
  let upT = 0;
  flow.on('upnext', m => {
    $('unT').textContent = [m.title, m.artist].filter(Boolean).join(' · ');
    $('unCv').style.backgroundImage = m.image ? `url("${String(m.image).replace(/"/g, '%22')}")` : '';
    $('upnext').classList.add('on'); clearTimeout(upT); upT = setTimeout(() => $('upnext').classList.remove('on'), 6000);
  });

  // ---------- lyrics ----------
  // Lyrics size follows the card: measured from the room the lyrics get, times 설정 → 화면 → 글자 크기.
  const TEXT = { small: .88, normal: 1, large: 1.14 };
  const small = P.addEngine(new flow.Lyrics($('lyrSmall'), { size: 14, before: 0, after: 0, dim: .9, above: [], below: [], align: 'top', gap: 4, minFit: 1, extra: false, seek: true }));
  const full = P.addEngine(new flow.Lyrics($('lyrFull'), { size: 18, before: 0, after: 1, dim: .86, above: [.45], below: [.42], blur: [0], align: 'top', gap: 4, minFit: .78, extra: false, seek: true }));
  let lastFit = '';
  const fitLyrics = () => {
    const f = TEXT[P.theme?.textSize] || 1;
    const sh = $('lyrSmall').clientHeight || 22;
    const smallCfg = { size: Math.max(12, Math.min(Math.round(14 * f), Math.floor(sh / 1.32))) };
    const h = $('lyrFull').clientHeight, wpx = $('lyrFull').clientWidth || 360;
    let fullCfg;
    if (card.dataset.size === 'large' && !expanded) {
      const size = Math.round(Math.max(20, Math.min(34, h / 10.5, wpx / 13)) * f);
      fullCfg = { size, before: 2, after: 4, dim: .8, above: [.5, .3], below: [.55, .4, .28, .16], blur: [0, .5, 1, 1.5], align: 'center', centerAt: .34, gap: Math.round(size * .45), minFit: .62, extra: true, wrap: true, scroll: true };
    } else {
      // current line + the next one, as big as the space allows
      const size = Math.round(Math.max(14, Math.min(26, (h - 4) / 2.42, wpx / 16)) * f);
      const two = size * 1.3 * 1.86 + 4 <= h + 1;
      fullCfg = two
        ? { size, before: 0, after: 1, dim: .86, above: [.45], below: [.42], blur: [0], align: 'top', gap: 4, minFit: .78, extra: false, wrap: size * 1.3 * 2.8 + 4 <= h + 1, scroll: true }
        : { size: Math.min(size, Math.floor(h / 1.32)), before: 0, after: 0, dim: .86, above: [], below: [], align: 'center', centerAt: .5, gap: 4, minFit: .72, extra: false };
    }
    if (!h) return;
    const key = JSON.stringify([smallCfg, fullCfg]);
    if (key === lastFit) { full.relayout(); small.relayout(); return; }
    lastFit = key;
    small.configure(smallCfg);
    full.configure(fullCfg);
    P.sync();
  };
  P.on('theme', () => setTimeout(fitLyrics, 0));

  // ---------- song ----------
  P.on('song', (m, changed) => {
    flow.applyPalette(card, m.palette);
    const bgImage = m.art ? `url("${m.art.replace(/"/g, '%22')}")` : '';
    document.querySelectorAll('.cover').forEach(c => c.style.backgroundImage = bgImage);
    $('title').textContent = m.title || '재생 중인 곡 없음';
    $('artist').textContent = m.artist || '';
    $('subSmall').textContent = [m.title, m.artist].filter(Boolean).join(' · ') || '재생 중인 곡 없음';
    if (changed) setTimeout(reportRegions, 50);
  });

  // ---------- look ----------
  const setCard = (w, h) => {
    card.style.setProperty('--cw', w + 'px');
    card.style.setProperty('--ch', h + 'px');
    card.dataset.size = h <= 110 ? 'small' : h >= 380 ? 'large' : 'normal';
  };
  const applyLook = () => {
    const sizeChanged = card.dataset.size !== look.size || card.style.getPropertyValue('--cw') !== look.w + 'px' || card.style.getPropertyValue('--ch') !== look.h + 'px';
    if (look.w && look.h && !sizing) setCard(look.w, look.h);
    else card.dataset.size = look.size;
    card.dataset.style = look.style;
    card.classList.toggle('modeC', !!look.modeC);
    document.body.classList.toggle('locked', !!look.locked);
    // 모서리 둥글기: px (0–40). 위젯 투명도: % see-through (0–80) → background alpha 1–.2
    card.style.setProperty('--user-r', Math.max(0, Math.min(40, look.radius ?? 26)) + 'px');
    card.style.setProperty('--bg-alpha', (1 - Math.max(0, Math.min(80, look.opacity ?? 15)) / 100).toFixed(3));
    if (sizeChanged) {
      expanded = false;
      card.classList.remove('expanded');
      holdFullShape(450);
      setTimeout(() => { fitLyrics(); reportRegions(); }, 360);
    } else setTimeout(fitLyrics, 0);
    reportRegions();
  };
  flow.on('look', m => { look = { ...look, ...m }; applyLook(); });

  // ---------- small size opens on hover ----------
  let expanded = false, collapseTimer = 0;
  const canExpand = () => card.dataset.size === 'small' && !look.modeC;
  flow.on('expanded', () => {
    // The window has grown; now animate the card open.
    if (!expanded) return;
    card.classList.add('expanded');
    setTimeout(() => { fitLyrics(); reportRegions(); }, 360);
  });

  // ---------- hover bar ----------
  let hoverTimer = 0;
  const setHover = on => {
    clearTimeout(hoverTimer);
    if (on) document.body.classList.add('hover');
    else hoverTimer = setTimeout(() => document.body.classList.remove('hover'), 380);
  };
  const scheduleCollapse = () => {
    if (!expanded) return;
    clearTimeout(collapseTimer);
    collapseTimer = setTimeout(() => {
      holdFullShape(500);
      expanded = false;
      card.classList.remove('expanded');
      // Shrink the window after the card's animation.
      setTimeout(() => { if (!expanded) { flow.send('expand', { on: false }); reportRegions(); } }, 340);
    }, 500);
  };
  document.addEventListener('mouseover', e => {
    const inside = !!e.target.closest('.card, .bar-top');
    setHover(inside);
    if (!inside) { scheduleCollapse(); return; }
    clearTimeout(collapseTimer);
    if (canExpand() && !expanded) { expanded = true; flow.send('expand', { on: true }); }
  });
  document.documentElement.addEventListener('mouseleave', () => { setHover(false); scheduleCollapse(); });

  $('homeBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('home'); });
  $('panelBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('cover'); });
  $('menuBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('menu'); });
  $('hideBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('hide'); });
  const rectOf = el => { const r = el.getBoundingClientRect(); return [r.left, r.top, r.width, r.height]; };
  $('modesBtn').addEventListener('click', e => { e.stopPropagation(); flow.send('modes', { rect: rectOf($('modesBtn')) }); });
  document.querySelectorAll('.cover').forEach(c => c.addEventListener('click', e => { e.stopPropagation(); flow.send('cover'); }));
  // Right-click on the lyrics: 가사 고치기.
  document.querySelectorAll('.lyr-hit').forEach(el => el.addEventListener('mouseup', e => {
    if (e.button === 2) { e.stopPropagation(); flow.send('fix', { rect: rectOf(el) }); }
  }));

  // ---------- edge sizing: drag up/left = bigger, down/right = smaller ----------
  // Edges: drag to resize (top = height, left = width, corner = both). Flow first makes the window as big as the
  // card may get, then the card follows the mouse here, frame by frame, with no window resizing in between.
  // A plain click on the top bar opens the menu.
  let sizing = null, area = { maxW: 1000, maxH: 900 };
  flow.on('sizeArea', m => { area = m; });
  const bindEdge = (el, mode) => el.addEventListener('mousedown', e => {
    if (e.button !== 0 || look.locked || look.modeC) return;
    e.preventDefault();
    e.stopPropagation();
    const r = card.getBoundingClientRect();
    sizing = { x: e.screenX, y: e.screenY, w: r.width, h: r.height, mode, moved: 0, cw: r.width, ch: r.height };
    el.classList.add('active');
    card.classList.add('sizing');
    flow.send('sizeStart');
    let frame = 0;
    const mm = ev => {
      const dx = sizing.x - ev.screenX, dy = sizing.y - ev.screenY;
      sizing.moved = Math.max(sizing.moved, Math.abs(dx), Math.abs(dy));
      if (sizing.moved < 4) return;
      let w = mode !== 'y' ? sizing.w + dx : sizing.w;
      let h = mode !== 'x' ? sizing.h + dy : sizing.h;
      // short cards switch to the one-row layout; in between it would not fit
      h = h < 150 ? 84 : Math.max(190, h);
      w = Math.max(h <= 110 ? 300 : 340, Math.min(area.maxW, w));
      h = Math.min(area.maxH, h);
      sizing.cw = Math.round(w); sizing.ch = Math.round(h);
      expanded = false;
      card.classList.remove('expanded');
      setCard(sizing.cw, sizing.ch);
      if (!frame) frame = requestAnimationFrame(() => { frame = 0; fitLyrics(); });
    };
    const mu = () => {
      el.classList.remove('active');
      window.removeEventListener('mousemove', mm, true);
      window.removeEventListener('mouseup', mu, true);
      const s = sizing;
      sizing = null;
      card.classList.remove('sizing');
      if (s.moved < 4) {
        flow.send('sizeEnd', { w: s.w, h: s.h });
        if (mode === 'y') flow.send('menu');
        return;
      }
      flow.send('sizeEnd', { w: s.cw, h: s.ch });
      setTimeout(() => { fitLyrics(); reportRegions(); }, 80);
    };
    window.addEventListener('mousemove', mm, true);
    window.addEventListener('mouseup', mu, true);
  });
  bindEdge($('edgeTop'), 'y');
  bindEdge($('edgeLeft'), 'x');
  bindEdge($('edgeCorner'), 'xy');

  // ---------- show / hide motion ----------
  let first = true;
  const restart = cls => { card.classList.remove('intro', 'showing', 'hiding'); void card.offsetWidth; card.classList.add(cls); holdFullShape(cls === 'intro' ? 1800 : 500); };
  flow.on('visible', m => {
    if (!m.value) { restart('hiding'); return; }
    card.classList.add('ready');
    if (first) { first = false; restart(m.intro ? 'intro' : 'showing'); }
    else if (m.animate) restart('showing');
    setTimeout(() => { fitLyrics(); reportRegions(); }, 30);
  });
  flow.on('intro', () => { card.classList.add('ready'); first = false; restart('intro'); });
  card.addEventListener('animationend', e => { if (e.target === card) card.classList.remove('intro', 'showing'); });

  // ---------- grab areas ----------
  // The window only takes clicks on the card (plus a little for its shadow) and on the hover bar; the transparent
  // margin lets clicks through to what is below. While the card moves or grows the whole window counts.
  let shapeFull = 0;
  const holdFullShape = ms => { shapeFull = Math.max(shapeFull, Date.now() + ms); sendShape(); setTimeout(sendShape, ms + 30); };
  function sendShape() {
    if (sizing || Date.now() < shapeFull) { flow.send('shape', { rects: null }); return; }
    const c = card.getBoundingClientRect(), m = 10;
    const r = parseFloat(getComputedStyle(card).borderTopLeftRadius) || 20;
    const rects = [[c.left - m, c.top - m, c.width + 2 * m, c.height + 2 * m, r + m]];
    if (document.body.classList.contains('hover')) { const b = $('bartop').getBoundingClientRect(); rects.push([b.left - 4, b.top - 4, b.width + 8, b.height + 30, 14]); }
    flow.send('shape', { rects });
  }
  new MutationObserver(() => sendShape()).observe(document.body, { attributes: true, attributeFilter: ['class'] });

  function reportRegions() {
    sendShape();
    const buttons = [...document.querySelectorAll('button, .seek, .volbar, .cover, .edge, .lyr-hit')];
    const drag = look.locked || look.modeC ? [] : [card];
    P.regions(drag, look.locked ? [card, $('bartop')] : [...buttons, $('bartop')]);
  }
  window.addEventListener('resize', () => { fitLyrics(); reportRegions(); });

  // For the tour: where things are.
  flow.on('reportRects', () => flow.send('rects', {
    card: rectOf(card), cover: rectOf(card.querySelector(card.dataset.size === 'small' && !expanded ? '#coverSmall' : '#cover')),
    modes: rectOf($('modesBtn')), edge: rectOf($('edgeTop')), volume: rectOf($('vol')),
    lyrics: rectOf(card.dataset.size === 'small' && !expanded ? $('lyrSmall') : $('lyrFull')),
  }));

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
      if (type === 'sizeEnd') flow.emit({ type: 'look', w: d.w, h: d.h, size: d.h <= 110 ? 'small' : d.h >= 380 ? 'large' : 'normal' });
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
