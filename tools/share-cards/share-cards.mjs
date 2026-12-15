// The cards people pass Acta on with: their pictures, a page for each, and the /share page that lists them. The
// site's own card, which shows beside a link to any other page, is drawn the same way.
//
//   node tools/share-cards/share-cards.mjs           draws every picture and writes every page
//   node tools/share-cards/share-cards.mjs <slug>... draws only the named cards
//   node tools/share-cards/share-cards.mjs --pages   writes the pages only
//
// cards.json holds the words, art/ one drawing per card. A card is one layout, so a logo, a headline, a rule and an
// address sit at the same place on all of them, and a drawing ends where the rule ends. Drawing the pictures needs
// Chrome or Edge and the dashboard's npm packages, which bring Playwright.

import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const site = path.join(here, '..', '..', 'site');
const origin = 'https://useacta.net';
// A card is laid out at one size and kept as two small files: what the site shows, and what people download and other
// sites show beside a link, where WebP is not read everywhere.
const size = { width: 910, height: 476 };
const post = { width: 1200, height: 628 };
const linkCard = { width: 1200, height: 630 };

const read = (file) => fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
const esc = (text) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const curly = (text) => text.replace(/'/g, '’');
const cut = (text, pattern, what) => pattern.exec(text)?.[0] ?? fail(`site/share.html no longer has ${what}`);
const fail = (message) => {
  throw new Error(message);
};

const { social, tutorials = [], groups, cards } = JSON.parse(read(path.join(here, 'cards.json')));

// ---- the pictures ----

// The browser writes four bytes a point. One byte is enough for a card: the 256 commonest colours stay exact, and the few
// others, on the edges of letters and points, take the nearest of them.
const png = (points, width, height) => {
  const at = (index) => points.readUIntBE(index * 4, 3);
  const counts = new Map();
  for (let index = 0; index < width * height; index++) counts.set(at(index), (counts.get(at(index)) ?? 0) + 1);
  const parts = (colour) => [colour >> 16, (colour >> 8) & 255, colour & 255];
  const table = [...counts].sort((one, other) => other[1] - one[1]).slice(0, 256).map(([colour]) => parts(colour));
  const distance = (one, other) => one.reduce((sum, part, index) => sum + (part - other[index]) ** 2, 0);
  const nearest = (colour) => table.reduce((best, entry, index) => (distance(entry, colour) < distance(table[best], colour) ? index : best), 0);
  const places = new Map([...counts.keys()].map((colour) => [colour, nearest(parts(colour))]));
  const rows = Buffer.alloc((width + 1) * height);
  for (let index = 0; index < width * height; index++) rows[index + Math.floor(index / width) + 1] = places.get(at(index));
  const chunk = (type, content) => {
    const body = Buffer.concat([Buffer.from(type, 'latin1'), content]);
    const ends = Buffer.alloc(8);
    ends.writeUInt32BE(content.length, 0);
    ends.writeUInt32BE(zlib.crc32(body), 4);
    return Buffer.concat([ends.subarray(0, 4), body, ends.subarray(4)]);
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0);
  head.writeUInt32BE(height, 4);
  head.set([8, 3], 8);
  const file = [chunk('IHDR', head), chunk('PLTE', Buffer.from(table.flat())), chunk('IDAT', zlib.deflateSync(rows, { level: 9 })), chunk('IEND', Buffer.alloc(0))];
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), ...file]);
};

