// Flow page bridge: messages from C# arrive through window.flow.on(type, fn); flow.send(type, data) answers.
// Opened in a normal browser (no WebView2), it plays a built-in demo so screens can be checked by eye.
(() => {
  const handlers = {};
  const host = window.chrome && window.chrome.webview;

  const flow = {
    on(type, fn) { (handlers[type] ||= []).push(fn); },
    send(type, data = {}) { if (host) host.postMessage({ type, ...data }); else flow.demoCommand?.(type, data); },
    emit(msg) { (handlers[msg.type] || []).forEach(fn => fn(msg)); },
    demo: !host,
  };
  window.flow = flow;
  if (host) host.addEventListener('message', e => flow.emit(e.data));

  // Shared helpers
  flow.icons = {
    prev: '<path d="M19 5L9 12l10 7V5z"/><path d="M5 5v14"/>',
    pause: '<path d="M8 5v14M16 5v14"/>',
    play: '<path d="M7 4.5v15l12.5-7.5L7 4.5z"/>',
    next: '<path d="M5 5l10 7-10 7V5z"/><path d="M19 5v14"/>',
    vol: '<path d="M4 9v6h4l5 4V5L8 9H4z"/><path d="M16 9a4 4 0 0 1 0 6"/><path d="M18.5 6.5a8 8 0 0 1 0 11"/>',
    heart: '<path d="M12 20s-7-4.5-7-10a4 4 0 0 1 7-2.6A4 4 0 0 1 19 10c0 5.5-7 10-7 10z"/>',
    layers: '<path d="M12 3l9 5-9 5-9-5 9-5z"/><path d="M3 13l9 5 9-5"/>',
    lock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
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
  };
  flow.icon = (name, size = 16, width = 2, label = name) =>
    `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="${width}" stroke-linecap="round" stroke-linejoin="round" role="img" aria-label="${label}">${flow.icons[name]}</svg>`;

  flow.time = ms => {
    if (!isFinite(ms) || ms < 0) ms = 0;
    const s = Math.floor(ms / 1000);
    return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
  };

  // Three colours from a cover, for the 앨범 색 / 미니멀 accent. Falls back to the mockup's sunset.
  flow.palette = src => new Promise(resolve => {
    const fallback = ['#E2553F', '#A83273', '#4A2384'];
    if (!src) return resolve(fallback);
    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.onload = () => {
      try {
        const c = document.createElement('canvas');
        c.width = c.height = 24;
        const g = c.getContext('2d', { willReadFrequently: true });
        g.drawImage(img, 0, 0, 24, 24);
        const d = g.getImageData(0, 0, 24, 24).data;
        const px = [];
        for (let i = 0; i < d.length; i += 4) {
          const [r, gg, b] = [d[i], d[i + 1], d[i + 2]];
          const max = Math.max(r, gg, b), min = Math.min(r, gg, b);
          const l = (max + min) / 510, s = max === min ? 0 : (max - min) / (255 - Math.abs(max + min - 255));
          px.push({ r, g: gg, b, l, s, y: Math.floor(i / 4 / 24) });
        }
        // Lively colours from the top, middle and bottom of the cover; dull covers get a gentle lift.
        const pick = (rows) => {
          const zone = px.filter(p => p.y >= rows[0] && p.y < rows[1] && p.l > .12 && p.l < .9);
          const list = zone.length ? zone : px;
          list.sort((a, b) => (b.s * (1 - Math.abs(b.l - .5))) - (a.s * (1 - Math.abs(a.l - .5))));
          const top = list.slice(0, Math.max(1, Math.floor(list.length / 4)));
          const avg = k => Math.round(top.reduce((t, p) => t + p[k], 0) / top.length);
          return [avg('r'), avg('g'), avg('b')];
        };
        const toHex = ([r, g, b]) => '#' + [r, g, b].map(v => v.toString(16).padStart(2, '0')).join('');
        const darken = ([r, g, b], f) => [r * f, g * f, b * f].map(Math.round);
        resolve([toHex(pick([0, 9])), toHex(pick([8, 16])), toHex(darken(pick([15, 24]), .55))]);
      } catch { resolve(fallback); }
    };
    img.onerror = () => resolve(fallback);
    img.src = src;
  });

  // Light tint of a colour (for buttons on the 앨범 색 card).
  flow.tint = (hex, f = .82) => {
    const n = parseInt(hex.slice(1), 16);
    const mix = v => Math.round(v + (255 - v) * f);
    return `rgb(${mix(n >> 16)}, ${mix((n >> 8) & 255)}, ${mix(n & 255)})`;
  };

  document.addEventListener('contextmenu', e => e.preventDefault());
  addEventListener('load', () => flow.send('ready'));
})();
