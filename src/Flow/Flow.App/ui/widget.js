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
  $('menuBtn').innerHTML = flow.icon('dots', 14, 2.6, '메뉴');
  $('hideBtn').innerHTML = flow.icon('close', 12, 2.4, '숨기기');
  $('modesBtn').innerHTML = flow.icon('layers', 18, 2, '모드');
  $('volIcon').innerHTML = flow.icon('vol', 14, 2, '볼륨');
  P.bind(document);

  // ---------- lyrics ----------
  const small = P.addEngine(new flow.Lyrics($('lyrSmall'), { size: 14, before: 0, after: 0, dim: .9, above: [], below: [], align: 'top', gap: 4, minFit: 1, extra: false }));
  const full = P.addEngine(new flow.Lyrics($('lyrFull'), { size: 15, before: 0, after: 1, dim: .86, above: [.45], below: [.42], blur: [0], align: 'top', gap: 4, minFit: .78, extra: false }));
  const fullConfig = size => size === 'large'
    ? { size: 22, before: 2, after: 4, dim: .8, above: [.5, .3], below: [.55, .4, .28, .16], blur: [0, .5, 1, 1.5], align: 'center', centerAt: .34, gap: 10, minFit: .62, extra: true }
    : { size: 15, before: 0, after: 1, dim: .86, above: [.45], below: [.42], blur: [0], align: 'top', gap: 4, minFit: .78, extra: false };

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
  const applyLook = () => {
    const sizeChanged = card.dataset.size !== look.size;
    card.dataset.size = look.size;
    card.dataset.style = look.style;
    card.classList.toggle('modeC', !!look.modeC);
    document.body.classList.toggle('locked', !!look.locked);
    // 모서리 둥글기: px (0–40). 위젯 투명도: % see-through (0–80) → background alpha 1–.2
    card.style.setProperty('--user-r', Math.max(0, Math.min(40, look.radius ?? 26)) + 'px');
    card.style.setProperty('--bg-alpha', (1 - Math.max(0, Math.min(80, look.opacity ?? 15)) / 100).toFixed(3));
    if (sizeChanged) {
      expanded = false;
      card.classList.remove('expanded');
      full.configure(fullConfig(look.size));
      setTimeout(() => { full.relayout(); small.relayout(); P.sync(); reportRegions(); }, 360);
    }
    reportRegions();
  };
  flow.on('look', m => { look = { ...look, ...m }; applyLook(); });

  // ---------- small size opens on hover ----------
  let expanded = false, collapseTimer = 0;
  const canExpand = () => look.size === 'small' && !look.modeC;
  flow.on('expanded', () => {
    // The window has grown; now animate the card open.
    if (!expanded) return;
    card.classList.add('expanded');
    full.relayout();
    P.sync();
    setTimeout(reportRegions, 360);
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
  const bindEdge = (el, axis) => el.addEventListener('mousedown', e => {
    if (e.button !== 0 || look.locked || look.modeC) return;
    e.preventDefault();
    e.stopPropagation();
    const start = axis === 'y' ? e.clientY : e.clientX;
    let done = false;
    el.classList.add('active');
    const mm = ev => {
      if (done) return;
      const d = start - (axis === 'y' ? ev.clientY : ev.clientX);
      if (Math.abs(d) >= 36) { done = true; flow.send('resize', { dir: d > 0 ? 1 : -1 }); }
    };
    const mu = () => { el.classList.remove('active'); window.removeEventListener('mousemove', mm, true); window.removeEventListener('mouseup', mu, true); };
    window.addEventListener('mousemove', mm, true);
    window.addEventListener('mouseup', mu, true);
  });
  bindEdge($('edgeTop'), 'y');
  bindEdge($('edgeLeft'), 'x');

  // ---------- show / hide motion ----------
  let first = true;
  const restart = cls => { card.classList.remove('intro', 'showing', 'hiding'); void card.offsetWidth; card.classList.add(cls); };
  flow.on('visible', m => {
    if (!m.value) { restart('hiding'); return; }
    card.classList.add('ready');
    if (first) { first = false; restart(m.intro ? 'intro' : 'showing'); }
    else if (m.animate) restart('showing');
    setTimeout(() => { full.relayout(); small.relayout(); P.sync(); reportRegions(); }, 30);
  });
  flow.on('intro', () => { card.classList.add('ready'); first = false; restart('intro'); });
  card.addEventListener('animationend', e => { if (e.target === card) card.classList.remove('intro', 'showing'); });

  // ---------- grab areas ----------
  function reportRegions() {
    const buttons = [...document.querySelectorAll('button, .seek, .volbar, .cover, .edge, .lyr-hit')];
    const drag = look.locked || look.modeC ? [] : [card, $('grip')];
    P.regions(drag, look.locked ? [card, $('bartop')] : [...buttons, $('bartop')]);
  }
  window.addEventListener('resize', () => { full.relayout(); small.relayout(); reportRegions(); });

  // For the tour: where things are.
  flow.on('reportRects', () => flow.send('rects', {
    card: rectOf(card), cover: rectOf(card.querySelector(look.size === 'small' && !expanded ? '#coverSmall' : '#cover')),
    modes: rectOf($('modesBtn')), edge: rectOf($('edgeTop')), volume: rectOf($('vol')),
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
      if (type === 'resize') { const order = ['small', 'normal', 'large']; const i = Math.max(0, Math.min(2, order.indexOf(look.size) + d.dir)); flow.emit({ type: 'look', size: order[i] }); }
      if (type === 'expand' && d.on) flow.emit({ type: 'expanded', value: true });
      window.__sent = window.__sent || [];
      window.__sent.push({ type, ...d });
    };
    const q = new URLSearchParams(location.search);
    flow.emit({ type: 'theme', mood: 'album', translation: true });
    flow.emit({ type: 'look', size: q.get('size') || 'normal', style: q.get('style') || 'cover' });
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
