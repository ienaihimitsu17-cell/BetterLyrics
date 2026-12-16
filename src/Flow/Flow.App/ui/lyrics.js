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

  // An LRC line's end is often just the next start. Never estimate silence from line length.
  // Keep the furthest vocal end when two singers overlap, and skip explicit music-note rows.
  function interludes(lines) {
    const gaps = [];
    let previous = -1, lastEnd = 0, reliable = false;
    for (let i = 0; i < lines.length; i++) {
      const l = lines[i];
      if (!l.text?.trim() || l.text.trim() === '♪') continue;
      if (reliable && l.t - lastEnd >= 6000) {
        const gap = { start: lastEnd, end: l.t, next: i };
        for (let j = previous; j < i; j++) gaps[j] = gap;
      }
      let end = 0;
      if (l.words?.length) {
        for (const [t, d, text] of l.words) {
          if (!text?.trim()) continue;
          if (!Number.isFinite(t) || !Number.isFinite(d) || d <= 0) { end = 0; break; }
          end = Math.max(end, t + d);
        }
      }
      if (!end && l.explicitEnd) end = l.e;
      reliable = end > l.t && Number.isFinite(end);
      if (reliable) lastEnd = Math.max(lastEnd, end);
      previous = i;
    }
    return gaps;
  }

  const STATUS_TEXT = { loading: '가사 찾는 중…', none: '가사를 찾지 못했어요' };

  class Lyrics {
    /**
     * @param {HTMLElement} stack  positioned container (overflow hidden)
     * @param {object} cfg  { size: px of the current line, before/after: lines shown above/below, dim: scale of the
     *   other lines, above/below: their opacity, blur: [px…] below, align: 'top'|'center' (vertical), centerAt,
     *   hAlign: 'left'|'center', gap, minFit, extra: show translation/romanization under the lines,
     *   lineWidth: target slot width from natural text width for a single-line view with an animated clip,
     *   wrap: a line too long for the width continues on a second row (between words, never inside one) }
     */
    constructor(stack, cfg) {
      this.stack = stack;
      this.cfg = cfg;
      this.lines = [];
      this.gaps = [];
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
        const i = this.lineAt(e.target);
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
        if (!this.scrollFrame) this.scrollFrame = requestAnimationFrame(() => {
          this.scrollFrame = 0;
          if (this.browse) this.place(this.index, 'scroll');
        });
        this.armReturn(2600);
      }, { passive: false });
      stack.addEventListener('mousemove', () => { if (this.browse) this.armReturn(2600); });
      stack.addEventListener('mouseleave', () => { if (this.browse) this.armReturn(1200); });
    }

    lineAt(target) {
      if (this.plain) return -1;
      if (this.gap && target.closest('.interlude')) return this.gap.next;
      return this.els.indexOf(target.closest('.ln'));
    }

    armReturn(ms) {
      clearTimeout(this.returnTimer);
      if (this.plain) return; // nothing is being sung: stay where the reader is
      this.returnTimer = setTimeout(() => this.endBrowse(), ms);
    }

    /** Back to following the song: the view glides to the current line. */
    endBrowse() {
      clearTimeout(this.returnTimer);
      cancelAnimationFrame(this.scrollFrame);
      this.scrollFrame = 0;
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
      // A better timed source can arrive while the user is reading ahead. Anchor
      // that view to a timestamp, since the new version may split the lines differently.
      let anchor;
      if (this.browse && this.synced && data?.synced && data.key && data.key === this.key) {
        const cur = Math.max(0, this.index);
        const row = Math.min(this.lines.length - 1, this.rowAt(this.browse.y, cur));
        anchor = { time: this.lines[row].t, top: this.topAt(row, cur) - this.browse.y };
      }
      const upgrade = data?.key && data.key === this.key && this.synced && !this.status &&
        data.synced && data.status === 'ok' && data.lines?.length;
      const same = upgrade && data.lines.length === this.lines.length && data.lines.every((l, i) => {
        const old = this.lines[i];
        return l.text === old.text && l.side === old.side && l.bg === old.bg;
      });
      const outgoing = upgrade && !same && !this.cfg.lineOnly ? this.snapshot() : null;
      const previous = this.lines;
      this.key = data?.key;
      this.lines = (data && data.lines) || [];
      this.synced = !!(data && data.synced);
      this.status = !data ? 'empty' : data.status === 'ok' ? (this.lines.length ? null : 'none') : data.status;
      this.offset = (data && data.offset) || 0;
      this.gap = null;
      this.gaps = this.synced && !this.status ? interludes(this.lines) : [];
      this.stack.classList.remove('in-gap', 'gap-static');
      if (same && !this.cfg.lineOnly) {
        // Preserve the actual rows, selection and scroll position. Re-segment
        // only the words whose provider supplied different syllables.
        this.anims.forEach(a => a.cancel());
        this.anims = [];
        this.lines.forEach((line, i) => {
          const old = previous[i].words;
          const words = line.words;
          if (!old?.length && !words?.length) return;
          const main = this.els[i].querySelector('.main');
          if (old?.length && old.length === words?.length && old.every((w, k) => w[2] === words[k][2])) {
            let k = 0;
            for (const [t, d, text] of words) {
              if (!text.trim()) continue;
              const word = main.children[k++];
              word.dataset.t = t; word.dataset.d = d;
            }
          } else {
            main.replaceChildren();
            this.fillWords(main, { ...line, text: line.text || '♪' });
          }
        });
      }
      if (same) this.index = -2;
      this.build(!!same);
      if (outgoing) this.fadeRows(outgoing);
      if (anchor && !this.plain) {
        const row = Math.max(0, this.find(anchor.time, 0));
        this.browse = { y: this.tops[row] - anchor.top };
        this.stack.classList.add('browsing');
        this.armReturn(2600);
      }
    }

    // Keep just the visible rows for a short dissolve. Both layers use the
    // current playhead; the replacement runs its own word clock immediately.
    snapshot() {
      if (reduced.matches || this.browse || !flow.player?.visible || !flow.player.song?.playing || !this.stack.clientHeight) return null;
      const layer = document.createElement('div');
      layer.inert = true;
      layer.style.cssText = 'position:absolute;inset:0;pointer-events:none';
      for (let i = this.first; i < this.end; i++) {
        const el = this.els[i];
        const style = getComputedStyle(el);
        if (+style.opacity < .01) continue;
        const copy = el.cloneNode(true);
        copy.style.transition = 'none';
        copy.style.transform = style.transform;
        copy.style.opacity = style.opacity;
        if (el.classList.contains('on')) {
          const lights = el.querySelectorAll('.l');
          copy.querySelectorAll('.l').forEach((w, k) => w.style.opacity = getComputedStyle(lights[k]).opacity);
        }
        layer.append(copy);
      }
      return layer.childElementCount ? layer : null;
    }

    fadeRows(layer) {
      this.stack.append(layer);
      const timing = { duration: 200, easing: 'ease-out' };
      const out = layer.animate([{ opacity: 1 }, { opacity: 0 }], timing);
      out.onfinish = out.oncancel = () => layer.remove();
      const rows = this.els;
      queueMicrotask(() => {
        if (rows !== this.els || !layer.isConnected) return;
        for (let i = this.first; i < this.end; i++)
          if (+rows[i].style.opacity) rows[i].animate([{ opacity: 0 }, {}], timing);
      });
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
        this.indicator = null;
      }
      if (!this.gaps.length && this.indicator) {
        this.indicator.remove();
        this.indicator = null;
      }
      if (this.gaps.length && !this.indicator) {
          const dots = this.indicator = document.createElement('div');
          dots.className = 'interlude';
          dots.setAttribute('aria-label', '간주');
          dots.innerHTML = '<i></i><i></i><i></i><span></span>';
          s.append(dots);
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
        back.ariaLabel = '지금 부르는 줄로 돌아가기';
        back.addEventListener('click', e => { e.stopPropagation(); this.endBrowse(); });
        back.addEventListener('mousedown', e => e.preventDefault());
        s.append(back);
      }
      this.metrics = null;
      this.measure();
      if (this.plain || this.index !== -2) this.place(this.plain ? 0 : this.index, false);
      if (!reuseRows && this.plain && !this.status) this.els.forEach(e => e.classList.add('done'));
    }

    fillWords(main, item) {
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
        if (this.cfg.lineOnly) main.textContent = item.text;
        else this.fillWords(main, item);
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
        // A pill changes size to fit the next line. Size even the hidden rows for
        // their own destinations so the glide never starts at the previous fit.
        const slot = c.lineWidth?.(this.widths[i]) ?? width;
        const fit = Math.max(zoom * min, Math.min(zoom, slot / Math.max(1, this.widths[i])));
        this.fits[i] = fit;
        this.tops.push(this.tops[i] + this.heights[i] * fit * c.dim + gap);
      }
    }

    // Drag previews use the actual timestamp and the same verified gaps as playback.
    previewAt(ms) {
      if (this.plain) return '';
      const pos = ms + this.offset;
      const i = this.find(pos, 0);
      return pos >= this.gaps[i]?.start ? '간주' : this.lines[i]?.text || '';
    }

    /** Line under the position, with a small lead so the change lands on the beat. */
    find(pos, lead = this.cfg.lineOnly ? 0 : LEAD) {
      const L = this.lines;
      let lo = 0, hi = L.length - 1, ans = -1;
      while (lo <= hi) { const m = (lo + hi) >> 1; if (L[m].t <= pos + lead) { ans = m; lo = m + 1; } else hi = m - 1; }
      const gap = this.gaps[ans];
      return gap && pos >= gap.start ? gap.next - 1 : ans;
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

    // find() returns the last row at a timestamp. Two singers can enter together.
    duetAt(i) {
      return i > 0 && this.synced && this.lines[i]?.t === this.lines[i - 1]?.t && this.right[i] !== this.right[i - 1];
    }

    /** Only the visible neighbourhood and the rows leaving it need new transforms. */
    place(idx, animate) {
      const n = this.els.length;
      if (!n) return;
      const c = this.cfg, H = this.stack.clientHeight, W = this.stack.clientWidth;
      const duet = !this.plain && !this.gap && this.duetAt(idx);
      const inlinePair = duet && !c.before && !c.after && !this.browse;
      const cur = duet && !c.before && c.after && !this.browse ? idx - 1 : Math.max(0, Math.min(idx, n - 1));
      if (!this.metrics.width && W) this.measure(); // built under display:none
      const browsing = !!this.browse;
      // Reflow can also shorten the document while the reader is near the end.
      if (browsing) this.browse.y = Math.max(-H * .35, Math.min(this.docHeight(cur) - H * .3, this.browse.y));
      const y = browsing ? this.browse.y : this.docTop(cur);
      const gap = !browsing && this.gap;
      const inline = gap && (!c.after || H < c.size * 2.25);
      const dotY = c.align === 'center' ? H * (c.centerAt ?? .38) : this.anchor(cur) + c.size * .65;
      if (this.indicator) {
        this.stack.classList.toggle('in-gap', !!gap);
        if (gap) {
          this.indicator.classList.toggle('inline', inline);
          this.indicator.classList.toggle('right', !!this.right[gap.next]);
          this.indicator.style.top = px(dotY) + 'px';
        }
      }
      const first = Math.max(0, browsing ? this.rowAt(y - H / 2, cur) - 1 : cur - c.before - 2);
      const end = Math.min(n, browsing ? this.rowAt(y + H * 1.5, cur) + 1 : cur + c.after + 3);
      if (browsing) this.stack.classList.toggle('cur-above', this.tops[cur] < y);
      // The sung row can be far outside a scrolled view.
      if (!this.plain) {
        if (this.on !== idx || this.paired !== duet) {
          this.els[this.on]?.classList.remove('on');
          if (this.paired) this.els[this.on - 1]?.classList.remove('on');
          this.els[idx]?.classList.add('on');
          if (duet) this.els[idx - 1]?.classList.add('on');
          this.on = idx;
          this.paired = duet;
        }
      }

      const move = i => {
        const el = this.els[i], r = i - cur;
        let sc = this.scaleAt(i, cur), ty = this.topAt(i, cur) - y;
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

        const singing = duet && (i === idx - 1 || i === idx);
        const rowWidth = c.lineWidth?.(this.widths[inlinePair && singing ? idx : i]) ?? W;
        let x = this.xOf(i, sc, rowWidth);
        if (singing) {
          op = 1;
          blur = 0;
          if (inlinePair) {
            const slot = Math.max(1, (rowWidth - 8) / 2);
            sc = Math.max(.8, Math.min(this.fits[i], slot / Math.max(1, this.widths[i])));
            x = this.right[i] ? rowWidth - Math.min(slot, this.widths[i] * sc) : 0;
            ty = Math.max(0, (H - this.heights[i] * sc) / 2);
            el.style.clipPath = `inset(0 ${Math.max(0, this.widths[i] - slot / sc)}px 0 0)`;
          }
        }
        if ((!inlinePair || !singing) && el.style.clipPath) el.style.clipPath = '';
        if (gap) {
          if (inline) {
            if (r >= 0) op = 0;
          } else if (r <= 0) {
            sc = c.dim * this.fits[i];
            ty = dotY - c.size * .65 + this.tops[i] - this.tops[cur + 1];
            op = 1 - r <= c.before && this.lines[i].text ? (c.above?.[-r] ?? .4) * .8 : 0;
          } else {
            ty = dotY + c.size * .65 + (c.gap ?? 6) + this.tops[i] - this.tops[cur + 1];
            if (r === 1) { op = .92; blur = 0; }
          }
        }
        if (this.indicator) el.classList.toggle('upcoming', !!gap && !inline && r === 1);

        // A distant seek must not send newly exposed rows flying in from stale positions.
        let transition = 'none';
        if (animate && i >= this.first && i < this.end) {
          const delay = Math.min(Math.abs(r), 4) * 40;
          transition = animate === 'scroll' ? 'transform .22s cubic-bezier(.2, .8, .3, 1), opacity .2s ease, filter .2s ease'
            : browsing ? `transform .7s ${SPRING}, opacity .4s ease, filter .4s ease`
            : `transform .8s ${SPRING} ${delay}ms, opacity .55s ease ${delay}ms, filter .55s ease`;
        }
        el.style.transition = transition;
        el.style.transform = `translate3d(${px(x)}px, ${px(ty)}px, 0) scale(${sc.toFixed(4)})`;
        el.style.opacity = op;
        el.style.pointerEvents = op > 0 ? '' : 'none';
        el.style.filter = blur ? `blur(${blur}px)` : '';
        if (!this.plain) el.classList.toggle('done', (i < idx && !singing) || (!!this.gap && i === idx));
      };
      for (let i = this.first; i < this.end; i++) if (i < first || i >= end) move(i);
      for (let i = first; i < end; i++) move(i);
      this.first = first;
      this.end = end;
      this.onPlaced?.();
    }

    /** Lights the words of line idx: at their own times if known, else spread over the line. */
    light(idx, next) {
      this.anims.forEach(a => a.cancel());
      this.anims = [];
      const el = this.els[idx];
      if (!el) return;
      const illuminate = (w, delay, duration) => {
        this.anims.push(w.querySelector('.l').animate(
          [{ opacity: 0, transform: 'translate3d(0, 2px, 0)' }, { opacity: 1, transform: 'translate3d(0, 0, 0)' }],
          { duration: reduced.matches ? 0 : duration, delay: LEAD + delay, fill: 'both', easing: 'cubic-bezier(.25, .8, .25, 1)' }));
      };
      const atWord = w => illuminate(w, +w.dataset.t - this.lineStart, Math.max(160, Math.min(700, +w.dataset.d || 200)));
      const first = this.duetAt(idx) ? idx - 1 : idx;
      for (let i = first; i <= idx; i++) {
        const words = [...this.els[i].querySelectorAll('.w')];
        const timed = words.length > 0 && words.every(w => w.dataset.t != null);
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
      }
      // Marking the outgoing row done would also light any syllable still to come during the glide.
      const glide = this.lineStart - LEAD;
      if (this.lines[first - 1]?.words?.some(([t]) => t >= glide)) {
        for (const w of this.els[first - 1].querySelectorAll('.w')) if (+w.dataset.t >= glide) atWord(w);
      }
    }

    /** Puts everything at song position `pos` (ms). Returns ms until the next line (or null). */
    sync(pos, playing, rate = 1) {
      if (this.plain || !this.lines.length) return null;
      const now = performance.now();
      pos += this.offset;
      const i = this.find(pos);
      const candidate = this.gaps[i];
      const gap = candidate && pos >= candidate.start ? candidate : null;
      if (this.indicator) this.stack.classList.toggle('gap-static', !playing && !!(gap || this.gap));
      if (i !== this.index || gap !== this.gap) {
        const animate = !this.cfg.lineOnly && this.index !== -2 && (playing || (!gap && !this.gap));
        this.index = i;
        this.gap = gap;
        if (gap) this.indicator.lastElementChild.textContent = this.lines[gap.next].text;
        this.place(i, animate);
        this.lineStart = i >= 0 ? this.lines[i].t : 0;
        const next = i + 1 < this.lines.length ? this.lines[i + 1].t : this.lineStart + 5000;
        if (!this.cfg.lineOnly && i >= 0 && !gap) this.light(i, next);
        else { this.anims.forEach(a => a.cancel()); this.anims = []; }
        this.onLine?.(i);
      }
      // The timeline starts with the glide, but the first word still waits for its beat.
      // Keeping the pre-roll in the delay also avoids play() rewinding negative times on resume.
      const t = pos - this.lineStart + LEAD;
      for (const a of this.anims) {
        if (a.playbackRate !== rate) a.playbackRate = rate;
        if (playing) {
          const start = now - t / rate;
          if (a.startTime == null || Math.abs(a.startTime - start) > 2) a.startTime = start;
        } else {
          a.pause();
          a.currentTime = t;
        }
      }
      const nl = this.lines[i + 1];
      let wake = nl ? nl.t - (this.cfg.lineOnly ? 0 : LEAD) : Infinity;
      if (gap && !this.cfg.lineOnly) {
        const quarter = (gap.end - gap.start) / 4;
        const count = Math.min(3, Math.floor((pos - gap.start) / quarter));
        for (let k = 0; k < 3; k++) this.indicator.children[k].classList.toggle('lit', k < count);
        if (count < 3) wake = Math.min(wake, gap.start + (count + 1) * quarter);
      } else if (!gap && candidate) wake = Math.min(wake, candidate.start);
      this.nextWake = wake;
      return Number.isFinite(wake) ? wake - pos : null;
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
