// Flow lyrics: lines that flow upward like Apple Music, and words that light up one by one.
//
// Every line is its own element, stacked with transforms only (compositor-friendly). When the line changes,
// every visible line glides to its new place with a soft spring and a small cascade. Inside the current line
// each word fades in at its time: the real time when the source has word timing (QQ, Netease, Kugou, AMLL),
// otherwise spread over the line. Timings are Web Animations, so they stay smooth at any refresh rate.
(() => {
  const LEAD = 120;
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  reduced.addEventListener('change', () => {
    const player = flow.player;
    if (!player?.engines.length) return;
    for (const e of player.engines) e.index = -2;
    player.sync();
  });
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
      this.tops = [0];
      this.first = this.end = 0;
      this.on = -1;
      // A late web font changes word widths even when the stack hasn't resized.
      document.fonts.addEventListener('loadingdone', () => {
        this.metrics = null;
        this.relayout();
      });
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
        const cur = Math.max(0, this.index);
        if (!this.browse) { this.browse = { y: this.docTop(cur) }; stack.classList.add('browsing'); }
        const dy = e.deltaMode === 1 ? e.deltaY * 32 : e.deltaMode === 2 ? e.deltaY * stack.clientHeight : e.deltaY;
        this.browse.y += dy;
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

    // Prefix sums use the dimmed height for every row. Only the current row adds
    // height, so moving the playhead never invalidates the table.
    scaleAt(i, cur) {
      return (i === cur && !(this.plain && this.browse) ? 1 : this.cfg.dim) * this.fits[i];
    }

    topAt(i, cur) {
      if (i <= cur || (this.plain && this.browse)) return this.tops[i];
      return this.tops[i] + this.heights[cur] * this.fits[cur] * (1 - this.cfg.dim);
    }

    docTop(cur) { return this.tops[cur] - this.anchor(cur); }
    docHeight(cur) { return this.topAt(this.els.length, cur); }

    /** Where (from the top of the box) the current line sits when following the song. */
    anchor(cur) {
      const c = this.cfg;
      if (c.align === 'center')
        return Math.max(0, this.stack.clientHeight * (c.centerAt ?? .38) - this.heights[cur] * this.fits[cur] / 2);
      return this.tops[cur] - this.tops[Math.max(0, cur - c.before)];
    }

    configure(cfg, preview = false) {
      const prev = this.cfg;
      this.cfg = { ...prev, ...cfg };
      if (['extra', 'seek', 'scroll', 'hAlign', 'wrap'].some(k => this.cfg[k] !== prev[k])) this.build(true);
      else this.relayout(preview);
    }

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
      if (this.cfg.extra) this.build(true);
    }

    // Layout switches only change the stack, secondary text and scroll control.
    // Keep the actual sung words attached even when the release changes layout.
    build(reuseRows = false) {
      const s = this.stack;
      if (!reuseRows) {
        this.anims.forEach(a => a.cancel());
        this.anims = [];
        this.index = -2;
        this.first = this.end = 0;
        this.on = -1;
        s.replaceChildren();
        this.buildRows();
      }
      if (!reuseRows || !this.cfg.scroll) {
        this.browse = null;
        clearTimeout(this.returnTimer);
        s.classList.remove('browsing');
      }
      this.plain = !this.synced || !!this.status;
      s.classList.toggle('plain', this.plain && !this.status);
      s.classList.toggle('seekable', !!this.cfg.seek && !this.plain);
      s.classList.toggle('hc', this.cfg.hAlign === 'center');
      s.classList.toggle('wrap', !!this.cfg.wrap); // long lines go on to a second row, between words
      if (!this.status) this.els.forEach((el, i) => {
        const line = this.lines[i];
        const text = this.cfg.extra ? [this.showRo && line.ro, this.showTr && line.tr].filter(Boolean).join('  ·  ') : '';
        let sub = el.querySelector('.sub');
        if (!text) { sub?.remove(); return; }
        if (!sub) {
          sub = document.createElement('div');
          sub.className = 'sub';
          el.append(sub);
        }
        if (sub.textContent !== text) sub.textContent = text;
      });
      const existing = s.querySelector('.lyr-back');
      if (!this.cfg.scroll || this.plain) existing?.remove();
      else if (!existing) {
        const back = document.createElement('button');
        back.className = 'lyr-back';
        back.innerHTML = (flow.icon ? flow.icon('chev', 12, 2.6) : '') + '지금 가사로';
        back.title = '지금 부르는 줄로 돌아가기';
        back.addEventListener('click', e => { e.stopPropagation(); this.endBrowse(); });
        back.addEventListener('mousedown', e => e.preventDefault());
        s.append(back);
      }
      this.metrics = null;
      this.measure();
      if (this.plain || this.index !== -2) this.place(this.plain ? 0 : this.index, false);
      if (!reuseRows && this.plain && !this.status) this.els.forEach(e => e.classList.add('done'));
    }

    buildRows() {
      let items;
      if (this.status === 'empty' || this.status === 'hidden') items = [];
      else if (this.status) items = [{ text: STATUS_TEXT[this.status] || '', note: true }];
      else items = this.lines.map(l => ({ ...l, text: l.text || '♪' }));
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
        el.style.opacity = '0';
        el.style.pointerEvents = 'none';
        this.stack.append(el);
        return el;
      });
    }

    measure(preview = false) {
      const s = this.stack, c = this.cfg, width = s.clientWidth;
      const m = this.metrics;
      // While dragging, scale the existing typesetting. Reflow wrapped text once on release.
      const reflow = !m || (!m.width && width) || (!preview && (m.size !== c.size || (c.wrap && m.width !== width)));
      if (reflow) {
        s.style.setProperty('--size', c.size + 'px');
        if (c.wrap) s.style.setProperty('--lw', width + 'px');
        this.heights = this.els.map(el => el.offsetHeight);
        this.widths = this.els.map(el => el.offsetWidth);
        this.metrics = { size: c.size, width };
      }
      const zoom = c.size / this.metrics.size;
      const gap = c.gap ?? 6, min = c.minFit ?? .72;
      const key = [width, zoom, min, c.dim, gap].join('/');
      if (!reflow && key === this.fitKey) return;
      this.fitKey = key;
      this.tops = [0];
      this.fits.length = this.els.length;
      for (let i = 0; i < this.els.length; i++) {
        const fit = Math.max(zoom * min, Math.min(zoom, width / Math.max(1, this.widths[i])));
        this.fits[i] = fit;
        this.tops.push(this.tops[i] + this.heights[i] * fit * c.dim + gap);
      }
    }

    /** Line under the position, with a small lead so the change lands on the beat. */
    find(pos) {
      const L = this.lines;
      let lo = 0, hi = L.length - 1, ans = -1;
      while (lo <= hi) { const m = (lo + hi) >> 1; if (L[m].t <= pos + LEAD) { ans = m; lo = m + 1; } else hi = m - 1; }
      return ans;
    }

    /** First row starting at or below y, or the end of the document. */
    rowAt(y, cur) {
      let lo = 0, hi = this.els.length;
      while (lo < hi) {
        const mid = (lo + hi) >> 1;
        if (this.topAt(mid, cur) < y) lo = mid + 1; else hi = mid;
      }
      return lo;
    }

    /** Only the visible neighbourhood and the rows leaving it need new transforms. */
    place(idx, animate) {
      const n = this.els.length;
      if (!n) return;
      const c = this.cfg, H = this.stack.clientHeight, W = this.stack.clientWidth;
      const cur = Math.max(0, Math.min(idx, n - 1));
      if (!this.metrics.width && W) this.measure(); // built under display:none
      const browsing = !!this.browse;
      // Reflow can also shorten the document while the reader is near the end.
      if (browsing) this.browse.y = Math.max(-H * .35, Math.min(this.docHeight(cur) - H * .3, this.browse.y));
      const y = browsing ? this.browse.y : this.docTop(cur);
      const first = Math.max(0, browsing ? this.rowAt(y - H / 2, cur) - 1 : cur - c.before - 2);
      const end = Math.min(n, browsing ? this.rowAt(y + H * 1.5, cur) + 1 : cur + c.after + 3);
      if (browsing) this.stack.classList.toggle('cur-above', this.tops[cur] < y);
      // The sung row can be far outside a scrolled view.
      if (!this.plain && this.on !== idx) {
        this.els[this.on]?.classList.remove('on');
        this.els[idx]?.classList.add('on');
        this.on = idx;
      }

      const move = i => {
        const el = this.els[i], r = i - cur, sc = this.scaleAt(i, cur);
        const ty = this.topAt(i, cur) - y;
        let op = 0, blur = 0;
        if (browsing) {
          if (ty + this.heights[i] * sc > -10 && ty < H + 10)
            op = this.plain || i === cur ? 1 : i < cur ? .5 : .66;
        } else if (r === 0) op = idx < 0 && !this.plain ? .55 : 1;
        else if (r < 0 && r >= -c.before) op = c.above?.[-r - 1] ?? .5;
        else if (r > 0 && r <= c.after) {
          op = c.below?.[r - 1] ?? .4;
          blur = c.blur?.[r - 1] ?? 0;
        }

        // A distant seek must not send newly exposed rows flying in from stale positions.
        let transition = 'none';
        if (animate && i >= this.first && i < this.end) {
          const delay = Math.min(Math.abs(r), 4) * 40;
          transition = animate === 'scroll' ? 'transform .22s cubic-bezier(.2, .8, .3, 1), opacity .2s ease, filter .2s ease'
            : browsing ? `transform .7s ${SPRING}, opacity .4s ease, filter .4s ease`
            : `transform .8s ${SPRING} ${delay}ms, opacity .55s ease ${delay}ms, filter .55s ease`;
        }
        el.style.transition = transition;
        el.style.transform = `translate3d(${px(this.xOf(i, sc, W))}px, ${px(ty)}px, 0) scale(${sc.toFixed(4)})`;
        el.style.opacity = op;
        el.style.pointerEvents = op > 0 ? '' : 'none';
        el.style.filter = blur ? `blur(${blur}px)` : '';
        if (!this.plain) el.classList.toggle('done', i < idx);
      };
      for (let i = this.first; i < this.end; i++) if (i < first || i >= end) move(i);
      for (let i = first; i < end; i++) move(i);
      this.first = first;
      this.end = end;
    }

    /** Lights the words of line idx: at their own times if known, else spread over the line. */
    light(idx, next) {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      const el = this.els[idx];
      if (!el) return;
      const words = [...el.querySelectorAll('.w')];
      const timed = words.length > 0 && words.every(w => w.dataset.t != null);
      const illuminate = (w, delay, duration) => {
        this.anims.push(w.querySelector('.l').animate(
          [{ opacity: 0, transform: 'translate3d(0, 2px, 0)' }, { opacity: 1, transform: 'translate3d(0, 0, 0)' }],
          { duration: reduced.matches ? 0 : duration, delay: LEAD + delay, fill: 'both', easing: 'cubic-bezier(.25, .8, .25, 1)' }));
      };
      const atWord = w => illuminate(w, +w.dataset.t - this.lineStart, Math.max(160, Math.min(700, +w.dataset.d || 200)));
      if (timed) words.forEach(atWord);
      else {
        const span = Math.max(400, (next - this.lineStart) * .86);
        const weights = words.map(w => w.textContent.length / 2 + 1);
        const total = weights.reduce((a, b) => a + b, 0) || 1;
        let acc = 0;
        words.forEach((w, k) => {
          illuminate(w, span * acc / total, Math.max(260, Math.min(520, span * weights[k] / total * 1.6)));
          acc += weights[k];
        });
      }
      // Marking the outgoing row done would also light any syllable still to come during the glide.
      const glide = this.lineStart - LEAD;
      if (this.lines[idx - 1]?.words?.some(([t]) => t >= glide)) {
        for (const w of this.els[idx - 1].querySelectorAll('.w')) if (+w.dataset.t >= glide) atWord(w);
      }
    }

    /** Puts everything at song position `pos` (ms). Returns ms until the next line (or null). */
    sync(pos, playing) {
      if (this.plain || !this.lines.length) return null;
      const now = performance.now();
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
        this.onLine?.(i);
      }
      // The timeline starts with the glide, but the first word still waits for its beat.
      // Keeping the pre-roll in the delay also avoids play() rewinding negative times on resume.
      const t = pos - this.lineStart + LEAD;
      for (const a of this.anims) {
        if (playing) {
          if (a.startTime == null || Math.abs(a.startTime - (now - t)) > 2) a.startTime = now - t;
        } else {
          a.pause();
          a.currentTime = t;
        }
      }
      const nl = this.lines[i + 1];
      return nl ? nl.t - LEAD - pos : null;
    }

    /** Re-measures (after a size change) without animating. */
    relayout(preview = false) {
      if (!this.els.length) return;
      this.measure(preview);
      this.place(this.plain ? 0 : this.index, false);
    }
  }

  flow.Lyrics = Lyrics;
})();
