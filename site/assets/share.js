// The cards to pass Acta on: a card opens a dialog with the ways to share it, filled from the list the page carries.
// Without this script a card is a link to its own page, which has the same ways as plain links.
(() => {
  const list = JSON.parse(document.getElementById('share-cards').textContent);
  const cards = new Map(list.map((card) => [card.slug, card]));
  const dialog = document.querySelector('.share-dialog');

  // A copy button says so for a moment, then takes its label back; the next card opened starts with its own labels.
  const restore = (button) => {
    if (button.dataset.label) button.textContent = button.dataset.label;
  };
  const markCopied = (button) => {
    button.dataset.label ??= button.textContent;
    button.textContent = 'Copied';
    setTimeout(() => restore(button), 1600);
  };
  const copy = async (button) => {
    try {
      await navigator.clipboard.writeText(button.dataset.copy);
    } catch {
      return;
    }
    markCopied(button);
  };

  // Clipboard image writes take PNG across browsers. Starting the ClipboardItem synchronously inside the click keeps
  // user activation intact in Safari while the image decodes and renders onto an offscreen canvas.
  const canCopyImage = typeof ClipboardItem !== 'undefined' && typeof navigator.clipboard?.write === 'function';
  const toPng = async (src) => {
    const img = new Image();
    img.src = src;
    await img.decode();
    const canvas = Object.assign(document.createElement('canvas'), { width: img.naturalWidth, height: img.naturalHeight });
    canvas.getContext('2d').drawImage(img, 0, 0);
    return new Promise((resolve, reject) => canvas.toBlob((blob) => (blob ? resolve(blob) : reject(new Error('png failed'))), 'image/png'));
  };
  const copyImage = async (button) => {
    try {
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': toPng(button.dataset.copyImage) })]);
    } catch {
      return;
    }
    markCopied(button);
  };

  // A phone has a share sheet of its own; attach the actual picture file when supported, otherwise fall back to link + text.
  const device = (button, card) => {
    if (!navigator.share) return;
    button.hidden = false;
    button.onclick = async () => {
      const payload = { title: card.title, text: card.say, url: card.ways.link };
      try {
        const res = await fetch(card.ways.picture);
        if (res.ok) {
          const file = new File([await res.blob()], 'acta-' + card.ways.picture.split('/').pop(), { type: 'image/jpeg' });
          if (navigator.canShare?.({ files: [file] })) payload.files = [file];
        }
      } catch {}
      navigator.share(payload).catch(() => {});
    };
  };

  const open = (card) => {
    const part = (name) => dialog.querySelector(`[data-way="${name}"]`);
    for (const button of dialog.querySelectorAll('[data-copy], [data-copy-image]')) restore(button);
    const image = dialog.querySelector('[data-share-image]');
    image.src = card.image;
    image.alt = card.alt;
    dialog.querySelector('[data-share-title]').textContent = card.title;
    dialog.querySelector('[data-share-say]').textContent = card.say;
    for (const name of ['linkedin', 'x', 'reddit', 'email', 'gmail', 'picture']) part(name).href = card.ways[name];
    part('picture').download = 'acta-' + card.ways.picture.split('/').pop();
    const copyPic = part('copy-picture');
    if (copyPic) {
      copyPic.hidden = !canCopyImage;
      copyPic.dataset.copyImage = card.ways.picture;
    }
    part('link').dataset.copy = card.ways.link;
    part('say').dataset.copy = card.say;
    device(part('device'), card);
    dialog.showModal();
  };

  for (const button of document.querySelectorAll('.share-one [data-way="device"]')) device(button, list[0]);
  if (canCopyImage) {
    for (const button of document.querySelectorAll('.share-one [data-way="copy-picture"]')) button.hidden = false;
  }

  // A link to the folded cards, or to one of them, opens them.
  const openFold = () => {
    const target = location.hash.length > 1 && document.getElementById(location.hash.slice(1));
    const fold = target && (target.closest('.fold') ?? target.querySelector('.share-group .fold, .fold'));
    if (fold && target.matches('.card, .folded')) fold.open = true;
  };
  openFold();
  addEventListener('hashchange', openFold);

  document.addEventListener('click', (event) => {
    const button = event.target.closest('.share-ways [data-copy]');
    if (button) copy(button);

    const picButton = event.target.closest('.share-ways [data-copy-image]');
    if (picButton) copyImage(picButton);

    const link = dialog && event.target.closest('[data-open]');
    if (!link || event.ctrlKey || event.metaKey || event.shiftKey) return;
    event.preventDefault();
    open(cards.get(link.dataset.open));
  });

  // A click on the dimmed page around the dialog closes it.
  dialog?.addEventListener('click', (event) => {
    if (event.target === dialog) dialog.close();
  });
})();
