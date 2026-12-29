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

  // The recovery demo: an order whose worker is killed in the middle of the payment call. A second worker runs the step
  // again with the same key, and finishes the order once the payment arrives.
  const demo = document.querySelector('.demo');
  const part = (name) => demo.querySelector(`[data-demo-${name}]`);
  const button = part('button');
  const lines = [...demo.querySelectorAll('.clines [data-step]')];
  const rows = [...demo.querySelectorAll('.steps li')];
  const workers = [...demo.querySelectorAll('.workers i')];
  // A frame: how long it stands, the bar's two lines, the two workers, the line the job is at, the note a line carries
  // (a saved result returned, a call that left no result, a call made again), and each row's state and badge.
  const show = ([, title, text, [first, second], now, notes, ...marks]) => {
    part('title').textContent = title;
    part('text').textContent = text;
    workers[0].dataset.w = first;
    workers[1].dataset.w = second;
    for (const line of lines) {
      line.classList.toggle('now', line.dataset.step === now);
      for (const note of ['saved', 'lost', 'again']) line.classList.toggle(note, notes[line.dataset.step] === note);
    }
    rows.forEach((row, i) => {
      row.dataset.s = marks[i][0];
      row.querySelector('.badge').textContent = marks[i][1];
    });
  };
  const idle = [0, part('title').textContent, part('text').textContent, ['', ''], '', { payment: 'lost' }, ...rows.map((row) => [row.dataset.s, row.querySelector('.badge').textContent])];
  const states = [
    [1800,"worker-01 asks for the payment.","The request carries the step's key. A retry would send the same key.",["on",""],"payment",{},["run","Running"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"]],
    [2600,"worker-01 is killed in the middle of the call.","The provider has the request. No result was saved.",["off",""],"",{payment:"lost"},["lost","No result"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"]],
    // Within two leases and up to a heartbeat for the pass: 180 s, 180 s and 45 s by default (features, "Crash recovery with no leader").
    [3000,"The lease lapses, and worker-02 takes the job.","A dead worker's jobs are back within two leases: under seven minutes by default.",["off","on"],"",{},["lost","No result"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"]],
    [3200,"The step runs again and sends the same key.","The provider answers with the payment it already created. There is one payment, not two.",["off","on"],"payment",{payment:"again"},["run","Running"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"]],
    [2600,"The order waits for its payment.","A waiting job is a row. It holds no worker, for up to three days.",["off",""],"paid",{},["done","Recorded"],["wait","Waiting"],["todo","Not yet"],["todo","Not yet"],["todo","Not yet"]],
    [3000,"The payment arrives. worker-02 runs the handler again.","The provider's webhook raised the signal. The finished step returns its saved result, so the payment is not requested twice.",["off","on"],"shipment",{payment:"saved"},["done","Recorded"],["done","Paid"],["run","Running"],["todo","Not yet"],["todo","Not yet"]],
    [2000,"worker-02 books the shipment, issues the invoice and sends the receipt.","Each step is saved before the next one starts.",["off","on"],"receipt",{payment:"saved"},["done","Recorded"],["done","Paid"],["done","Recorded"],["done","Recorded"],["run","Running"]],
    [0,"All four steps recorded.","Four finished steps and one wait, each a row you can read in SQL.",["off","on"],"",{payment:"saved"},["done","Recorded"],["done","Paid"],["done","Recorded"],["done","Recorded"],["done","Recorded"]],
  ];
  let timer;
  const step = (at) => {
    show(states[at]);
    if (at + 1 < states.length) timer = setTimeout(step, states[at][0], at + 1);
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
