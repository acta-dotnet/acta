// The home page: its tabs, its copy buttons, the database picker, and the recovery demo. The markup is the finished
// state of each, so the page reads whole without this script.
(() => {
  const calm = matchMedia('(prefers-reduced-motion: reduce)');

  // Each tab list shows one panel at a time, with arrow keys between its tabs. A link to a panel opens its tab.
  for (const tablist of document.querySelectorAll('.tabs')) {
    const tabs = [...tablist.querySelectorAll('[role="tab"]')];
    const panelOf = (tab) => document.getElementById(tab.getAttribute('aria-controls'));
    const animate = !tablist.closest('#dashboard');
    const select = (tab, entering) => {
      for (const other of tabs) {
        const on = other === tab;
        other.setAttribute('aria-selected', String(on));
        other.tabIndex = on ? 0 : -1;
        panelOf(other).hidden = !on;
        panelOf(other).classList.toggle('entering', on && entering && animate);
      }
    };
    const open = () => {
      const tab = tabs.find((candidate) => '#' + candidate.getAttribute('aria-controls') === location.hash);
      if (!tab) return;
      select(tab, false);
      requestAnimationFrame(() => tablist.scrollIntoView({ behavior: 'instant' }));
    };
    tablist.hidden = false;
    select(tabs[0], false);
    open();
    addEventListener('hashchange', open);
    for (const tab of tabs) {
      tab.addEventListener('click', () => select(tab, true));
      tab.addEventListener('keydown', (event) => {
        const at = tabs.indexOf(tab);
        const to = { ArrowRight: at + 1, ArrowLeft: at - 1, Home: 0, End: tabs.length - 1 }[event.key];
        if (to === undefined) return;
        event.preventDefault();
        const next = tabs[(to + tabs.length) % tabs.length];
        select(next, true);
        next.focus();
      });
    }
  }

  // Warm the active theme's dashboard screenshots so switching tabs paints immediately without flicker.
  const dashboard = document.getElementById('dashboard');
  if (dashboard) {
    const warmed = new Map();
    const warm = () => {
      const theme = document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light';
      for (const img of dashboard.querySelectorAll(`.shot[data-theme="${theme}"] img`)) {
        img.loading = 'eager';
        img.decoding = 'sync';
        const src = img.getAttribute('src');
        if (!src || warmed.has(src)) continue;
        const preload = new Image();
        preload.decoding = 'sync';
        preload.src = src;
        preload.decode?.().catch(() => {});
        warmed.set(src, preload);
      }
    };
    warm();
    new MutationObserver(warm).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
  }

  // A copy button holds its mark and a confirmation; the style sheet shows one of them.
  for (const button of document.querySelectorAll('[data-copy], [data-copy-from]')) {
    button.addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(button.dataset.copy ?? document.querySelector(button.dataset.copyFrom).textContent);
      } catch {
        return;
      }
      button.dataset.copied = '';
      setTimeout(() => delete button.dataset.copied, 1600);
    });
  }

  // Get started opens on the database picked here.
  const go = document.querySelector('[data-start]');
  for (const choice of document.querySelectorAll('.pick input')) {
    const carry = () => {
      if (choice.checked) go.href = choice.value === 'sqlite' ? '/start' : `/start?db=${choice.value}`;
    };
    choice.addEventListener('change', carry);
    carry();
  }

  // The recovery demo: a worker stops in the last step and a second worker finishes the job.
  const demo = document.querySelector('.demo');
  const part = (name) => demo.querySelector(`[data-demo-${name}]`);
  const button = part('button');
  const show = ([state, , title, text, badge]) => {
    demo.dataset.run = state;
    part('title').textContent = title;
    part('text').textContent = text;
    part('badge').textContent = badge;
  };
  const idle = ['idle', 0, ...['title', 'text', 'badge'].map((name) => part(name).textContent)];
  const states = [
    ['running', 2200, 'worker-01 is sending the receipt.', 'The first three steps are already rows in your database.', 'Running'],
    ['stopped', 2200, 'worker-01 stopped.', 'Its lease on the job runs out. The three recorded steps are untouched.', 'Worker stopped'],
    ['retrying', 2600, 'worker-02 runs the handler again.', 'The three finished steps return their saved results. Only the receipt is sent.', 'Retrying'],
    ['done', 0, 'All four steps recorded.', 'The receipt carried the same delivery key both times, so the mail service sends it once.', 'Recorded'],
  ];
  let timer;
  const step = (at) => {
    show(states[at]);
    if (at + 1 < states.length) timer = setTimeout(step, states[at][1], at + 1);
  };
  const play = () => {
    clearTimeout(timer);
    button.textContent = 'Run again';
    // With reduced motion the demo goes straight to its end, which is the whole of what it has to say.
    step(calm.matches ? states.length - 1 : 0);
  };
  const rest = () => {
    clearTimeout(timer);
    button.textContent = 'Run demo';
    show(idle);
  };
  button.addEventListener('click', play);
  part('reset').addEventListener('click', rest);
  for (const link of document.querySelectorAll('[data-run-demo]')) {
    link.addEventListener('click', (event) => {
      rest();
      // On a narrow screen the code stands above the record, so the link goes to the record: that is what changes.
      if (innerWidth <= 1020) {
        event.preventDefault();
        demo.querySelector('.demo-record').scrollIntoView({ behavior: calm.matches ? 'instant' : 'smooth' });
      }
      timer = setTimeout(play, calm.matches ? 0 : 700);
    });
  }
})();
