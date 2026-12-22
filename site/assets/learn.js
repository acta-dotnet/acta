// The Learn section's page script: copy buttons, the question and the folded topics on the hub,
// the check questions, and which how-tos this reader has marked done (kept in this browser only).
(() => {
  const store = {
    get(key, fallback) { try { const value = localStorage.getItem(key); return value === null ? fallback : JSON.parse(value); } catch { return fallback; } },
    set(key, value) { try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* a private window keeps nothing */ } },
  };

  // A copy button copies the listing it stands on.
  const copyStatus = document.getElementById('copy-status');
  document.addEventListener('click', async event => {
    const button = event.target.closest('button.copy');
    if (!button) return;
    try {
      await navigator.clipboard.writeText(button.closest('.listing').querySelector('code').textContent);
      button.textContent = 'Copied'; button.dataset.copied = '';
      copyStatus.textContent = 'Copied to the clipboard.';
    } catch { button.textContent = 'Select and copy'; }
    setTimeout(() => { button.textContent = 'Copy'; delete button.dataset.copied; copyStatus.textContent = ''; }, 1600);
  });

  // Done marks: a filled step in every list that names the how-to.
  const done = new Set(store.get('acta-learn-done', []));
  const doneToggle = document.querySelector('[data-done-toggle]');
  function paintDone() {
    document.querySelectorAll('a[data-id]').forEach(link => link.toggleAttribute('data-done', done.has(link.dataset.id)));
    document.querySelectorAll('[data-section]').forEach(section => {
      const count = section.querySelectorAll('.entry[data-done]').length;
      section.querySelector('[data-progress]').textContent = count ? `${count} of ${section.querySelectorAll('.entry').length} done` : '';
    });
    if (doneToggle) {
      const on = done.has(doneToggle.dataset.doneToggle);
      doneToggle.setAttribute('aria-pressed', String(on));
      doneToggle.textContent = on ? 'Done. Undo' : 'Mark as done';
    }
  }
  if (doneToggle) doneToggle.addEventListener('click', () => {
    const id = doneToggle.dataset.doneToggle;
    if (!done.delete(id)) done.add(id);
    store.set('acta-learn-done', [...done]);
    paintDone();
  });
  paintDone();

  // Editorial polish: turn tutorial byline items into structured chips, and split "Where to go next" card copy.
  document.querySelectorAll('.page-head .byline').forEach(el => {
    const parts = el.textContent.split('·').map(s => s.trim()).filter(Boolean);
    if (parts.length < 2) return;
    el.classList.add('is-chips');
    el.textContent = '';
    parts.forEach(text => {
      const chip = document.createElement('span');
      chip.className = 'byline-chip';
      chip.textContent = text;
      el.append(chip);
    });
  });
  document.querySelectorAll('#where-to-go-next ul li').forEach(li => {
    const a = li.querySelector('a');
    const next = a && a.nextSibling;
    if (next && next.nodeType === Node.TEXT_NODE && next.textContent.startsWith(': ')) {
      const desc = document.createElement('span');
      desc.className = 'next-desc';
      desc.textContent = next.textContent.slice(2);
      next.replaceWith(desc);
    }
  });

  // Check questions: pick an answer, see which one holds and why.
  document.querySelectorAll('.check').forEach(check => {
    const answer = Number(check.dataset.answer), options = [...check.querySelectorAll('.check-options button')];
    options.forEach((button, n) => button.addEventListener('click', () => {
      options.forEach((other, k) => { if (k === answer) other.dataset.result = 'right'; else delete other.dataset.result; });
      if (n !== answer) button.dataset.result = 'wrong';
      check.querySelector('details').open = true;
    }));
  });

  // The question on the hub: words in, the how-tos that answer them out.
  const ask = document.getElementById('ask'), indexSource = document.getElementById('how-to-index');
  if (!ask || !indexSource) return;
  // /learn used to be the first project's page: a link to a place this page does not have is sent on to that page,
  // where its sections live now. Every part and section of this page has an id of its own, so its links stay here.
  if (location.hash.length > 1 && !document.getElementById(location.hash.slice(1))) { location.replace('/learn/first-project' + location.hash); return; }

  // A link to a place inside a folded topic opens the topic first.
  const unfold = hash => {
    const target = document.getElementById(hash.slice(1)), closed = [];
    for (let fold = target?.closest('details'); fold; fold = fold.parentElement.closest('details')) if (!fold.open) closed.push(fold);
    closed.forEach(fold => { fold.open = true; });
    return closed.length ? target : null;
  };
  const arrive = () => { const target = unfold(location.hash); if (target) requestAnimationFrame(() => target.scrollIntoView()); };
  document.addEventListener('click', event => { const link = event.target.closest('a[href^="#"]'); if (link) unfold(link.hash); });
  addEventListener('hashchange', arrive);
  arrive();

  // One button opens every topic, for a reader who scans or searches the page, and closes them again.
  const all = document.querySelector('[data-open-topics]'), topics = [...document.querySelectorAll('.topics > details')];
  const allOpen = () => topics.every(topic => topic.open);
  all.addEventListener('click', () => { const open = !allOpen(); topics.forEach(topic => { topic.open = open; }); });
  topics.forEach(topic => topic.addEventListener('toggle', () => { all.textContent = allOpen() ? 'Close all topics' : 'Open all topics'; }));
  all.hidden = false;

  const results = document.getElementById('ask-results');
  const find = learnSearch(JSON.parse(indexSource.textContent));
  const escapeHtml = text => text.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  let active = -1;

  function search() {
    active = -1;
    if (!ask.value.trim()) { results.hidden = true; results.innerHTML = ''; return; }
    const found = find(ask.value);
    results.hidden = false;
    results.innerHTML = found.length
      ? found.map(entry => `<a href="${entry.u}"><span class="r-title">${escapeHtml(entry.t)}</span><span class="r-sec">${escapeHtml(entry.s)}${entry.m ? ' · ' + entry.m : ''}</span><span class="r-note">${escapeHtml(entry.d)}</span></a>`).join('')
      : '<p class="ask-none">No how-to answers that yet. <a href="https://github.com/acta-dotnet/acta/issues/new">Tell us what you were trying to do</a>, and it becomes the next one.</p>';
  }
  function move(step) {
    const links = [...results.querySelectorAll('a')];
    if (!links.length) return;
    active = (active + step + links.length) % links.length;
    links.forEach((link, n) => link.classList.toggle('active', n === active));
    links[active].scrollIntoView({ block: 'nearest' });
  }
  ask.addEventListener('input', search);
  ask.addEventListener('keydown', event => {
    if (event.key === 'ArrowDown') { event.preventDefault(); move(1); }
    else if (event.key === 'ArrowUp') { event.preventDefault(); move(-1); }
    else if (event.key === 'Enter') { const link = results.querySelector('a.active') || results.querySelector('a'); if (link) location.href = link.href; }
    else if (event.key === 'Escape') { ask.value = ''; search(); }
  });
  document.querySelectorAll('[data-ask]').forEach(button => button.addEventListener('click', () => { ask.value = button.dataset.ask; search(); ask.focus(); }));
  const asked = new URLSearchParams(location.search).get('q');
  if (asked) { ask.value = asked; search(); }
})();

