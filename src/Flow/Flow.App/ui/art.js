// Flow cover art: painted on the fly for cards that have no album cover of their own
// (좋아요, 믹스, 새벽/아침/오후/저녁/밤 감성). Soft mesh-gradient light, a motif, film grain, and a big label.
(() => {
  const THEMES = {
    liked:   { bg: ['#FF5F7E', '#C2185B', '#4A0E3A'], glow: ['#FFB199', '#FF4D8D', '#7A1FA2'], label: '좋아요', kicker: 'MY LIKES', motif: 'hearts' },
    mix:     { bg: ['#3D7BFF', '#6C3BFF', '#12123A'], glow: ['#4DF2FF', '#8C6BFF', '#FF6BD6'], label: 'Mix', kicker: 'FLOW MIX', motif: 'rings' },
    '새벽':  { bg: ['#1B2A6B', '#3A2470', '#0B0F2A'], glow: ['#6C8CFF', '#B48CFF', '#2C3E8F'], label: '새벽', kicker: 'DAWN', motif: 'moon' },
    '아침':  { bg: ['#FFB38A', '#FF8FB1', '#7FB7FF'], glow: ['#FFE29A', '#FFC2D1', '#A7D8FF'], label: '아침', kicker: 'MORNING', motif: 'sun' },
    '오후':  { bg: ['#FFB547', '#FF7A45', '#B2453A'], glow: ['#FFE07A', '#FFA24D', '#FF6B6B'], label: '오후', kicker: 'AFTERNOON', motif: 'rays' },
    '저녁':  { bg: ['#FF7A59', '#C23B6F', '#3B1E6E'], glow: ['#FFD27A', '#FF6B8B', '#6A3BB8'], label: '저녁', kicker: 'EVENING', motif: 'horizon' },
    '밤':    { bg: ['#14204A', '#2A1650', '#05060F'], glow: ['#3F6BFF', '#9B4DCA', '#FF5FA2'], label: '밤', kicker: 'NIGHT', motif: 'bokeh' },
  };

  // Small deterministic random, so a card looks the same every time it is painted.
  const rng = seed => {
    let s = 0;
    for (const ch of String(seed)) s = (s * 31 + ch.charCodeAt(0)) >>> 0;
    return () => { s = (s * 1664525 + 1013904223) >>> 0; return s / 4294967296; };
  };

  function paint(kind, opts = {}) {
    const t = THEMES[kind] || THEMES.mix;
    const W = opts.width || 640, H = opts.height || 340;
    const c = document.createElement('canvas');
    c.width = W; c.height = H;
    const g = c.getContext('2d');
    const r = rng(kind + (opts.seed || ''));

    // base: diagonal gradient
    const base = g.createLinearGradient(0, 0, W, H);
    base.addColorStop(0, t.bg[0]); base.addColorStop(.55, t.bg[1]); base.addColorStop(1, t.bg[2]);
    g.fillStyle = base; g.fillRect(0, 0, W, H);

    // mesh light: big blurred blobs
    g.save();
    g.filter = 'blur(46px)';
    g.globalCompositeOperation = 'screen';
    for (let i = 0; i < 5; i++) {
      const x = W * (.1 + r() * .8), y = H * (.05 + r() * .9), rad = H * (.35 + r() * .45);
      const col = t.glow[i % t.glow.length];
      const gr = g.createRadialGradient(x, y, 0, x, y, rad);
      gr.addColorStop(0, col + 'CC'); gr.addColorStop(1, col + '00');
      g.fillStyle = gr; g.beginPath(); g.arc(x, y, rad, 0, Math.PI * 2); g.fill();
    }
    g.restore();

    // motif
    g.save();
    const motif = {
      hearts() {
        for (let i = 0; i < 6; i++) {
          const s = 26 + r() * 70, x = W * (.45 + r() * .5), y = H * (.08 + r() * .6);
          g.globalAlpha = .1 + r() * .22;
          g.fillStyle = '#FFFFFF';
          g.beginPath();
          g.moveTo(x, y + s * .3);
          g.bezierCurveTo(x, y, x - s * .5, y, x - s * .5, y + s * .3);
          g.bezierCurveTo(x - s * .5, y + s * .6, x, y + s * .78, x, y + s);
          g.bezierCurveTo(x, y + s * .78, x + s * .5, y + s * .6, x + s * .5, y + s * .3);
          g.bezierCurveTo(x + s * .5, y, x, y, x, y + s * .3);
          g.fill();
        }
      },
      rings() {
        const cx = W * .78, cy = H * .42;
        for (let i = 0; i < 9; i++) {
          g.globalAlpha = .08 + (i % 3) * .05;
          g.strokeStyle = '#FFFFFF'; g.lineWidth = 2 + (i % 2) * 2;
          g.beginPath(); g.arc(cx, cy, 30 + i * 22, 0, Math.PI * 2); g.stroke();
        }
        g.globalAlpha = .9; g.fillStyle = '#FFFFFF';
        g.beginPath(); g.arc(cx, cy, 10, 0, Math.PI * 2); g.fill();
      },
      moon() {
        for (let i = 0; i < 40; i++) {
          g.globalAlpha = .25 + r() * .6; g.fillStyle = '#FFFFFF';
          g.beginPath(); g.arc(r() * W, r() * H * .75, r() * 1.8 + .4, 0, Math.PI * 2); g.fill();
        }
        const x = W * .76, y = H * .34, rad = H * .2;
        // crescent: the moon minus an offset circle (clipped, so the sky stays painted behind it)
        g.save();
        g.beginPath(); g.rect(0, 0, W, H); g.arc(x + rad * .45, y - rad * .2, rad * .92, 0, Math.PI * 2);
        g.clip('evenodd');
        g.globalAlpha = 1;
        g.shadowColor = 'rgba(220,225,255,.9)'; g.shadowBlur = 40;
        g.fillStyle = '#F4F1FF'; g.beginPath(); g.arc(x, y, rad, 0, Math.PI * 2); g.fill();
        g.restore();
      },
      sun() {
        const x = W * .74, y = H * .5, rad = H * .22;
        g.shadowColor = 'rgba(255,230,160,.95)'; g.shadowBlur = 60;
        g.fillStyle = '#FFF3C4'; g.beginPath(); g.arc(x, y, rad, 0, Math.PI * 2); g.fill();
        g.shadowBlur = 0; g.globalAlpha = .35; g.strokeStyle = '#FFFFFF'; g.lineWidth = 3;
        for (let i = 0; i < 3; i++) { g.beginPath(); g.arc(x, y, rad + 22 + i * 20, 0, Math.PI * 2); g.stroke(); }
      },
      rays() {
        const x = W * .82, y = -H * .1;
        g.globalAlpha = .16; g.fillStyle = '#FFFFFF';
        for (let i = 0; i < 7; i++) {
          const a = Math.PI * (.52 + i * .07);
          g.beginPath(); g.moveTo(x, y);
          g.lineTo(x + Math.cos(a) * W * 1.4, y + Math.sin(a) * W * 1.4);
          g.lineTo(x + Math.cos(a + .025) * W * 1.4, y + Math.sin(a + .025) * W * 1.4);
          g.closePath(); g.fill();
        }
      },
      horizon() {
        const x = W * .7, y = H * .62, rad = H * .24;
        g.shadowColor = 'rgba(255,210,122,.9)'; g.shadowBlur = 50;
        g.fillStyle = '#FFD27A'; g.beginPath(); g.arc(x, y, rad, Math.PI, 0); g.fill();
        g.shadowBlur = 0; g.globalAlpha = .55; g.fillStyle = t.bg[2];
        for (let i = 0; i < 5; i++) g.fillRect(0, y + 6 + i * 13, W, 3 + i * .6);
      },
      bokeh() {
        for (let i = 0; i < 22; i++) {
          const rad = 6 + r() * 26;
          g.globalAlpha = .12 + r() * .3;
          g.fillStyle = t.glow[i % 3];
          g.beginPath(); g.arc(W * (.35 + r() * .65), H * (.1 + r() * .7), rad, 0, Math.PI * 2); g.fill();
        }
      },
    }[t.motif];
    motif?.();
    g.restore();

    // film grain
    const img = g.getImageData(0, 0, W, H), d = img.data;
    for (let i = 0; i < d.length; i += 4) {
      const n = (r() - .5) * 18;
      d[i] += n; d[i + 1] += n; d[i + 2] += n;
    }
    g.putImageData(img, 0, 0);

    // bottom shade for the label
    const sh = g.createLinearGradient(0, H * .45, 0, H);
    sh.addColorStop(0, 'rgba(0,0,0,0)'); sh.addColorStop(1, 'rgba(0,0,0,.32)');
    g.fillStyle = sh; g.fillRect(0, 0, W, H);

    // label
    const label = opts.label || t.label;
    g.fillStyle = 'rgba(255,255,255,.75)';
    g.font = `800 ${Math.round(H * .065)}px 'Noto Sans KR', sans-serif`;
    g.fillText(t.kicker, W * .07, H * .2);
    g.fillStyle = '#FFFFFF';
    g.font = `900 ${Math.round(H * .3)}px 'Noto Sans KR', sans-serif`;
    g.shadowColor = 'rgba(0,0,0,.25)'; g.shadowBlur = 18;
    g.fillText(label, W * .065, H * .86);
    return c.toDataURL('image/jpeg', .9);
  }

  flow.art = paint;
})();