const draw = async (picks = []) => {
  const { chromium } = createRequire(import.meta.url)('../../src/Acta.Dashboard/DashboardApp/node_modules/playwright-core');
  const data = (file, type) => `data:${type};base64,${fs.readFileSync(file).toString('base64')}`;
  const face = (family, weight, file, format) =>
    `@font-face { font-family: ${family}; font-weight: ${weight}; src: url(${data(path.join(site, 'assets', 'fonts', file), `font/${format}`)}) format("${format}"); }`;
  const style = `
    ${face('Inter', 400, 'inter-400.woff', 'woff')}
    ${face('Inter', 700, 'inter-700.woff', 'woff')}
    ${face('Mono', 400, 'ibm-plex-mono-400-latin.woff2', 'woff2')}
    * { margin: 0; }
    body { --ink: #141414; --green: #1f7a5e; }
    .card { position: relative; width: ${size.width}px; height: ${size.height}px; overflow: hidden; background: #fff8f0; color: var(--ink); font-family: Inter; -webkit-font-smoothing: antialiased; }
    /* One baseline and one capital height, 27.6px at this size, for the mark, the name, the divider and .NET. */
    .brand { position: absolute; left: 44px; top: 42px; display: flex; align-items: baseline; font-size: 38px; font-weight: 700; line-height: 40px; letter-spacing: -.05em; }
    .brand svg { position: relative; top: 6.6px; width: 40.9px; height: 40.9px; margin-right: 11.9px; overflow: visible; }
    .brand i { width: 2px; height: 27.6px; margin: 0 18px 0 20px; background: var(--ink); }
    .brand span { font-weight: 400; letter-spacing: -.03em; }
    h1 { position: absolute; left: 42px; top: 124px; font-size: 51px; font-weight: 700; line-height: 60px; letter-spacing: -.052em; white-space: nowrap; }
    h1 span { display: block; }
    h1 span:last-child { color: var(--green); }
    p { position: absolute; left: 44px; top: 263px; width: 440px; color: #3f3f3f; font-size: 21.5px; line-height: 30px; letter-spacing: -.012em; text-wrap: balance; }
    .card.tutorial h1 { top: 118px; line-height: 58px; }
    .card.tutorial p { top: 250px; width: 468px; font-size: 18.5px; line-height: 26.5px; text-wrap: normal; }
    .card.tutorial.three h1 { top: 112px; font-size: 40px; line-height: 46px; }
    .card.tutorial.three p { top: 262px; width: 480px; font-size: 18px; line-height: 25.5px; }
    hr { position: absolute; left: 44px; right: 44px; top: 366px; height: 1.5px; border: 0; background: var(--ink); }
    .site { position: absolute; left: 44px; top: 386px; color: var(--green); font-size: 28px; font-weight: 700; line-height: 40px; letter-spacing: -.035em; }
    .foot { position: absolute; right: 44px; top: 386px; color: #6b6f76; font-size: 16px; line-height: 40px; }
    .foot.lines { font-size: 14.5px; line-height: 20px; text-align: right; }
    .foot.lines span { display: block; }
    .art { position: absolute; right: 44px; top: 44px; height: 300px; display: flex; align-items: center; }
    .art.mark { top: ${44 + (16 * size.height) / linkCard.height}px; }
    .art img { display: block; }
    /* The labels of a drawing: t text, b bold, g green, m code. */
    .t { font: 400 20px Inter; letter-spacing: -.01em; fill: #3f3f3f; }
    .b { font-weight: 700; fill: var(--ink); }
    .g { fill: var(--green); }
    .m { font: 400 18px Mono; fill: var(--ink); }`;
  const mark = `<svg viewBox="3.95 4.95 30.1 30.1" fill="none" stroke="currentColor" stroke-width="4.1" stroke-linecap="round" stroke-linejoin="round"><path d="M6 33 19 7 32 33"/><circle cx="19" cy="27" r="3" fill="var(--green)" stroke="none"/></svg>`;

  const all = [social, ...tutorials, ...cards];
  const chosen = picks.length ? all.filter((card) => picks.includes(card.slug)) : all;
  if (picks.length && chosen.length !== picks.length) fail(`unknown card slug in: ${picks.join(', ')}`);

  const browser = await chromium.launch({ channel: 'chrome' }).catch(() => chromium.launch({ channel: 'msedge' }));
  const page = await browser.newPage({ viewport: { width: size.width, height: size.height }, deviceScaleFactor: 2 });
  fs.mkdirSync(path.join(site, 'share', 'cards'), { recursive: true });
  fs.mkdirSync(path.join(site, 'assets', 'cards'), { recursive: true });
  for (const card of chosen) {
    const artName = card.art ?? card.slug;
    const vector = path.join(here, 'art', `${artName}.svg`);
    const art = fs.existsSync(vector) ? read(vector) : `<img alt="" src="${data(path.join(here, 'art', `${artName}.webp`), 'image/webp')}">`;
    const cardClass = ['card', tutorials.includes(card) && 'tutorial', card.lines.length === 3 && 'three'].filter(Boolean).join(' ');
    const artClass = artName === 'social-card' ? 'art mark' : 'art';
    const foot = Array.isArray(card.foot)
      ? `<div class="foot lines">${card.foot.map((line) => `<span>${esc(curly(line))}</span>`).join('')}</div>`
      : card.foot
        ? `<div class="foot">${esc(curly(card.foot))}</div>`
        : '';
    await page.setContent(`<style>${style}</style><div class="${cardClass}"><div class="brand">${mark}Acta<i></i><span>.NET</span></div><h1>${card.lines.map((line) => `<span>${esc(curly(line))}</span>`).join('')}</h1><p>${esc(curly(card.sub))}</p><hr><div class="site">${card.site ?? 'useacta.net'}</div>${foot}<div class="${artClass}">${art}</div></div>`);
    const gap = await page.evaluate(async () => {
      await document.fonts.ready;
      const art = document.querySelector('.art').firstElementChild;
      if (art.localName === 'img') {
        await art.decode();
        // A picture was cut from a card 1734 pixels wide; the two that are too large for their place come down to it.
        art.width = art.naturalWidth * Math.min(910 / 1734, 340 / art.naturalWidth, 296 / art.naturalHeight);
      } else {
        // A drawing is trimmed to what it shows, so its own edge meets the edge of the rule.
        const { x, y, width, height } = art.getBBox();
        const fit = Math.min(1, 360 / width, 290 / height);
        art.setAttribute('viewBox', `${x - 1.5} ${y - 1.5} ${width + 3} ${height + 3}`);
        Object.assign(art.style, { width: `${(width + 3) * fit}px`, height: `${(height + 3) * fit}px`, overflow: 'visible' });
      }
      const words = [...document.querySelectorAll('h1 span, p')].flatMap((element) => {
        const range = document.createRange();
        range.selectNodeContents(element);
        return [...range.getClientRects()].map((rect) => rect.right);
      });
      return art.getBoundingClientRect().left - Math.max(...words);
    });
    if (gap < 16) fail(`${card.slug}: the words reach into the drawing`);
    const shot = await page.locator('.card').screenshot();
    const files = card.target
      ? [[card.target, 'image/png', 1, linkCard]]
      : [
          [`share/cards/${card.slug}.webp`, 'image/webp', 0.9, size],
          [`share/cards/${card.slug}.jpg`, 'image/jpeg', 0.85, post],
        ];
    for (const [target, type, quality, { width, height }] of files) {
      const file = await page.evaluate(
        async ([source, type, quality, width, height]) => {
          const image = Object.assign(new Image(), { src: source });
          await image.decode();
          const canvas = Object.assign(document.createElement('canvas'), { width, height });
          const context = canvas.getContext('2d');
          context.imageSmoothingQuality = 'high';
          context.drawImage(image, 0, 0, width, height);
          if (type !== 'image/png') return canvas.toDataURL(type, quality);
          const points = new Blob([context.getImageData(0, 0, width, height).data]);
          return new Promise((done) => Object.assign(new FileReader(), { onload: (event) => done(event.target.result) }).readAsDataURL(points));
        },
        [`data:image/png;base64,${shot.toString('base64')}`, type, quality, width, height]
      );
      const bytes = Buffer.from(file.split(',')[1], 'base64');
      fs.writeFileSync(path.join(site, target), type === 'image/png' ? png(bytes, width, height) : bytes);
    }
  }
  await browser.close();
  console.log(`drew ${chosen.length} card(s)`);
};

