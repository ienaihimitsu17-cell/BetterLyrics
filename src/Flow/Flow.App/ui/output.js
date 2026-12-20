// Music output device picker (music panel next to the volume bar, Settings › 일반 › 소리).
// Flow sends {type:'outputs', devices, selected, ...}; the page answers 'output' {id|null}.
(() => {
  const svg = d => `<svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${d}</svg>`;
  const ICONS = {
    speaker: svg('<path d="M11 5 6 9H3v6h3l5 4z"/><path d="M15.5 8.5a5 5 0 0 1 0 7M18.5 5.5a9 9 0 0 1 0 13"/>'),
    headphones: svg('<path d="M4 15v-3a8 8 0 0 1 16 0v3"/><rect x="3" y="14" width="4" height="7" rx="1.5"/><rect x="17" y="14" width="4" height="7" rx="1.5"/>'),
    display: svg('<rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8M12 16v4"/>'),
    other: svg('<circle cx="12" cy="12" r="3"/><path d="M12 3v3M12 18v3M3 12h3M18 12h3"/>'),
    windows: svg('<rect x="3" y="4" width="18" height="13" rx="2"/><path d="M3 13h18"/>'),
    check: '<svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m5 12 5 5 9-10"/></svg>',
  };
  let state = null;
  const mounts = [];
  let pop = null, popFor = null;

  const shortName = n => (n || '').replace(/\s*\(.*\)\s*$/, '') || n || '';
  const kindOf = id => state?.devices.find(d => d.id === id)?.kind || 'speaker';

  function label() {
    if (!state) return { text: '출력', kind: 'speaker' };
    if (state.selected == null) return { text: shortName(state.defaultName) || '기본 장치', kind: kindOf(state.devices.find(d => d.isDefault)?.id) };
    return { text: shortName(state.selectedName) || '선택한 장치', kind: state.missing ? 'other' : kindOf(state.selected), missing: state.missing };
  }

  function paint(m) {
    const l = label();
    m.button.innerHTML = `${ICONS[l.kind] || ICONS.speaker}<span>${esc(l.text)}</span>${m.compact ? '' : '<i class="ochev" aria-hidden="true"></i>'}`;
    m.button.classList.toggle('missing', !!l.missing);
    m.button.classList.toggle('busy', !!state?.busy);
    m.button.setAttribute('aria-label', `음악 출력 장치: ${l.text}${l.missing ? ' (연결 안 됨)' : ''}`);
    m.button.title = l.missing ? `${state.selectedName} · 연결 안 됨, 지금은 기본 장치로 나와요` : '';
    if (m.note) {
      const text = state?.note || (l.missing ? `연결 안 됨 · 지금은 ${state.defaultName || '기본 장치'}로 나와요` : '');
      m.note.textContent = text;
      m.note.hidden = !text;
    }
  }

  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

  function item(id, icon, name, sub, on) {
    return `<button class="oitem${on ? ' on' : ''}" role="option" aria-selected="${on}" data-id="${id == null ? '' : esc(id)}">` +
      `<span class="oic">${icon}</span><span class="otx"><b>${esc(name)}</b>${sub ? `<small>${esc(sub)}</small>` : ''}</span>` +
      `${on ? `<span class="ock">${ICONS.check}</span>` : ''}</button>`;
  }

  function renderPop() {
    if (!pop || !state) return;
    const def = state.devices.find(d => d.isDefault);
    let html = `<div class="ohead">음악 출력</div>`;
    html += item(null, ICONS.windows, 'Windows 기본 장치 따라가기', def ? `지금: ${def.name}` : '', state.selected == null);
    html += '<div class="osep"></div>';
    for (const d of state.devices) html += item(d.id, ICONS[d.kind] || ICONS.speaker, d.name, d.isDefault ? 'Windows 기본' : '', state.selected === d.id);
    if (state.selected != null && state.missing)
      html += item(state.selected, ICONS.other, state.selectedName || '선택한 장치', '연결 안 됨', true);
    if (!state.devices.length) html += '<div class="oempty">재생 장치를 찾지 못했어요</div>';
    html += '<div class="osep"></div>';
    if (state.note) html += `<div class="onote">${esc(state.note)}${state.restart ? ' <button class="olink" data-act="restart">지금 다시 시작</button>' : ''}</div>`;
    html += '<button class="olink" data-act="settings">Windows 소리 설정 열기</button>';
    pop.innerHTML = html;
    pop.classList.toggle('busy', !!state.busy);
  }

  function place() {
    if (!pop || !popFor) return;
    const r = popFor.button.getBoundingClientRect();
    const w = Math.min(300, innerWidth - 16);
    pop.style.width = w + 'px';
    const left = Math.max(8, Math.min(innerWidth - w - 8, r.right - w));
    pop.style.left = left + 'px';
    pop.style.maxHeight = '';
    const h = pop.offsetHeight;
    const below = innerHeight - r.bottom - 8, above = r.top - 8;
    const up = h > below && above > below;
    pop.style.maxHeight = Math.max(120, (up ? above : below) - 6) + 'px';
    const fitted = pop.offsetHeight;
    pop.style.top = (up ? Math.max(8, r.top - 6 - fitted) : r.bottom + 6) + 'px';
    pop.classList.toggle('up', up);
  }

  function open(m) {
    if (pop) { const was = popFor; close(); if (was === m) return; }
    popFor = m;
    pop = document.createElement('div');
    pop.className = 'opop';
    pop.setAttribute('role', 'listbox');
    pop.setAttribute('aria-label', '음악 출력 장치');
    document.body.appendChild(pop);
    renderPop();
    place();
    requestAnimationFrame(() => pop?.classList.add('show'));
    m.button.setAttribute('aria-expanded', 'true');
    flow.send('outputs', { open: true });
    (pop.querySelector('.oitem.on') || pop.querySelector('.oitem'))?.focus({ preventScroll: true });
    pop.addEventListener('click', e => {
      const act = e.target.closest('[data-act]')?.dataset.act;
      if (act === 'restart') { flow.send('outputRestart'); return; }
      if (act === 'settings') { flow.send('outputSettings'); close(); return; }
      const it = e.target.closest('.oitem');
      if (!it || state?.busy) return;
      const id = it.dataset.id || null;
      if (id !== state.selected || (id && state.missing)) flow.send('output', { id });
      close();
    });
    pop.addEventListener('keydown', e => {
      const items = [...pop.querySelectorAll('.oitem, .olink')];
      const i = items.indexOf(document.activeElement);
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        items[(i + (e.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length]?.focus();
      } else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(true); }
      else if (e.key === 'Tab') { close(); }
    });
  }

  function close(refocus) {
    if (!pop) return;
    const p = pop, m = popFor;
    pop = null; popFor = null;
    m?.button.setAttribute('aria-expanded', 'false');
    p.classList.remove('show');
    setTimeout(() => p.remove(), 160);
    if (refocus) m?.button.focus();
  }

  document.addEventListener('pointerdown', e => {
    if (pop && !pop.contains(e.target) && !popFor?.button.contains(e.target)) close();
  }, true);
  addEventListener('resize', () => close());
  // Only a scroll that moves the button (page or its scroll box) closes the list; shelves animating elsewhere do not.
  document.addEventListener('scroll', e => { if (pop && !pop.contains(e.target) && (e.target === document || e.target.contains?.(popFor?.button))) close(); }, true);
  addEventListener('blur', () => close());

  flow.on('outputs', m => {
    state = m;
    mounts.forEach(paint);
    if (pop) {
      // Keep keyboard focus inside the list across the redraw (else Esc and arrows reach the page).
      const had = pop.contains(document.activeElement);
      const items = [...pop.querySelectorAll('.oitem, .olink, button')];
      const index = items.indexOf(document.activeElement);
      const focused = document.activeElement?.dataset?.id;
      renderPop(); place();
      if (had) {
        const again = (focused !== undefined && pop.querySelector(`.oitem[data-id="${CSS.escape(focused)}"]`))
          || [...pop.querySelectorAll('.oitem, .olink, button')][index]
          || pop.querySelector('.oitem, .olink, button');
        again?.focus({ preventScroll: true });
      }
    }
  });
  flow.on('visible', m => { if (m.value) flow.send('outputs'); else close(); });

  window.FlowOutput = {
    /** Turns `button` into the picker. `note` (optional) shows "not connected" or helper text. */
    mount(button, { note = null, compact = false } = {}) {
      const m = { button, note, compact };
      mounts.push(m);
      button.setAttribute('aria-haspopup', 'listbox');
      button.setAttribute('aria-expanded', 'false');
      button.addEventListener('click', e => { e.stopPropagation(); open(m); });
      paint(m);
      flow.send('outputs');
      return m;
    },
    close,
  };
})();
