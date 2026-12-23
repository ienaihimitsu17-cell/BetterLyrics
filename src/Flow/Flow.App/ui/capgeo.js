// Where the C game caption sits on its monitor. Shared by caption.html (the click-through
// caption over the game) and capedit.html (moving it), so the two always agree.
// Layout from Flow: sw, sh = the monitor, maxW, h = the largest caption box (all CSS px);
// x, y = fractions of the monitor for the center of the line being sung; size = px.
(() => {
  const CENTER = .4;  // the sung line's center, as a fraction of the lyrics stack
  const EDGE = .2;    // its center stays this far from the monitor's sides

  flow.captionCfg = size => ({ lineOnly: true, size, before: 0, after: 1, dim: .7, above: [], below: [.62], blur: [0],
    align: 'center', centerAt: CENTER, hAlign: 'center', gap: Math.round(size * .3), minFit: .6, extra: true, wrap: true });

  // The box grows with the line size (as Flow's CaptionSurface.Box does) so the next line still fits.
  flow.captionHeight = (m, size) => m.h0 ? Math.min(m.sh, Math.round(m.h0 * Math.max(1, size / 30))) : m.h;

  // From the top of the caption box to the sung line's center.
  flow.captionLine = stack => stack.offsetTop + stack.clientHeight * CENTER;

  // The box for a layout: off to one side the lines wrap sooner instead of running off the monitor.
  flow.captionBox = (m, lineOff) => {
    const cx = Math.max(EDGE, Math.min(1 - EDGE, m.x)) * m.sw;
    // In 16 px steps, so dragging along an edge re-wraps the lines only now and then.
    const w = Math.max(1, Math.min(m.maxW, Math.floor((2 * Math.min(cx, m.sw - cx) - 24) / 16) * 16));
    const top = Math.max(0, Math.min(m.sh - m.h, m.y * m.sh - lineOff));
    return { left: cx - w / 2, top, w, h: m.h };
  };

  // The fractions (within the same limits) that put the sung line's center at cx, cy.
  flow.captionAt = (m, cx, cy, lineOff) => {
    const x = Math.max(EDGE, Math.min(1 - EDGE, cx / m.sw));
    const top = Math.max(0, Math.min(m.sh - m.h, cy - lineOff));
    return { x, y: (top + lineOff) / m.sh };
  };

  // The painted rows inside the box, rounded out for the glyph shadow and fractional DPI,
  // and symmetric around the box's center so lines of different lengths don't shift it.
  flow.captionCrop = (lyr, cap) => {
    const box = cap.getBoundingClientRect();
    const rows = lyr.els.slice(lyr.first, lyr.end).filter(el => +el.style.opacity);
    if (lyr.gap) rows.push(...lyr.indicator.querySelectorAll(lyr.indicator.classList.contains('inline') ? 'i,span' : 'i'));
    if (!rows.length || !box.width) return null;
    let half = 0, top = box.height, bottom = 0;
    const cx = box.left + box.width / 2;
    for (const el of rows) {
      const r = el.getBoundingClientRect();
      half = Math.max(half, cx - r.left, r.right - cx);
      top = Math.min(top, r.top - box.top);
      bottom = Math.max(bottom, r.bottom - box.top);
    }
    const w = Math.min(box.width, Math.ceil((half + 20) / 16) * 32);
    top = Math.max(0, Math.floor((top - 20) / 8) * 8);
    const h = Math.min(box.height, Math.ceil((bottom + 20) / 8) * 8) - top;
    return h > 0 ? { left: (box.width - w) / 2, top, w, h } : null;
  };
})();
