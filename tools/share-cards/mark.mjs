// The README's moving mark: a swarm of points that turns about its upright axis and settles into the letter.
//
//   node tools/share-cards/mark.mjs   writes site/assets/readme-mark.svg
//
// site/assets/hero-mark.svg is the standing mark, which the home page shows. Two numbers move every point:
// --q is the turn, and --s how far the points have left the letter. Points that travel together form a group, which knows
// its distance from the axis (--x), its depth (--z), how far it drifts up or down (--y) and how much it lags the turn
// (--l). At a whole turn and --s 0 all of it comes to nothing, so every point lands where it stood.

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const assets = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..', 'site', 'assets');
const FIELD = '#afc4bd';
const AXIS = 350;
const MIDDLE = 312;

const channels = (hex) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16));
const hex = (rgb) => '#' + rgb.map((v) => Math.min(255, Math.round(v)).toString(16).padStart(2, '0')).join('');
const round = (n) => Math.round(n * 100) / 100;
const chance = (key) => {
  const v = Math.sin(key * 127.1 + 11.7) * 43758.5453;
  return v - Math.floor(v);
};
const scatter = (p) => {
  let h = (p.x * 73856093) ^ (p.y * 19349663);
  h = Math.imul(h ^ (h >>> 13), 1274126177);
  return ((h ^ (h >>> 16)) >>> 0) / 2 ** 32;
};

const points = [];
const art = fs.readFileSync(path.join(assets, 'hero-mark.svg'), 'utf8');
for (const [, color, width, d] of art.matchAll(/stroke="(#\w+)" stroke-width="([\d.]+)" d="([^"]+)"/g)) {
  for (const [, x, y] of d.matchAll(/M(\d+) (\d+)h0/g)) points.push({ x: +x, y: +y, width: +width, color });
}

// The greens fall into nine shades and the sizes into nine widths, so a group draws its points in few paths.
const WIDTHS = [1.2, 1.7, 2.2, 2.8, 3.6, 4.6, 6.2, 8.6, 9.9];
const shadeOf = (p) => Math.round(Math.min(1, Math.max(0, (channels(p.color)[1] - 0x43) / (0xca - 0x43))) * 8);
for (const p of points) {
  p.shade = p.color === FIELD ? 9 : shadeOf(p);
  p.size = WIDTHS.reduce((best, w, i) => (Math.abs(w - p.width) < Math.abs(WIDTHS[best] - p.width) ? i : best), 0);
}
const shades = [...Array(10)].map((_, i) => {
  const rgb = points.filter((p) => p.shade === i).map((p) => channels(p.color));
  return [0, 1, 2].map((c) => rgb.reduce((sum, v) => sum + v[c], 0) / rgb.length);
});

const groupsOf = (list, keyOf) => {
  const groups = new Map();
  for (const p of list) groups.set(keyOf(p), [...(groups.get(keyOf(p)) ?? []), p]);
  return [...groups].sort((a, b) => a[0] - b[0]);
};
const trail = (list) =>
  list
    .map((p, i) => {
      const last = list[i - 1];
      return last ? `m${p.x - last.x} ${p.y - last.y}h0`.replace(' -', '-') : `M${p.x} ${p.y}h0`;
    })
    .join('');
const paths = (list, kind) =>
  groupsOf(list, (p) => p.shade * 100 + p.size)
    .map(([, l]) => `<path class="c${l[0].shade} w${l[0].size} ${kind}" d="${trail(l)}"/>`)
    .join('');
const group = (kind, vars, body) =>
  `<g${kind && ` class="${kind}"`} style="${Object.entries(vars).map(([k, v]) => `${k}:${v}`).join(';')}">${body}</g>`;