// ---- the pages ----

const picture = (card, kind) => `/share/cards/${card.slug}.${kind}`;
const alt = (card) => ['Acta for .NET.', ...card.lines, card.sub, card.shows].filter(Boolean).join(' ');
const more = (group) => (group.folded ? 'More opinions' : `More ${group.name.replace(/^For/, 'for')}`);

const waysOf = (card) => {
  const link = `${origin}/share/${card.slug}`;
  const subject = card.subject ?? `${card.lines.join(' ')} (Acta for .NET)`;
  const body = `${card.say}\n\n${link}`;
  const query = (values) => Object.entries(values).map(([name, value]) => `${name}=${encodeURIComponent(value)}`).join('&');
  return {
    linkedin: `https://www.linkedin.com/sharing/share-offsite/?${query({ url: link })}`,
    x: `https://x.com/intent/post?${query({ text: card.say, url: link })}`,
    reddit: `https://www.reddit.com/submit?${query({ url: link, title: `${card.lines.join(' ')} Acta for .NET` })}`,
    email: `mailto:?${query({ subject, body })}`,
    gmail: `https://mail.google.com/mail/?${query({ view: 'cm', fs: '1', su: subject, body })}`,
    link,
    picture: picture(card, 'jpg'),
  };
};

// The ways to pass one card on. With no card the links are empty, and the page's script fills them.
const ways = (card) => {
  const to = card && waysOf(card);
  const href = (name) => (card ? ` href="${esc(to[name])}"` : '');
  const copy = (text) => (card ? ` data-copy="${esc(text())}"` : '');
  return `<div class="share-ways">
            <div class="share-row"><span>Post</span>
              <a class="button" data-way="linkedin" target="_blank" rel="noopener"${href('linkedin')}>LinkedIn</a>
              <a class="button" data-way="x" target="_blank" rel="noopener"${href('x')}>X</a>
              <a class="button" data-way="reddit" target="_blank" rel="noopener"${href('reddit')}>Reddit</a>
            </div>
            <div class="share-row"><span>Send</span>
              <a class="button" data-way="email"${href('email')}>Email</a>
              <a class="button" data-way="gmail" target="_blank" rel="noopener"${href('gmail')}>Gmail</a>
              <button type="button" class="button" data-way="link"${copy(() => to.link)}>Copy link</button>
              <button type="button" class="button" data-way="say"${copy(() => card.say)}>Copy the words</button>
              <button type="button" class="button" data-way="device" hidden>Share from this device</button>
            </div>
            <div class="share-row"><span>Keep</span>
              <button type="button" class="button" data-way="copy-picture"${card ? ` data-copy-image="${esc(to.picture)}"` : ''} hidden>Copy picture</button>
              <a class="button" data-way="picture"${href('picture')}${card ? ` download="acta-${card.slug}.jpg"` : ''}>Download the picture</a>
            </div>
          </div>
          <p class="hint">LinkedIn takes only the link — paste the words yourself. In Gmail or chat, copy the picture and press Ctrl+V.</p>`;
};

