// Flow lyrics: lines that flow upward like Apple Music, and words that light up one by one.
//
// Every line is its own element, stacked with transforms only (compositor-friendly). When the line
// changes, every visible line glides to its new place with a soft spring and a small cascade.
// Inside the current line each word fades in at its estimated time; the timings are Web Animations,
// so they keep running smoothly at any refresh rate without script every frame.
(() => {
  const SPRING = 'cubic-bezier(.19, 1, .22, 1)';

  // Words for lighting. Korean/English split on spaces; Japanese/Chinese without spaces go by character.
  const splitWords = text => {
    if (!text) return [];
    if (/\s/.test(text.trim())) return text.split(/(\s+)/).filter(Boolean);
    if (/[぀-ヿ一-鿿]/.test(text)) return [...text];
    return [text];
  };

  class Lyrics {
    /**
     * @param {HTMLElement} stack  positioned container (overflow hidden)
     * @param {object} cfg  { size: px of the current line, before: n lines shown above, after: n below,
     *                        dim: scale of other lines, opacity: [above...], [below...], align: 'top'|'center', gap }
     */
    constructor(stack, cfg) {
      this.stack = stack;
      this.cfg = cfg;
      this.lines = [];
      this.els = [];
      this.heights = [];
      this.index = -2;
      this.anims = [];
      this.lineStart = 0;
      this.status = null;
      this.synced = false;
    }

    configure(cfg) {
      this.cfg = { ...this.cfg, ...cfg };
      this.build();
    }

    /** status: null (show lines) | 'loading' | 'none' | 'empty' */
    set(lines, synced, status) {
      this.lines = lines || [];
      this.synced = !!synced;
      this.status = status;
      this.build();
    }

    build() {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      this.index = -2;
      const s = this.stack;
      s.replaceChildren();
      s.style.setProperty('--size', this.cfg.size + 'px');
      let texts;
      if (this.status === 'empty') texts = [];
      else if (this.status === 'loading') texts = ['가사 찾는 중…'];
      else if (this.status === 'none' || !this.lines.length) texts = ['가사를 찾지 못했어요'];
      else texts = this.lines.map(l => l.text || '♪');
      this.plain = !this.synced || !!this.status;
      this.els = texts.map((t, i) => {
        const el = document.createElement('div');
        el.className = 'ln';
        for (const w of splitWords(t)) {
          if (/^\s+$/.test(w)) { el.append(document.createTextNode(w)); continue; }
          const span = document.createElement('span');
          span.className = 'w';
          const b = document.createElement('span'); b.className = 'b'; b.textContent = w;
          const l = document.createElement('span'); l.className = 'l'; l.textContent = w; l.setAttribute('aria-hidden', 'true');
          span.append(b, l);
          el.append(span);
        }
        el.style.opacity = '0';
        s.append(el);
        return el;
      });
      // Measure once (transforms don't change layout), and how much each line must shrink to fit.
      const width = s.clientWidth || 1;
      this.heights = this.els.map(el => el.offsetHeight);
      this.fits = this.els.map(el => Math.max(this.cfg.minFit ?? .72, Math.min(1, width / Math.max(1, el.offsetWidth))));
      if (this.plain) { this.place(0, false); this.els.forEach(e => e.classList.add(this.status ? 'note' : 'done')); }
    }

    /** Line under the position, with a small lead so the change lands on the beat. */
    find(pos) {
      const L = this.lines;
      let lo = 0, hi = L.length - 1, ans = -1;
      while (lo <= hi) { const m = (lo + hi) >> 1; if (L[m].t <= pos + 120) { ans = m; lo = m + 1; } else hi = m - 1; }
      return ans;
    }

    /** Moves every line to its slot for current line `idx`. */
    place(idx, animate) {
      const c = this.cfg, gap = c.gap ?? 6, H = this.stack.clientHeight;
      const cur = Math.max(0, idx);
      const scaleOf = r => (r === 0 ? 1 : c.dim) * this.fits[cur + r];
      const hOf = r => this.heights[cur + r] * scaleOf(r);
      // Top of the current line.
      let y0 = 0;
      if (c.align === 'center') y0 = Math.max(0, H * (c.centerAt ?? .38) - this.heights[cur] / 2);
      else for (let r = -1; r >= -c.before && cur + r >= 0; r--) y0 += hOf(r) + gap;
      const ys = new Map([[0, y0]]);
      let y = y0;
      for (let r = -1; cur + r >= 0 && r >= -(c.before + 2); r--) { y -= hOf(r) + gap; ys.set(r, y); }
      y = y0 + hOf(0) + gap;
      for (let r = 1; cur + r < this.els.length && r <= c.after + 2; r++) { ys.set(r, y); y += hOf(r) + gap; }

      this.els.forEach((el, i) => {
        const r = i - cur;
        let ty, sc, op, blur = 0;
        if (ys.has(r)) {
          ty = ys.get(r);
          sc = scaleOf(r);
          if (r === 0) op = 1;
          else if (r < 0) op = r >= -c.before ? (c.above?.[-r - 1] ?? .5) : 0;
          else { op = r <= c.after ? (c.below?.[r - 1] ?? .4) : 0; blur = r <= c.after ? (c.blur?.[r - 1] ?? 0) : 0; }
          if (idx < 0 && r === 0 && !this.plain) op = .5; // before the first line: preview it, dimmed
        } else {
          ty = r < 0 ? -40 : H + 20; sc = c.dim; op = 0;
        }
        el.style.transition = animate
          ? `transform .78s ${SPRING} ${Math.min(Math.abs(r), 4) * 38}ms, opacity .5s ease ${Math.min(Math.abs(r), 4) * 38}ms, filter .5s ease`
          : 'none';
        el.style.transform = `translate3d(0, ${ty.toFixed(1)}px, 0) scale(${sc.toFixed(4)})`;
        el.style.opacity = op;
        el.style.filter = blur ? `blur(${blur}px)` : '';
        if (!this.plain) {
          el.classList.toggle('done', i < idx);
          el.classList.toggle('on', i === idx);
        }
      });
    }

    /** Lights the words of line idx over its expected singing time. */
    light(idx, next) {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      const el = this.els[idx];
      if (!el) return;
      const words = [...el.querySelectorAll('.w')];
      const span = Math.max(400, (next - this.lineStart) * .86);
      const weights = words.map(w => w.textContent.length / 2 + 1);
      const total = weights.reduce((a, b) => a + b, 0) || 1;
      let acc = 0;
      words.forEach((w, k) => {
        const delay = span * acc / total;
        acc += weights[k];
        const lit = w.querySelector('.l');
        this.anims.push(lit.animate(
          [{ opacity: 0, transform: 'translate3d(0, 2px, 0)' }, { opacity: 1, transform: 'translate3d(0, 0, 0)' }],
          { duration: Math.max(260, Math.min(520, span * weights[k] / total * 1.6)), delay, fill: 'both', easing: 'cubic-bezier(.25, .8, .25, 1)' }));
      });
    }

    /** Puts everything at song position `pos`. Returns ms until the next line (or null). */
    sync(pos, playing) {
      if (this.plain || !this.lines.length) return null;
      const i = this.find(pos);
      if (i !== this.index) {
        const animate = this.index !== -2;
        this.index = i;
        this.place(i, animate);
        this.lineStart = i >= 0 ? this.lines[i].t : 0;
        const next = i + 1 < this.lines.length ? this.lines[i + 1].t : this.lineStart + 5000;
        if (i >= 0) this.light(i, next);
        else { this.anims.forEach(a => a.cancel()); this.anims = []; }
      }
      const t = pos - this.lineStart;
      for (const a of this.anims) {
        const end = a.effect.getComputedTiming().endTime;
        if (Math.abs((a.currentTime ?? -1e9) - t) > 60) a.currentTime = Math.max(0, t);
        if (playing && t < end) { if (a.playState !== 'running') a.play(); }
        else if (a.playState === 'running') a.pause();
      }
      const nl = this.lines[i + 1];
      return nl ? nl.t - 120 - pos : null;
    }

    /** Re-measures (after a size change) without animating. */
    relayout() {
      if (!this.els.length) return;
      const width = this.stack.clientWidth || 1;
      this.stack.style.setProperty('--size', this.cfg.size + 'px');
      this.heights = this.els.map(el => el.offsetHeight);
      this.fits = this.els.map(el => Math.max(this.cfg.minFit ?? .72, Math.min(1, width / Math.max(1, el.offsetWidth))));
      this.place(Math.max(this.index, this.plain ? 0 : this.index), false);
    }
  }

  flow.Lyrics = Lyrics;
})();
