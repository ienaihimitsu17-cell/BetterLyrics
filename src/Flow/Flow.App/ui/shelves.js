// Shared by the music panel and Home. Only overflowing shelves need horizontal controls.
(() => {
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  let frame;
  const stop = () => cancelAnimationFrame(frame);
  flow.on('visible', m => { if (!m.value) stop(); });
  function coast(row, velocity) {
    if (reduced.matches) return;
    const start = performance.now(), left = row.scrollLeft;
    const tick = now => {
      if (!row.isConnected || !row.clientWidth) return;
      const remaining = Math.exp(-Math.max(0, now - start) / 190);
      row.scrollLeft = left + velocity * 190 * (1 - remaining);
      if (Math.abs(velocity) * remaining > .015 && row.scrollLeft > 0 &&
          row.scrollLeft < row.scrollWidth - row.clientWidth) frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
  }

  function edges(row) {
    const prev = row.nextElementSibling, next = prev.nextElementSibling;
    prev.hidden = row.scrollLeft < 1;
    next.hidden = row.scrollLeft + row.clientWidth >= row.scrollWidth - 1;
  }
  const resize = new ResizeObserver(entries => {
    for (const { target } of entries) if (target.isConnected) edges(target);
  });

  flow.bindShelves = root => {
    stop();
    resize.disconnect();
    for (const row of root.querySelectorAll('.hrow, .shelf .row')) {
      const rail = document.createElement('div');
      rail.className = 'rail';
      row.replaceWith(rail);
      rail.append(row);
      for (const direction of [-1, 1]) {
        const button = document.createElement('button');
        button.className = 'rail-arrow';
        button.ariaLabel = direction < 0 ? '이전 항목' : '다음 항목';
        button.innerHTML = flow.icon('chev', 17, 2.6, button.ariaLabel);
        button.onclick = () => {
          stop();
          row.scrollBy({ left: direction * row.clientWidth * .85, behavior: reduced.matches ? 'instant' : 'smooth' });
        };
        rail.append(button);
      }
      resize.observe(row);
      row.addEventListener('scroll', () => edges(row));
      rail.addEventListener('wheel', e => {
        if (e.ctrlKey || e.shiftKey || Math.abs(e.deltaX) >= Math.abs(e.deltaY)) return;
        stop();
        const dy = e.deltaY * (e.deltaMode === 1 ? 32 : e.deltaMode === 2 ? row.clientWidth : 1);
        if (dy < 0 ? row.scrollLeft < 1 : row.scrollLeft + row.clientWidth >= row.scrollWidth - 1) return;
        e.preventDefault();
        row.scrollLeft += dy;
      }, { passive: false });

      let drag, suppress;
      row.addEventListener('pointerdown', e => {
        stop();
        suppress = false;
        if (e.button || !e.isPrimary || row.scrollWidth <= row.clientWidth ||
            e.clientY >= row.getBoundingClientRect().top + row.clientHeight) return;
        drag = { id: e.pointerId, x: e.clientX, y: e.clientY, left: row.scrollLeft, time: e.timeStamp, velocity: 0 };
        // Capture on the item initially so an ordinary click keeps its original target.
        e.target.setPointerCapture(e.pointerId);
      });
      row.addEventListener('pointermove', e => {
        if (!drag || drag.id !== e.pointerId) return;
        const dx = drag.x - e.clientX;
        if (!suppress) {
          if (Math.abs(dx) < 5 || Math.abs(dx) < Math.abs(drag.y - e.clientY)) return;
          suppress = true;
          row.classList.add('swiping');
        }
        const before = row.scrollLeft;
        row.scrollLeft = drag.left + dx;
        const v = (row.scrollLeft - before) / Math.max(1, e.timeStamp - drag.time);
        drag.velocity = .35 * drag.velocity + .65 * Math.max(-3, Math.min(3, v));
        drag.time = e.timeStamp;
      });
      const finish = e => {
        if (!drag || drag.id !== e.pointerId) return;
        if (suppress && e.type === 'pointerup' && e.timeStamp - drag.time < 80) coast(row, drag.velocity);
        drag = null;
        row.classList.remove('swiping');
      };
      for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) row.addEventListener(type, finish);
      row.addEventListener('click', e => {
        if (suppress && e.detail) { e.preventDefault(); e.stopPropagation(); }
      }, true);
    }
  };
})();
