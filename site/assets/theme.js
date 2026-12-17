// Every page loads this in its head: it sets the theme before the first paint, then wires the theme button, the
// small-screen menu, the copy buttons that name what they copy, the place in an article, and December's snow.
(() => {
  const root = document.documentElement;
  const stored = (key) => {
    try {
      return localStorage.getItem(key);
    } catch {
      return null;
    }
  };
  // Without browser storage a choice still holds for the open page.
  const store = (key, value) => {
    try {
      localStorage.setItem(key, value);
    } catch {}
  };

  const light = matchMedia('(prefers-color-scheme: light)');
  const themes = ['light', 'dark'];
  const ground = { light: '#ffffff', dark: '#131416' };
  let chosen = themes.find((theme) => theme === stored('acta-theme'));
  const applyTheme = () => {
    root.dataset.theme = chosen ?? (light.matches ? 'light' : 'dark');
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', ground[root.dataset.theme]);
  };
  applyTheme();
  light.addEventListener('change', applyTheme);

  // Snow falls from 6 December, Saint Nicholas, to the end of the year. ?holiday=1 and ?holiday=0 show the site
  // inside and outside those days.
  const now = new Date();
  const preview = new URLSearchParams(location.search).get('holiday');
  const season = preview === '1' || (preview !== '0' && now.getMonth() === 11 && now.getDate() >= 6);
  const year = now.getFullYear();
  let snowing = season && (preview === '1' || stored('acta-holiday') !== `off-${year}`);
  if (season) root.dataset.holidaySeason = '';
  if (snowing) root.dataset.holiday = 'on';

  addEventListener('DOMContentLoaded', () => {
    for (const button of document.querySelectorAll('[data-theme-toggle]')) {
      button.addEventListener('click', () => {
        chosen = root.dataset.theme === 'dark' ? 'light' : 'dark';
        store('acta-theme', chosen);
        applyTheme();
      });
    }

    // The menu closes on a click elsewhere, on a link followed, and on Escape.
    const menu = document.querySelector('.menu');
    document.addEventListener('click', (event) => {
      if (!menu.contains(event.target) || event.target.closest('a')) menu.open = false;
    });
    document.addEventListener('keydown', (event) => {
      if (event.key !== 'Escape' || !menu.open) return;
      menu.open = false;
      menu.querySelector('summary').focus();
    });

    for (const button of document.querySelectorAll('[data-copy-target]')) {
      const label = button.textContent;
      let timer;
      button.addEventListener('click', async () => {
        try {
          await navigator.clipboard.writeText(document.querySelector(button.dataset.copyTarget).textContent);
        } catch {
          return;
        }
        button.textContent = 'Copied';
        clearTimeout(timer);
        timer = setTimeout(() => (button.textContent = label), 1600);
      });
    }

    const contents = document.querySelector('.article > .contents');
    if (contents) follow(contents);
    if (season) snow();
  });

  // An article's contents mark the section on the screen.
  function follow(contents) {
    const links = [...contents.querySelectorAll('a')];
    const sections = links.map((link) => document.getElementById(link.hash.slice(1)));
    let asked = 0;
    const mark = () => {
      asked = 0;
      // The last section can be too short to reach the line, so it is marked once the article's end is on the screen.
      const ended = contents.parentElement.getBoundingClientRect().bottom <= innerHeight;
      const at = ended ? links.length - 1 : sections.findLastIndex((section) => section.getBoundingClientRect().top < innerHeight * 0.35);
      links.forEach((link, i) => (i === at ? link.setAttribute('aria-current', 'location') : link.removeAttribute('aria-current')));
    };
    for (const event of ['scroll', 'resize']) addEventListener(event, () => (asked ||= requestAnimationFrame(mark)), { passive: true });
    mark();
  }

  function snow() {
    const calm = matchMedia('(prefers-reduced-motion: reduce)');
    const buttons = [...document.querySelectorAll('[data-snow-toggle]')];
    const canvas = document.createElement('canvas');
    canvas.className = 'snow';
    canvas.setAttribute('aria-hidden', 'true');
    document.body.prepend(canvas);
    const ctx = canvas.getContext('2d');
    const between = (from, to) => from + Math.random() * (to - from);

    // Three sizes: dots, small crystals, and large crystals with branches.
    const sizes = [
      { radius: [1.1, 2.2], fall: [0.22, 0.4], sway: [0.2, 0.4], alpha: [0.22, 0.44], spin: 0.003 },
      { radius: [2.6, 4.1], fall: [0.36, 0.6], sway: [0.2, 0.4], alpha: [0.32, 0.52], spin: 0.003 },
      { radius: [4.4, 6.8], fall: [0.56, 0.9], sway: [0.4, 0.66], alpha: [0.42, 0.64], spin: 0.0045 },
    ];
    const flakes = Array.from({ length: Math.max(32, Math.min(64, Math.round(innerWidth / 24))) }, (_, i) => {
      const size = i % 5 === 0 ? 2 : i % 2 === 0 ? 1 : 0;
      const { radius, fall, sway, alpha, spin } = sizes[size];
      return {
        size,
        x: between(0, innerWidth),
        y: between(0, innerHeight),
        radius: between(...radius),
        fall: between(...fall),
        drift: between(-0.11, 0.11),
        sway: between(...sway),
        phase: between(0, Math.PI * 2),
        pace: between(0.008, 0.018),
        alpha: between(...alpha),
        turn: between(0, Math.PI),
        spin: between(-spin, spin),
      };
    });

    const crystal = ({ x, y, radius, turn, size }) => {
      ctx.save();
      ctx.translate(x, y);
      ctx.rotate(turn);
      ctx.lineWidth = size === 2 ? 0.95 : 0.8;
      ctx.beginPath();
      for (let arm = 0; arm < 6; arm++) {
        ctx.rotate(Math.PI / 3);
        ctx.moveTo(0, 0);
        ctx.lineTo(radius, 0);
        if (size < 2) continue;
        for (const side of [-0.65, 0.65]) {
          ctx.moveTo(radius * 0.62, 0);
          ctx.lineTo(radius * (0.62 + 0.32 * Math.cos(side)), radius * 0.32 * Math.sin(side));
        }
      }
      ctx.stroke();
      ctx.restore();
    };

    const draw = (advance) => {
      // Page pixels, not the screen's: redrawn every frame at a zoomed or high-density screen's own resolution, a
      // canvas this size starved scrolling on integrated graphics. Flakes are soft shapes and lose little.
      if (canvas.width !== innerWidth || canvas.height !== innerHeight) Object.assign(canvas, { width: innerWidth, height: innerHeight });
      ctx.clearRect(0, 0, innerWidth, innerHeight);
      ctx.lineCap = 'round';
      const day = root.dataset.theme === 'light';
      ctx.fillStyle = ctx.strokeStyle = day ? 'rgb(74, 118, 168)' : 'rgb(220, 236, 255)';
      for (const flake of flakes) {
        if (advance) {
          flake.phase += flake.pace;
          flake.turn += flake.spin;
          flake.x += flake.drift + Math.sin(flake.phase) * flake.sway;
          flake.y += flake.fall;
          if (flake.y > innerHeight + 12) Object.assign(flake, { x: between(0, innerWidth), y: -12 });
          if (flake.x < -12) flake.x = innerWidth + 12;
          if (flake.x > innerWidth + 12) flake.x = -12;
        }
        ctx.globalAlpha = day ? flake.alpha * 0.72 : flake.alpha;
        if (flake.size) crystal(flake);
        else {
          ctx.beginPath();
          ctx.arc(flake.x, flake.y, flake.radius, 0, Math.PI * 2);
          ctx.fill();
        }
      }
    };

    let frame;
    const tick = () => {
      draw(true);
      frame = requestAnimationFrame(tick);
    };
    const sync = () => {
      cancelAnimationFrame(frame);
      if (snowing) root.dataset.holiday = 'on';
      else delete root.dataset.holiday;
      for (const button of buttons) {
        button.setAttribute('aria-pressed', String(snowing));
        button.title = `December snowfall: ${snowing ? 'on' : 'off'}`;
      }
      if (snowing && !calm.matches) tick();
    };
    for (const button of buttons) {
      button.addEventListener('click', () => {
        snowing = !snowing;
        store('acta-holiday', `${snowing ? 'on' : 'off'}-${year}`);
        sync();
      });
    }
    calm.addEventListener('change', sync);
    sync();
  }
})();
