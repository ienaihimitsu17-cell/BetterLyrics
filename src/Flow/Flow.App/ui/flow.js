// Flow page bridge: messages from Flow arrive through flow.on(type, fn); flow.send(type, data) answers.
// Opened in a normal browser (no WebView2), a page plays a built-in demo so it can be checked by eye.
(() => {
  const handlers = {};
  const host = window.chrome && window.chrome.webview;

  const flow = {
    on(type, fn) { (handlers[type] ||= []).push(fn); },
    send(type, data = {}) { if (host) host.postMessage({ type, ...data }); else flow.demoCommand?.(type, data); },
    emit(msg) { (handlers[msg.type] || []).forEach(fn => { try { fn(msg); } catch (e) { console.error(e); } }); },
    demo: !host,
  };
  window.flow = flow;
  if (host) host.addEventListener('message', e => flow.emit(e.data));

  flow.icons = {
    prev: '<path d="M19 5L9 12l10 7V5z"/><path d="M5 5v14"/>',
    pause: '<path d="M8 5v14M16 5v14"/>',
    play: '<path d="M7 4.5v15l12.5-7.5L7 4.5z"/>',
    next: '<path d="M5 5l10 7-10 7V5z"/><path d="M19 5v14"/>',
    vol: '<path d="M4 9v6h4l5 4V5L8 9H4z"/><path d="M16 9a4 4 0 0 1 0 6"/><path d="M18.5 6.5a8 8 0 0 1 0 11"/>',
    volmute: '<path d="M4 9v6h4l5 4V5L8 9H4z"/><path d="M16 9l5 6M21 9l-5 6"/>',
    heart: '<path d="M12 20s-7-4.5-7-10a4 4 0 0 1 7-2.6A4 4 0 0 1 19 10c0 5.5-7 10-7 10z"/>',
    layers: '<path d="M12 3l9 5-9 5-9-5 9-5z"/><path d="M3 13l9 5 9-5"/>',
    lock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
    unlock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 7.5-2"/>',
    pin: '<path d="M9 4h6l-1 6 4 4H6l4-4-1-6z"/><path d="M12 14v6"/>',
    music: '<path d="M9 18V5l11-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="17" cy="16" r="3"/>',
    dots: '<path d="M5 12h.01M12 12h.01M19 12h.01"/>',
    close: '<path d="M6 6l12 12M18 6L6 18"/>',
    search: '<circle cx="11" cy="11" r="7"/><path d="M20 20l-4-4"/>',
    gear: '<circle cx="12" cy="12" r="3"/><path d="M12 2v3M12 19v3M2 12h3M19 12h3M4.9 4.9l2.1 2.1M17 17l2.1 2.1M4.9 19.1L7 17M17 7l2.1-2.1"/>',
    min: '<path d="M5 12h14"/>',
    auto: '<path d="M4 12a8 8 0 0 1 14-5.3L20 9"/><path d="M20 4v5h-5"/><path d="M20 12a8 8 0 0 1-14 5.3L4 15"/><path d="M4 20v-5h5"/>',
    pen: '<path d="M4 20h4L19 9l-4-4L4 16v4z"/><path d="M13 7l4 4"/>',
    key: '<rect x="3" y="7" width="18" height="10" rx="2"/><path d="M7 11h.01M11 11h.01M15 11h.01M8 14h8"/>',
    compass: '<circle cx="12" cy="12" r="9"/><path d="M15.5 8.5l-2 5-5 2 2-5 5-2z"/>',
    brush: '<path d="M14 4l6 6-8 8H6v-6l8-8z"/><path d="M4 20h4"/>',
    chev: '<path d="M9 6l6 6-6 6"/>',
    check: '<path d="M5 12l5 5 9-10"/>',
    sliders: '<path d="M4 7h10M18 7h2M4 17h4M12 17h8"/><circle cx="16" cy="7" r="2"/><circle cx="10" cy="17" r="2"/>',
    monitor: '<rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8M12 16v4"/>',
    text: '<path d="M4 6h16M4 12h10M4 18h13"/>',
    link: '<path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1"/><path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1"/>',
    help: '<circle cx="12" cy="12" r="9"/><path d="M9.5 9a2.5 2.5 0 0 1 4.8 1c0 1.7-2.3 2-2.3 3.5M12 17h.01"/>',
    info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.5h.01"/>',
    mouse: '<rect x="7" y="3" width="10" height="18" rx="5"/><path d="M12 7v3"/>',
    refresh: '<path d="M4 12a8 8 0 0 1 14-5.3L20 9"/><path d="M20 4v5h-5"/>',
    minus: '<path d="M6 12h12"/>',
    plus: '<path d="M12 6v12M6 12h12"/>',
    drag: '<path d="M9 6h.01M15 6h.01M9 12h.01M15 12h.01M9 18h.01M15 18h.01"/>',
    shuffle: '<path d="M16 3h5v5"/><path d="M4 20L21 3"/><path d="M21 16v5h-5"/><path d="M15 15l6 6"/><path d="M4 4l5 5"/>',
    wave: '<path d="M3 12h2M7 8v8M11 5v14M15 9v6M19 7v10M21 12h0"/>',
    moon: '<path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z"/>',
    home: '<path d="M4 11l8-7 8 7"/><path d="M6 9.5V20h12V9.5"/><path d="M10 20v-5h4v5"/>',
    window: '<rect x="3" y="5" width="18" height="14" rx="2"/><path d="M3 9h18"/>',
    phone: '<rect x="6" y="2.5" width="12" height="19" rx="3"/><path d="M11 18.5h2"/>',
  };
  flow.icon = (name, size = 16, width = 2, label = name) =>
    `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="${width}" stroke-linecap="round" stroke-linejoin="round" role="img" aria-label="${label}">${flow.icons[name] || ''}</svg>`;
  flow.iconFilled = (name, size = 16, label = name) =>
    `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="currentColor" stroke="none" role="img" aria-label="${label}">${flow.icons[name] || ''}</svg>`;

  flow.time = ms => {
    if (!isFinite(ms) || ms < 0) ms = 0;
    const s = Math.floor(ms / 1000);
    return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
  };

  flow.esc = s => String(s ?? '').replace(/[&<>"']/g, ch => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch]));

  // Light tint of a colour (for buttons on the 앨범 색 card).
  flow.tint = (hex, f = .82) => {
    const n = parseInt(String(hex).replace('#', '').slice(0, 6), 16) || 0;
    const mix = v => Math.round(v + (255 - v) * f);
    return `rgb(${mix(n >> 16)}, ${mix((n >> 8) & 255)}, ${mix(n & 255)})`;
  };

  // Three colours from a cover image (demo pages only; in Flow the palette comes with the song).
  flow.palette = src => new Promise(resolve => {
    const fallback = ['#E2553F', '#A83273', '#4A2384'];
    if (!src) return resolve(fallback);
    const img = new Image();
    img.onload = () => {
      try {
        const c = document.createElement('canvas');
        c.width = c.height = 24;
        const g = c.getContext('2d', { willReadFrequently: true });
        g.drawImage(img, 0, 0, 24, 24);
        const d = g.getImageData(0, 0, 24, 24).data;
        const avg = (y0, y1) => { let r = 0, gg = 0, b = 0, n = 0; for (let y = y0; y < y1; y++) for (let x = 0; x < 24; x++) { const i = (y * 24 + x) * 4; r += d[i]; gg += d[i + 1]; b += d[i + 2]; n++; } return [r / n, gg / n, b / n].map(Math.round); };
        const hex = ([r, g2, b]) => '#' + [r, g2, b].map(v => v.toString(16).padStart(2, '0')).join('');
        const b3 = avg(16, 24).map(v => Math.round(v * .55));
        resolve([hex(avg(0, 8)), hex(avg(8, 16)), hex(b3)]);
      } catch { resolve(fallback); }
    };
    img.onerror = () => resolve(fallback);
    img.src = src;
  });

  // Apply the song's palette as --p0/--p1/--p2/--tint on an element.
  flow.applyPalette = (el, p) => {
    const [p0, p1, p2] = Array.isArray(p) && p.length === 3 ? p : ['#E2553F', '#A83273', '#4A2384'];
    el.style.setProperty('--p0', p0);
    el.style.setProperty('--p1', p1);
    el.style.setProperty('--p2', p2);
    el.style.setProperty('--tint', flow.tint(p0));
  };

  // Reserve windows can be much bigger than their visible, hit-tested shape.
  // Keep both the drag preview and delayed hints inside the actual card.
  let bubble, owner, timer, size;
  const dismiss = () => {
    clearTimeout(timer);
    owner = size = null;
    if (bubble) bubble.hidden = true;
  };
  flow.preview = (x, y, time, line) => {
    if (time == null) { dismiss(); return; }
    showBubble(x, y, y, line, time, true);
  };

  function showBubble(x, top, bottom, text, key, seeking) {
    if (!bubble) {
      bubble = document.createElement('div');
      bubble.className = 'flow-bubble';
      bubble.setAttribute('aria-hidden', 'true');
      bubble.innerHTML = '<span></span><kbd></kbd>';
      document.body.append(bubble);
    }
    const label = bubble.firstChild, chip = bubble.lastChild;
    if (!size || label.textContent !== text || chip.textContent !== key) {
      label.textContent = text;
      chip.textContent = key;
      bubble.classList.toggle('seeking', seeking);
      const card = document.querySelector('body > :is(#card,#isl,#slot,#win,#pan,#pop,#t)');
      bubble.classList.toggle('light-card', card?.dataset.style === 'minimal');
      const r = card?.getBoundingClientRect();
      const pad = r && r.height < 60 ? 3 : 10;
      const l = Math.max(0, r?.left ?? 0) + 12, t = Math.max(0, r?.top ?? 0) + pad;
      const right = Math.min(innerWidth, r?.right ?? innerWidth) - 12;
      const b = Math.min(innerHeight, r?.bottom ?? innerHeight) - pad;
      bubble.style.maxWidth = Math.max(0, Math.min(seeking ? 350 : 300, right - l)) + 'px';
      bubble.classList.toggle('compact', b - t < 34);
      bubble.hidden = false;
      const { width, height } = bubble.getBoundingClientRect();
      if (width > right - l || height > b - t) { dismiss(); return; }
      size = { l, t, right, b, width, height };
    }
    const { l, t, right, b, width, height } = size;
    const left = Math.max(l, Math.min(right - width, x - width / 2));
    const above = top - height - 10;
    const y = Math.max(t, Math.min(b - height, above >= t ? above : bottom + 10));
    bubble.style.transform = 'translate(' + Math.round(left) + 'px,' + Math.round(y) + 'px)';
  }

  let hints = true;
  flow.on('theme', m => {
    if (typeof m.hints === 'boolean') hints = m.hints;
    if (!hints && owner) dismiss();
  });
  // Keep an alert in the invoking WebView. The top layer makes the rest of
  // the document inert, and the host temporarily removes caption hit tests.
  let cancelPrompt;
  flow.on('cancelPrompt', () => cancelPrompt?.());
  flow.on('visible', m => { if (!m.value) cancelPrompt?.(true); });
  flow.confirm = (title, description, label, standalone = false) => {
    if (cancelPrompt) return Promise.resolve(false);
    dismiss();
    return new Promise(resolve => {
      const dialog = document.createElement('dialog');
      dialog.className = 'flow-ask' + (standalone ? ' standalone' : '');
      dialog.setAttribute('role', 'alertdialog');
      dialog.setAttribute('aria-modal', 'true');
      dialog.setAttribute('aria-labelledby', 'ask-title');
      dialog.setAttribute('aria-describedby', 'ask-body');
      dialog.innerHTML = '<div class="ask-card"><h2 id="ask-title"></h2><p id="ask-body"></p>' +
        '<div class="ask-actions"><button>취소</button><button autofocus></button></div></div>';
      dialog.querySelector('h2').textContent = title;
      dialog.querySelector('p').textContent = description;
      const [cancel, accept] = dialog.querySelectorAll('button');
      accept.textContent = label;
      let closing = false, hidden = false;
      async function finish(ok) {
        if (closing) return;
        closing = true;
        dialog.classList.add('leaving');
        if (!hidden) await Promise.allSettled(dialog.getAnimations({ subtree: true }).map(a => a.finished));
        window.removeEventListener('keydown', key, true);
        dialog.close();
        dialog.remove();
        cancelPrompt = null;
        flow.send('modal', { open: false });
        resolve(ok && !hidden);
      }
      function key(e) {
        e.stopImmediatePropagation(); // no playback shortcuts or settings capture behind the alert
        if (e.isComposing || e.keyCode === 229) return;
        if (e.key === 'Tab') {
          e.preventDefault();
          (document.activeElement === accept ? cancel : accept).focus();
        } else if (e.key === 'Escape' || e.key === 'Enter') {
          e.preventDefault();
          if (!e.repeat) finish(e.key === 'Enter' && document.activeElement !== cancel);
        }
      }
      cancelPrompt = (hide = false) => { hidden ||= hide; finish(false); };
      dialog.oncancel = e => { e.preventDefault(); finish(false); };
      dialog.onmousedown = e => e.stopPropagation();
      dialog.onclick = e => {
        e.stopPropagation();
        if (e.target === dialog || e.target === cancel) finish(false);
        if (e.target === accept && e.detail <= 1) finish(true);
      };
      document.body.append(dialog);
      window.addEventListener('keydown', key, true);
      flow.send('modal', { open: true });
      dialog.showModal();
    });
  };

  function hint(e) {
    if (!hints || e.buttons) return;
    const el = e.target.closest?.('[aria-label]:not(svg):not(.interlude)');
    if (!el?.ariaLabel || el === owner || el.matches(':disabled,.off') || document.querySelector('.bar.dragging')) return;
    dismiss();
    owner = el;
    timer = setTimeout(() => {
      if (!el.ariaLabel || !el.getClientRects().length || !el.matches(':hover,:focus-visible')) return dismiss();
      const rect = el.getBoundingClientRect();
      const P = flow.player;
      const shortcut = el.dataset.mode ? P?.modeKey(el.dataset.mode) :
        P?.keysEnabled && Object.entries({ play: 'Space', prev: 'Ctrl + ←', next: 'Ctrl + →', mute: 'M', like: 'L' })
          .find(([action]) => action in el.dataset)?.[1];
      const label = el.ariaLabel.replace(/ \(Esc\)$/, '');
      showBubble(rect.left + rect.width / 2, rect.top, rect.bottom, label,
        shortcut || (label !== el.ariaLabel ? 'Esc' : ''), false);
    }, 430);
  }
  document.addEventListener('mouseover', hint);
  document.addEventListener('mouseout', e => {
    if (owner && !owner.contains(e.relatedTarget)) dismiss();
  });
  document.addEventListener('focusin', e => {
    if (e.target.matches(':focus-visible') && document.documentElement.classList.contains('keyboard')) hint(e);
  });
  const hideHint = () => { if (owner) dismiss(); };
  document.addEventListener('focusout', hideHint);
  document.addEventListener('scroll', hideHint, true);
  document.addEventListener('keydown', e => {
    if (e.key === 'Tab' || e.key.startsWith('Arrow')) document.documentElement.classList.add('keyboard');
    hideHint();
  }, true);
  document.addEventListener('pointerdown', () => {
    document.documentElement.classList.remove('keyboard');
    hideHint();
  }, true);
  addEventListener('resize', dismiss);
  addEventListener('blur', dismiss);
  flow.on('visible', m => { if (!m.value) dismiss(); });

  document.addEventListener('contextmenu', e => e.preventDefault());
  // Stop the browser's own drag of images/links, which would fight Windows' window dragging.
  document.addEventListener('dragstart', e => e.preventDefault());
  addEventListener('load', () => flow.send('ready'));
})();