const save = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 4v11m-4.5-4.5L12 15l4.5-4.5M5 19h14"/></svg>';
const close = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><path d="M6 6l12 12M18 6 6 18"/></svg>';

const tiles = (list, heading) => `      <div class="cards">
${list
  .map((card) => `        <article class="card" id="${card.slug}">
          <a class="card-pic" href="/share/${card.slug}" data-open="${card.slug}"><img src="${picture(card, 'webp')}" alt="${esc(alt(card))}" width="${size.width}" height="${size.height}" loading="lazy" decoding="async" /></a>
          <div class="card-row">
            <${heading}><a href="/share/${card.slug}" data-open="${card.slug}">${esc(card.title)}</a></${heading}>
            <a class="icon-button" href="${picture(card, 'jpg')}" download="acta-${card.slug}.jpg" aria-label="Download the picture: ${esc(card.title)}" title="Download the picture">${save}</a>
          </div>
        </article>`)
  .join('\n')}
      </div>`;

// What the page's script needs to open a card, and the dialog it opens it in.
const list = (shown) =>
  `    <script type="application/json" id="share-cards">${JSON.stringify(
    shown.map((card) => ({ slug: card.slug, title: card.title, say: card.say, image: picture(card, 'webp'), alt: alt(card), ways: waysOf(card) }))
  ).replace(/</g, '\\u003c')}</script>`;
