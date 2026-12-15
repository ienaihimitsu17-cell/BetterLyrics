// Flow lyrics: lines that flow upward like Apple Music, and words that light up one by one.
//
// Every line is its own element, stacked with transforms only (compositor-friendly). When the line changes,
// every visible line glides to its new place with a soft spring and a small cascade. Inside the current line
// each word fades in at its time: the real time when the source has word timing (QQ, Netease, Kugou, AMLL),
// otherwise spread over the line. Timings are Web Animations, so they stay smooth at any refresh rate.
(() => {
  const SPRING = 'cubic-bezier(.19, 1, .22, 1)';
  // whole device pixels: text that comes to rest half a pixel off looks blurry (small text especially)
  const px = v => (Math.round(v * devicePixelRatio) / devicePixelRatio).toFixed(2);

  // Words for lighting when the source only times whole lines. Korean/English split on spaces;
  // Japanese/Chinese without spaces go by character.
  const splitWords = text => {
    if (!text) return [];
    if (/\s/.test(text.trim())) return text.split(/(\s+)/).filter(Boolean);
    if (/[぀-ヿ一-鿿]/.test(text)) return [...text];
    return [text];
  };

  const STATUS_TEXT = { loading: '가사 찾는 중…', none: '가사를 찾지 못했어요' };

  class Lyrics {
    /**
     * @param {HTMLElement} stack  positioned container (overflow hidden)
     * @param {object} cfg  { size: px of the current line, before/after: lines shown above/below, dim: scale of the
     *   other lines, above/below: their opacity, blur: [px…] below, align: 'top'|'center' (vertical), centerAt,
     *   hAlign: 'left'|'center', gap, minFit, extra: show translation/romanization under the lines,
     *   wrap: a line too long for the width continues on a second row (between words, never inside one) }
     */
    constructor(stack, cfg) {
      this.stack = stack;
      this.cfg = cfg;
      this.lines = [];
      this.els = [];
      this.heights = [];
      this.widths = [];
      this.fits = [];
      this.index = -2;
      this.anims = [];
      this.lineStart = 0;
      this.status = 'empty';
      this.synced = false;
      this.plain = true;
      this.offset = 0;
      this.showTr = true;
      this.showRo = false;
      // cfg.seek: clicking a line jumps the song to it
      stack.addEventListener('click', e => {
        if (!this.cfg.seek || this.plain || e.button !== 0) return;
        const el = e.target.closest('.ln');
        const i = el ? this.els.indexOf(el) : -1;
        const line = this.lines[i];
        if (!line || !(line.t >= 0)) return;
        e.stopPropagation();
        flow.player?.seekTo(Math.max(0, line.t - this.offset));
        if (this.browse) this.endBrowse(); // jumped there: follow the song again from that line
      });

      // cfg.scroll: the wheel scrolls through the lyrics; a few seconds after the last move (or a click on
      // "지금 가사로") the view glides back to the line being sung. Unsynced lyrics just stay where scrolled.
      this.browse = null;
      this.returnTimer = 0;
      stack.addEventListener('wheel', e => {
        if (!this.cfg.scroll || !this.els.length || this.status) return;
        e.preventDefault();
        e.stopPropagation();
        const cur = Math.max(0, Math.min(this.plain ? 0 : this.index, this.els.length - 1));
        if (!this.browse) { this.browse = { y: this.docTop(cur) }; stack.classList.add('browsing'); }
        const dy = e.deltaMode === 1 ? e.deltaY * 32 : e.deltaMode === 2 ? e.deltaY * stack.clientHeight : e.deltaY;
        const H = stack.clientHeight;
        this.browse.y = Math.max(-H * .35, Math.min(this.docHeight(cur) - H * .3, this.browse.y + dy));
        this.place(this.index, 'scroll');
        this.armReturn(2600);
      }, { passive: false });
      stack.addEventListener('mousemove', () => { if (this.browse) this.armReturn(2600); });
      stack.addEventListener('mouseleave', () => { if (this.browse) this.armReturn(1200); });
    }

    armReturn(ms) {
      clearTimeout(this.returnTimer);
      if (this.plain) return; // nothing is being sung: stay where the reader is
      this.returnTimer = setTimeout(() => this.endBrowse(), ms);
    }

    /** Back to following the song: the view glides to the current line. */
    endBrowse() {
      clearTimeout(this.returnTimer);
      if (!this.browse) return;
      this.browse = null;
      this.stack.classList.remove('browsing');
      this.place(this.plain ? 0 : this.index, true);
    }

    /** Left edge of line i: centred, at the left, or (second voice of a duet) at the right. */
    xOf(i, sc, W) {
      const w = (this.widths[i] || 0) * sc;
      if (this.cfg.hAlign === 'center') return Math.max(0, (W - w) / 2);
      return this.right?.[i] ? Math.max(0, W - w) : 0;
    }

    /** Scale of line i while line `cur` is the current one. */
    scaleAt(i, cur) { return (i === cur && !this.plain ? 1 : this.cfg.dim) * (this.fits[i] ?? 1); }

    /** Top of line `cur` measured from the top of the whole text (all lines stacked). */
    docTop(cur) {
      const gap = this.cfg.gap ?? 6;
      let y = 0;
      for (let i = 0; i < cur; i++) y += (this.heights[i] || 0) * this.scaleAt(i, cur) + gap;
      return y - this.anchor(cur);
    }

    docHeight(cur) {
      const gap = this.cfg.gap ?? 6;
      let y = 0;
      for (let i = 0; i < this.els.length; i++) y += (this.heights[i] || 0) * this.scaleAt(i, cur) + gap;
      return y;
    }

    /** Where (from the top of the box) the current line sits when following the song. */
    anchor(cur) {
      const c = this.cfg, gap = c.gap ?? 6, H = this.stack.clientHeight;
      if (c.align === 'center') return Math.max(0, H * (c.centerAt ?? .38) - (this.heights[cur] || 0) / 2);
      let y0 = 0;
      for (let r = -1; r >= -c.before && cur + r >= 0; r--) y0 += (this.heights[cur + r] || 0) * this.scaleAt(cur + r, cur) + gap;
      return y0;
    }

    configure(cfg) { this.cfg = { ...this.cfg, ...cfg }; this.build(); }

    /** data: the 'lyrics' message from Flow ({status, lines, synced, offset}) */
    set(data) {
      this.lines = (data && data.lines) || [];
      this.synced = !!(data && data.synced);
      this.status = !data ? 'empty' : data.status === 'ok' ? (this.lines.length ? null : 'none') : data.status;
      this.offset = (data && data.offset) || 0;
      this.build();
    }

    setOffset(ms) { this.offset = ms || 0; this.index = -2; }

    setExtras(tr, ro) {
      if (this.showTr === tr && this.showRo === ro) return;
      this.showTr = tr; this.showRo = ro;
      this.build();
    }

    build() {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      this.index = -2;
      this.browse = null;
      clearTimeout(this.returnTimer);
      const s = this.stack;
      s.classList.remove('browsing');
      s.replaceChildren();
      s.style.setProperty('--size', this.cfg.size + 'px');
      let items;
      if (this.status === 'empty' || this.status === 'hidden') items = [];
      else if (this.status) items = [{ text: STATUS_TEXT[this.status] || '', note: true }];
      else items = this.lines.map(l => ({ ...l, text: l.text || '♪' }));
      this.plain = !this.synced || !!this.status;
      s.classList.toggle('plain', this.plain && !this.status);
      s.classList.toggle('seekable', !!this.cfg.seek && !this.plain);
      s.classList.toggle('hc', this.cfg.hAlign === 'center');
      s.classList.toggle('wrap', !!this.cfg.wrap); // long lines go on to a second row, between words
      // a duet: the second voice's lines go to the other side (when lines are left-aligned)
      const duet = items.some(it => it.side === 2) && items.some(it => it.side !== 2 && !it.note);
      this.right = items.map(it => duet && it.side === 2);
      this.els = items.map(item => {
        const el = document.createElement('div');
        el.className = 'ln' + (item.note ? ' note' : '') + (duet && item.side === 2 ? ' duet-r' : '');
        const main = document.createElement('div');
        main.className = 'main';
        const words = item.words && item.words.length ? item.words.map(w => ({ t: w[0], d: w[1], text: w[2] })) : null;
        const parts = words || splitWords(item.text).map(text => ({ text }));
        for (const p of parts) {
          if (/^\s+$/.test(p.text)) { main.append(document.createTextNode(p.text)); continue; }
          const span = document.createElement('span');
          span.className = 'w';
          const b = document.createElement('span'); b.className = 'b'; b.textContent = p.text;
          const l = document.createElement('span'); l.className = 'l'; l.textContent = p.text; l.setAttribute('aria-hidden', 'true');
          span.append(b, l);
          if (p.t != null) { span.dataset.t = p.t; span.dataset.d = p.d; }
          main.append(span);
        }
        el.append(main);
        if (item.bg) { // background vocals, sung along with the line
          const bg = document.createElement('div');
          bg.className = 'bgv';
          bg.textContent = item.bg;
          el.append(bg);
        }
        const sub = this.cfg.extra ? [this.showRo && item.ro, this.showTr && item.tr].filter(Boolean) : [];
        if (sub.length) {
          const x = document.createElement('div');
          x.className = 'sub';
          x.textContent = sub.join('  ·  ');
          el.append(x);
        }
        el.style.opacity = '0';
        s.append(el);
        return el;
      });
      if (this.cfg.scroll && !this.plain) {
        const back = document.createElement('button');
        back.className = 'lyr-back';
        back.innerHTML = (flow.icon ? flow.icon('chev', 12, 2.6) : '') + '지금 가사로';
        back.title = '지금 부르는 줄로 돌아가기';
        back.addEventListener('click', e => { e.stopPropagation(); this.endBrowse(); });
        back.addEventListener('mousedown', e => e.preventDefault());
        s.append(back);
      }
      this.measure();
      if (this.plain) {
        this.place(0, false);
        if (!this.status) this.els.forEach(e => e.classList.add('done'));
      }
    }

    measure() {
      const width = this.stack.clientWidth || 1;
      this.stack.style.setProperty('--size', this.cfg.size + 'px');
      this.stack.style.setProperty('--lw', width + 'px');
      this.heights = this.els.map(el => el.offsetHeight);
      this.widths = this.els.map(el => el.offsetWidth);
      this.fits = this.widths.map(w => Math.max(this.cfg.minFit ?? .72, Math.min(1, width / Math.max(1, w))));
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
      const c = this.cfg, gap = c.gap ?? 6, H = this.stack.clientHeight, W = this.stack.clientWidth;
      if (!this.els.length) return;
      const cur = Math.max(0, Math.min(idx, this.els.length - 1));
      if (this.browse) {
        // scrolling with the wheel: every line in its place in the whole text, readable, none blurred
        let y = -this.browse.y;
        this.els.forEach((el, i) => {
          const sc = this.scaleAt(i, cur), h = (this.heights[i] || 0) * sc;
          const ty = y;
          if (i === cur) this.stack.classList.toggle('cur-above', ty < 0);
          y += h + gap;
          const inView = ty + h > -10 && ty < H + 10;
          const op = !inView ? 0 : this.plain || i === cur ? 1 : i < cur ? .5 : .66;
          const tx = this.xOf(i, sc, W);
          el.style.transition = animate === 'scroll' ? 'transform .22s cubic-bezier(.2, .8, .3, 1), opacity .2s ease, filter .2s ease' : animate ? `transform .7s ${SPRING}, opacity .4s ease, filter .4s ease` : 'none';
          el.style.transform = `translate3d(${px(tx)}px, ${px(ty)}px, 0) scale(${sc.toFixed(4)})`;
          el.style.opacity = op;
          el.style.pointerEvents = op > 0 ? '' : 'none';
          el.style.filter = '';
          if (!this.plain) { el.classList.toggle('done', i < idx); el.classList.toggle('on', i === idx); }
        });
        return;
      }
      const scaleOf = r => (r === 0 ? 1 : c.dim) * (this.fits[cur + r] ?? 1);
      const hOf = r => (this.heights[cur + r] ?? 0) * scaleOf(r);
      let y0 = 0;
      if (c.align === 'center') y0 = Math.max(0, H * (c.centerAt ?? .38) - (this.heights[cur] || 0) / 2);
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
          if (idx < 0 && r === 0 && !this.plain) op = .55; // before the first line: preview it, dimmed
        } else {
          ty = r < 0 ? -60 : H + 30; sc = c.dim; op = 0;
        }
        const tx = this.xOf(i, sc, W);
        const delay = Math.min(Math.abs(r), 4) * 40;
        el.style.transition = animate
          ? `transform .8s ${SPRING} ${delay}ms, opacity .55s ease ${delay}ms, filter .55s ease`
          : 'none';
        el.style.transform = `translate3d(${px(tx)}px, ${px(ty)}px, 0) scale(${sc.toFixed(4)})`;
        el.style.opacity = op;
        el.style.pointerEvents = op > 0 ? '' : 'none';
        el.style.filter = blur ? `blur(${blur}px)` : '';
        if (!this.plain) {
          el.classList.toggle('done', i < idx);
          el.classList.toggle('on', i === idx);
        }
      });
    }

    /** Lights the words of line idx: at their own times if known, else spread over the line. */
    light(idx, next) {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      const el = this.els[idx];
      if (!el) return;
      const words = [...el.querySelectorAll('.w')];
      const timed = words.length > 0 && words.every(w => w.dataset.t != null);
      const span = Math.max(400, (next - this.lineStart) * .86);
      const weights = words.map(w => w.textContent.length / 2 + 1);
      const total = weights.reduce((a, b) => a + b, 0) || 1;
      let acc = 0;
      words.forEach((w, k) => {
        let delay, duration;
        if (timed) {
          delay = Math.max(0, +w.dataset.t - this.lineStart);
          duration = Math.max(160, Math.min(700, +w.dataset.d || 200));
        } else {
          delay = span * acc / total;
          duration = Math.max(260, Math.min(520, span * weights[k] / total * 1.6));
          acc += weights[k];
        }
        this.anims.push(w.querySelector('.l').animate(
          [{ opacity: 0, transform: 'translate3d(0, 2px, 0)' }, { opacity: 1, transform: 'translate3d(0, 0, 0)' }],
          { duration, delay, fill: 'both', easing: 'cubic-bezier(.25, .8, .25, 1)' }));
      });
    }

    /** Puts everything at song position `pos` (ms). Returns ms until the next line (or null). */
    sync(pos, playing) {
      if (this.plain || !this.lines.length) return null;
      pos += this.offset;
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
      this.measure();
      this.place(this.plain ? 0 : this.index, false);
    }
  }

  flow.Lyrics = Lyrics;
})();