const swarm = groupsOf(
  points.filter((p) => p.shade < 9),
  (p) => Math.floor((p.x - AXIS + 1000) / 22) * 100 + Math.floor(scatter(p) * 16),
).map(([key, list]) => {
  const x = Math.round(list.reduce((sum, p) => sum + p.x - AXIS, 0) / list.length);
  const ys = list.map((p) => p.y);
  const drift = Math.round((chance(key) - 0.5) * 128);
  const farthest = Math.min(1.12, 285 / Math.max(60, Math.abs(x)));
  const vars = {
    '--x': x,
    '--z': Math.round((chance(key + 4) - 0.5) * 420),
    '--y': Math.max(78 - Math.min(...ys), Math.min(548 - Math.max(...ys), drift)),
    '--g': round(chance(key + 2) * (farthest - 0.55) + 0.55 - 1),
    '--l': round((chance(key + 6) - 0.5) * 0.9),
  };
  return group('p', vars, paths(list, 'r'));
});

// The picture opens on the swarm at its widest. One turn starts fast and slows down all the way to the letter, and then
// the mark stands still. GitHub gives an image no theme of its own, so the picture carries both.
const tones = (by) =>
  shades.map((rgb, i) => `--c${i}:${hex(rgb.map((v) => v * (i === 9 && by > 1 ? 0.8 : by)))}`).join(';');
const css = [
  `svg{${tones(1)}}`,
  `@media (prefers-color-scheme:dark){svg{${tones(1.48)}}}`,
  WIDTHS.map((w, i) => `.w${i}{--w:${w}px;stroke-width:${w}px}`).join(''),
  shades.map((_, i) => `.c${i}{stroke:var(--c${i})}`).join(''),
  '@property --q{syntax:"&lt;angle>";inherits:true;initial-value:0deg}',
  '@property --s{syntax:"&lt;number>";inherits:true;initial-value:0}',
  '.u{animation:q 3s cubic-bezier(.05,.75,.1,1),s 3s cubic-bezier(.1,.65,.15,1)}',
  '@keyframes q{0%{--q:0deg}100%{--q:360deg}}@keyframes s{0%{--s:1}100%{--s:0}}',
  '.p{--X:(var(--x)*(1 + var(--s)*var(--g)));--Z:(var(--s)*var(--z));--Q:(var(--q) + var(--s)*var(--l)*1rad);',
  '--D:(var(--X)*sin(var(--Q)) + var(--Z)*cos(var(--Q)));opacity:calc(1 + var(--D)/420);',
  'transform:translate(calc((var(--X)*cos(var(--Q)) - var(--Z)*sin(var(--Q)) - var(--x))*1px),',
  'calc((var(--s)*var(--y) + var(--D)*.1)*1px))}',
  '.r{stroke-width:calc(var(--w)*(1 + var(--D)/650))}',
  '.v{animation:v 3s ease-in var(--e) backwards}@keyframes v{0%{opacity:.35}}',
  '@media (prefers-reduced-motion:reduce){*{animation:none!important}}',
].join('');
// The field behind the letter starts dim and comes up ring by ring from the middle.
const ring = (p) => Math.floor(Math.hypot(p.x - AXIS, p.y - MIDDLE) / 26);
const field = groupsOf(
  points.filter((p) => p.shade === 9),
  ring,
).map(([k, list]) => group('', { '--e': round(k * 0.03) + 's' }, paths(list, 'v')));
const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="30 40 640 544" width="640" height="544" role="img" aria-label="Acta">
<!-- Drawn by tools/share-cards/mark.mjs -->
<style>${css}</style>
<radialGradient id="g"><stop stop-color="#00b885" stop-opacity=".12"/><stop offset="1" stop-color="#00b885" stop-opacity="0"/></radialGradient>
<ellipse cx="350" cy="317" rx="246" ry="204" fill="url(#g)"/><g fill="none" stroke-linecap="round">${field.join('')}<g class="u">${swarm.join('')}</g></g>
</svg>
`;
fs.writeFileSync(path.join(assets, 'readme-mark.svg'), svg);