// The names a job is stored under, and the settings of a job, a schedule or an enqueue: a card on hover, focus or tap
// says what a rename does, or what the setting means. A setting's text marks code with backticks.
(() => {
  const names = document.querySelectorAll('.ct, .st');
  if (!names.length) return;
  const contracts = {
    job: ['This name is a contract.', 'It is stored with every job. Treat it as permanent once jobs exist under it.'],
    namespace: ['This namespace is a contract.', 'Every job is stored under it, and there is no rename.'],
    step: ['This name is a contract.', "It is the key to the step's stored result. Rename it and the step runs again."],
    signal: ['This name is a contract.', 'A renamed signal is a different signal. Let the waiting jobs finish first.'],
    timer: ['This name is a contract.', 'A renamed timer is a different timer. Let the sleeping jobs finish first.'],
    variable: ['This name is a contract.', 'It is the key to a stored value. A renamed variable reads as absent.'],
    child: ['This name is a contract.', 'It is how a handler that runs again finds this child. A renamed child is new work.'],
  };
  const duration = 'A duration is a number and a unit: `ms`, `s`, `m`, `h` or `d`, lowercase; `1.5h` works. No weeks, months or years.';
  const settings = {
    'max-attempts': ['MaxAttempts', 'How many failures in a row the job gets before it fails for good. A wait, a sleep or a reschedule does not spend one. Unset is 15.'],
    backoff: ['Backoff', 'How long a failed attempt waits before the next, with 10% jitter by default. One duration, `"2s"`, keeps a flat delay; a range, `"1m..1d"`, doubles from the first to the second. Add `x3` to grow faster, `~20%` for more jitter, or `~0%` for none. Unset is `"1m..1d"`.', duration],
    'execution-timeout': ['ExecutionTimeout', 'The longest one attempt may run; 5 minutes when unset. Past it the handler\'s token is cancelled, and an attempt that stops for it counts as failed.', duration],
    deadline: ['Deadline', 'The longest the whole job may take from the moment it was created, retries included. Unset means none.', duration],
    'deadline-behavior': ['DeadlineBehavior', 'What happens past the Deadline. `Strict`, the default, stops the job retrying or starting late. `Advisory` only tells the handler, through `ctx.IsOverdue`. A running handler is never cut off.'],
    'job-retention': ['JobRetention', 'How long a finished job is kept before it is deleted. Unset takes `JobsOptions.Retention`, 90 days. A duration such as `"7d"`, or `"never"`.', duration],
    'event-recording': ['EventRecording', 'Which events the job writes. `Audit`, the default, records every execution. `Failures` records failures, the successes that answer them and operator changes; choose it for a job that runs many times a minute.'],
    'scheduled-delivery': ['ScheduledDelivery', 'How a schedule delivers the work. `PerOccurrence`, the default, makes a fresh job for each occurrence, with its own state, retries and retention. `Permanent` is one job the schedules fire again and again. It cannot change once the job is deployed: use a new job name.'],
    'firing-failure-policy': ['FiringFailurePolicy', "What a firing that fails for good does to the job's schedules. `Continue`, the default, leaves them, so the next occurrence fires. `Pause` pauses every schedule of the job until someone resumes them."],
    'alert-profile': ['AlertProfile', 'When Acta raises an alert for this job by itself. `OnFailure`, the default, alerts on the first failed attempt, again when the failures in a row reach `AlertFailureThreshold`, and on the final failure. `OnFinalFailure` and `Info` alert on the final failure only, `Info` at low severity; a scheduled job on `Permanent` delivery has no final failure, so both stay silent for it. `None` raises none; an alert the handler raises is still created.'],
    'alert-channel-name': ['AlertChannelName', "The channel the alerts Acta raises for this job go to, by the name it was configured under; an alert the handler raises names its own. Unset is the `default` channel, which writes to the log unless the app configures it."],
    'runbook-url': ['RunbookUrl', "A link to the instructions for whoever answers the alert. It travels with the job's alerts and is shown in the dashboard."],
    'concurrency-limit': ['ConcurrencyLimit', 'How many attempts may run at once across all workers, 1 to 1024. They share one key: the job\'s name, or the `ConcurrencyKey` an enqueue gives. Unset means no limit, except under a `ConcurrencyKey`, where it means one at a time.'],
    'rate-limit': ['RateLimit', 'How often attempts may start across all workers: `"10/s"`, `"600/m"` or `"100/h"`. Unset means no limit.'],
    'rate-name': ['RateName', 'The meter `RateLimit` counts on. Unset is the job\'s own name. Jobs that name the same meter share it and must declare the same rate.'],
    format: ['Format', 'The format of the job\'s input and result: `"json"`, `"bytes"`, or one you declared. Unset, Acta infers it from the handler\'s types.'],
    expression: ['Schedule', 'When the schedule fires. A cron expression of five fields, or six with seconds, or an interval such as `"5m"` or `"P1D"`, at least one second. An interval\'s largest unit is the day.'],
    'time-zone-id': ['TimeZoneId', 'The time zone the schedule\'s cron or calendar is read in, `"UTC"` or an IANA id such as `"Europe/Ljubljana"` (Windows ids and `"localtime"` are refused). Unset is UTC. An interval on its own ignores it; one held to an `Availability` calendar reads the calendar\'s windows in it.'],
    'misfire-strategy': ['MisfireStrategy', 'What to do with occurrences missed while nothing ran. `CatchUpOnce`, the default, fires once for all of them. `CatchUpLatest` fires once as the latest and `CatchUpAll` each in order. `Skip` drops them, except the latest when it is under a minute late, which fires.'],
    'max-outstanding': ['MaxOutstanding', 'How many occurrences of this schedule may be unfinished at once. 1 unless stated; more than 1 needs `PerOccurrence` delivery.'],
    'full-behavior': ['FullBehavior', 'What an occurrence does when the schedule is at MaxOutstanding. `Wait`, the default, holds it until one finishes, when `MisfireStrategy` decides what became late. `Skip` passes over it and moves on; a `Permanent` job\'s schedule always waits.'],
    'environments': ['Environments', 'The environments the schedule registers in, matched without regard to case against the environment the app runs as. Unset registers it everywhere.'],
    'start-at-utc': ['StartAtUtc', 'The first instant an occurrence may fall on, in UTC, written exactly as `yyyy-MM-ddTHH:mm:ssZ`. Unset is no lower bound. An interval with a start counts its steps from the start.'],
    'end-before-utc': ['EndBeforeUtc', 'The instant from which no occurrence falls, in UTC, written exactly as `yyyy-MM-ddTHH:mm:ssZ`; the end itself is not included. Unset is no upper bound. Past it the schedule has no next occurrence.'],
    calendar: ['Calendar', 'The calendar whose dates this schedule fires on, in place of an expression.'],
    availability: ['Availability', 'A calendar of windows in which the schedule may fire. An occurrence outside every window is dropped, never moved.'],
    'idempotency-key': ['IdempotencyKey', 'Your own id for this piece of work. A second enqueue with the same key in the namespace, or for a child under the same parent, answers the first job instead of making another. It is stored with the job, so take it from the business fact, such as an order number.'],
    lane: ['Lane', 'Jobs in the same lane run one at a time, in the order they were enqueued; different lanes run side by side. Use one lane per customer, order or device. The name is stored with the job.'],
    'concurrency-key': ['ConcurrencyKey', 'Jobs that share this key share its slots: at most the job\'s `ConcurrencyLimit` run at once, one when no limit is declared. Unlike a lane, it keeps no order.'],
    priority: ['Priority', 'Where this job stands in the claim order, for this job only: `Bulk`, `Normal`, `High`, `Critical` or `Realtime`. Higher is always claimed first, with no aging. It never reorders a lane.'],
    delayed: ['Delayed', 'Do not start before this much time has passed, counted on the database\'s clock. Rounded up to whole seconds.'],
    'next-run-at': ['NextRunAt', 'Do not start before this instant. The last of `Delayed` and `NextRunAt` wins.'],
    tag: ['Tag', 'A name, with an optional value, stored with the job for finding and filtering it later. Setting the same name again replaces it.'],
    'tenant-name': ['TenantName', 'The customer this job is about. The tenant must be registered and active, or the enqueue is refused.'],
    'correlation-key': ['CorrelationKey', 'An id for tracing this work across systems, such as a trace id. At most 64 characters.'],
  };
  const tip = document.createElement('div');
  const star = '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M8 1.6l1.9 4.3 4.6.4-3.5 3.1 1.1 4.6L8 11.5 3.9 14l1.1-4.6L1.5 6.3l4.6-.4z" fill="currentColor"/></svg>';
  const info = '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="8" cy="8" r="6.6" fill="none" stroke="currentColor" stroke-width="1.3"/><circle cx="8" cy="4.9" r="1" fill="currentColor"/><path d="M8 7.3v4.3" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>';
  const say = (host, text) => text.split('`').forEach((part, n) => host.append(n % 2 ? Object.assign(document.createElement('code'), { textContent: part }) : part));
  tip.className = 'ct-tip'; tip.id = 'ct-tip'; tip.setAttribute('role', 'tooltip'); tip.hidden = true;
  document.body.appendChild(tip);
  let open = null;
  const hide = () => {
    if (!open) return;
    open.classList.remove('is-open'); open.removeAttribute('aria-describedby'); open = null;
    tip.classList.remove('is-shown'); tip.hidden = true;
  };
  const show = el => {
    const t = el.dataset.ct ? contracts[el.dataset.ct] : settings[el.dataset.st]; if (!t) return;
    if (open && open !== el) hide();
    tip.innerHTML = el.dataset.ct ? star : info; const lead = document.createElement('b'); lead.textContent = t[0]; tip.append(lead); say(tip, t[1]);
    if (t[2]) { const more = document.createElement('span'); more.className = 'ct-more'; say(more, t[2]); tip.append(more); }
    tip.hidden = false; open = el; el.classList.add('is-open'); el.setAttribute('aria-describedby', 'ct-tip');
    const r = el.getBoundingClientRect(), w = tip.offsetWidth, h = tip.offsetHeight, vw = document.documentElement.clientWidth;
    const left = Math.max(16, Math.min(r.left + r.width / 2 - w / 2, vw - w - 16));
    const top = r.top - h - 10 < 72 ? r.bottom + 10 : r.top - h - 10;
    tip.style.left = left + scrollX + 'px'; tip.style.top = top + scrollY + 'px';
    void tip.offsetWidth; tip.classList.add('is-shown');
  };
  names.forEach(el => {
    el.addEventListener('mouseenter', () => show(el));
    el.addEventListener('mouseleave', () => { if (document.activeElement !== el) hide(); });
    el.addEventListener('focus', () => show(el));
    el.addEventListener('blur', hide);
    el.addEventListener('click', event => { event.stopPropagation(); el.focus(); show(el); });
  });
  document.addEventListener('click', () => { if (document.activeElement && document.activeElement.matches('.ct, .st')) document.activeElement.blur(); hide(); });
  addEventListener('keydown', event => { if (event.key === 'Escape') hide(); });
  document.querySelectorAll('.listing').forEach(box => box.addEventListener('scroll', hide, { passive: true, capture: true }));
})();
