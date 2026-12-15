// Background moods (설정 → 화면 → 배경 무드): album colours with the blurred cover, a slowly flowing gradient,
// colours of the time of day, or one calm colour with film grain. Used by every screen that has a background.
(() => {
  // Colours for the time-of-day mood: dawn, morning, day, sunset, night.
  const TIMES = [
    { from: 0, name: '새벽', bg: 'radial-gradient(ellipse 80% 70% at 30% 20%, #6C7BD8 0, transparent 60%), radial-gradient(ellipse 70% 60% at 80% 90%, #3D2F6E 0, transparent 60%), #1D2547' },
    { from: 6, name: '아침', bg: 'radial-gradient(ellipse 80% 70% at 25% 20%, #F2B48C 0, transparent 60%), radial-gradient(ellipse 70% 60% at 80% 85%, #7DA6D9 0, transparent 60%), #4A5A7A' },
    { from: 11, name: '낮', bg: 'radial-gradient(ellipse 80% 70% at 30% 15%, #7FC3E6 0, transparent 60%), radial-gradient(ellipse 70% 60% at 75% 90%, #4F7FB8 0, transparent 60%), #2D4E73' },
    { from: 16, name: '노을', bg: 'radial-gradient(ellipse 80% 70% at 30% 25%, #E0705A 0, transparent 60%), radial-gradient(ellipse 70% 60% at 75% 90%, #7A3361 0, transparent 60%), #3A1D33' },
    { from: 20, name: '밤', bg: 'radial-gradient(ellipse 80% 70% at 30% 20%, #3B4C9A 0, transparent 60%), radial-gradient(ellipse 70% 60% at 80% 85%, #2A1F55 0, transparent 60%), #0F1430' },
  ];
  const timeOf = d => {
    const h = d.getHours();
    let t = TIMES[TIMES.length - 1];
    for (const x of TIMES) if (h >= x.from) t = x;
    return t;
  };
  flow.timeOfDay = () => timeOf(new Date());

  /** Builds the mood layers inside `el` and keeps them following the song and the settings. */
  flow.mood = (el, opts = {}) => {
    el.classList.add('mood');
    el.innerHTML = '<div class="base"></div><div class="art"></div><div class="art"></div><div class="flowing"></div><div class="timed"></div><div class="grain"></div><div class="shade"></div>';
    const arts = el.querySelectorAll('.art');
    let flip = 0, lastArt = null, revision = 0;
    const setArt = url => {
      if (url === lastArt) return;
      lastArt = url;
      const request = ++revision;
      if (!url) { arts.forEach(a => a.classList.remove('on')); return; }
      const css = `url("${url.replace(/"/g, '%22')}")`;
      const img = new Image();
      img.onload = () => {
        if (request !== revision) return;
        flip = 1 - flip;
        arts[flip].style.backgroundImage = css;
        arts[flip].classList.add('on');
        arts[1 - flip].classList.remove('on');
      };
      img.src = url;
    };
    const setTime = () => { el.querySelector('.timed').style.setProperty('--time-bg', timeOf(new Date()).bg); };
    setTime();
    setInterval(setTime, 5 * 60 * 1000);
    // The foreground cover stays sharp. A blurred layer only needs the cached thumbnail.
    const background = song => setArt(el.dataset.mood === 'album' ? song?.smallArt || song?.art || null : null);
    const apply = theme => {
      const mood = opts.fixed || theme.mood || 'album';
      if (el.dataset.mood !== mood) {
        el.dataset.mood = mood;
        background(flow.player.song);
      }
      const blur = 18 + (theme.blur ?? 60) * .5; // 18–68 px
      el.style.setProperty('--mood-blur', (opts.blurScale ? blur * opts.blurScale : blur) + 'px');
    };
    flow.player.on('theme', (t, prev) => { if (t.mood !== prev.mood || t.blur !== prev.blur) apply(t); });
    flow.player.on('song', m => { flow.applyPalette(el, m.palette); background(m); });
    apply(flow.player.theme || {});
    if (flow.player.song) flow.applyPalette(el, flow.player.song.palette);
    return el;
  };
})();
