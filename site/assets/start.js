// Get started: the page shows its text and code for one database, and every command and program can be copied.
(() => {
  // A line that says what the app prints is not part of what there is to copy.
  for (const tab of document.querySelectorAll('.code-card > .panel-tab')) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'copy';
    button.textContent = 'Copy';
    button.setAttribute('aria-label', `Copy: ${tab.textContent}`);
    let timer;
    button.addEventListener('click', async () => {
      const code = tab.parentElement.querySelector('pre').textContent.replace(/^# the app prints:.*$/m, '').trimEnd();
      try {
        await navigator.clipboard.writeText(code);
      } catch {
        return;
      }
      button.textContent = 'Copied';
      clearTimeout(timer);
      timer = setTimeout(() => (button.textContent = 'Copy'), 1600);
    });
    tab.append(button);
  }

  // The database is the one in the address, else SQLite. Picking another rewrites the address, so the page can be
  // sent as it stands.
  const picker = document.querySelector('.pick-start');
  const choices = [...picker.querySelectorAll('input')];
  const show = (database) => {
    for (const block of document.querySelectorAll('[data-db]')) block.hidden = block.dataset.db !== database;
  };
  const asked = new URLSearchParams(location.search).get('db');
  const first = choices.find((choice) => choice.value === asked) ?? choices[0];
  first.checked = true;
  show(first.value);
  picker.hidden = false;
  for (const choice of choices) {
    choice.addEventListener('change', () => {
      show(choice.value);
      const address = new URL(location.href);
      if (choice.value === 'sqlite') address.searchParams.delete('db');
      else address.searchParams.set('db', choice.value);
      history.replaceState(null, '', address);
    });
  }
})();