const dialog = `    <dialog class="share-dialog" aria-labelledby="share-title">
      <form method="dialog"><button class="icon-button" aria-label="Close">${close}</button></form>
      <img data-share-image alt="" width="${size.width}" height="${size.height}" />
      <div class="share-body">
        <h2 id="share-title" data-share-title></h2>
        <p class="share-say" data-share-say></p>
        ${ways(null)}
      </div>
    </dialog>`;

const writePages = () => {
  const file = path.join(site, 'share.html');
  const inGroup = (group) => cards.filter((card) => card.group === group.id);
  // A folded group is there for whoever opens it: the row of audiences above the cards does not name it.
  const sections = groups.map(
    (group) => `    <section class="wrap share-group${group.folded ? ' folded' : ''}" id="${group.id}">
${
  group.folded
    ? `      <details class="fold">
      <summary><b>${esc(group.name)}</b><span>${esc(group.say)}</span></summary>
${tiles(inGroup(group), 'h3')}
      </details>`
    : `      <h2>${esc(group.name)}</h2>
      <p>${esc(group.say)}</p>
${tiles(inGroup(group), 'h3')}`
}
    </section>
`
  );
  const share = read(file);
  const part = cut(share, /    <section class="wrap share-group"[\s\S]*<script type="application\/json" id="share-cards">[^\n]*<\/script>/, 'its cards');
  fs.writeFileSync(file, share.replace(part, () => `${sections.join('\n')}\n${dialog}\n${list(cards)}`));

  // Every other part of a card's page is the Share page's own: its fonts and style sheets, its header and its footer.
  const links = cut(share, /  <link rel="preload"[\s\S]*<script src="\/assets\/theme\.js"><\/script>/, 'its style sheets');
  const header = cut(share, /  <a class="skip-link"[\s\S]*?<\/header>/, 'its header').replaceAll('aria-current="page"', 'aria-current="true"');
  const footer = cut(share, /  <footer class="site-footer">[\s\S]*<\/footer>/, 'its footer');
  for (const group of groups)
    for (const card of inGroup(group)) {
      const others = inGroup(group).filter((other) => other !== card);
      const headline = esc(card.lines.join(' '));
      fs.writeFileSync(path.join(site, 'share', `${card.slug}.html`), `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>${headline} · Acta</title>
  <meta name="description" content="${esc(card.say)}" />
  <meta name="robots" content="noindex" />
  <link rel="canonical" href="${origin}/share/${card.slug}" />
  <meta name="theme-color" content="#ffffff" />
  <meta property="og:type" content="website" />
  <meta property="og:site_name" content="Acta for .NET" />
  <meta property="og:title" content="${headline}" />
  <meta property="og:description" content="${esc(card.say)}" />
  <meta property="og:url" content="${origin}/share/${card.slug}" />
  <meta property="og:image" content="${origin}${picture(card, 'jpg')}" />
  <meta property="og:image:width" content="${post.width}" />
  <meta property="og:image:height" content="${post.height}" />
  <meta property="og:image:alt" content="${esc(alt(card))}" />
  <meta name="twitter:card" content="summary_large_image" />
  <meta name="twitter:creator" content="@markovoncina" />
  <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
${links}
</head>
<body>
${header}
  <main id="content">
    <div class="wrap share-one">
      <p class="record"><a href="/share#${group.id}">All cards</a></p>
      <div class="share-one-grid">
        <img src="${picture(card, 'webp')}" alt="${esc(alt(card))}" width="${size.width}" height="${size.height}" />
        <div>
          <h1>${card.lines.map(esc).join('<br />')}</h1>
          <p class="share-say">${esc(card.say)}</p>
          ${ways(card)}
        </div>
      </div>
    </div>
    <section class="wrap share-group">
      <h2>${esc(more(group))}</h2>
${tiles(others, 'h3')}
    </section>
${list([card])}
  </main>
${footer}
  <script src="/assets/share.js"></script>
</body>
</html>
`);
    }
  console.log(`wrote ${cards.length} card pages and the cards of site/share.html`);
};

const picks = process.argv.slice(2).filter((arg) => !arg.startsWith('--'));
if (!process.argv.includes('--pages')) await draw(picks);
if (!picks.length) writePages();
