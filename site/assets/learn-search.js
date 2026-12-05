// The ranking behind the question on /learn. `learnSearch(entries)` reads the how-to index once and returns
// `find(text)`: the entries that answer what a reader typed, best first. It touches no page, so the asks in
// learn/asks.json run it as it ships.
globalThis.learnSearch = entries => {
  const filler = new Set(
    ('a an the to of in on at for with and or how do does i my is it its be can until that this when from by as into acta job jobs some only like process '
      + 'what which should want need then use using').split(' ')
  );
  const negation = new Set('no not dont doesnt cant cannot never wont isnt arent didnt without'.split(' '));
  const vowel = /[aeiouy]/;
  // One spelling for the forms of a word: retry, retries, retried and retrying are one, and so are cookie and
  // cookies. A cut that would leave under three letters or no vowel is not made, so "string" stays whole. A doubled
  // last letter becomes one, as stopped is stop and cancelled is cancel; a short word keeps its ll, ss or zz, so
  // filling is fill and never file, and roll is never role.
  const cut = (word, ending, put = '') => {
    if (!word.endsWith(ending)) return null;
    const rest = word.slice(0, word.length - ending.length);
    return rest.length >= 3 && vowel.test(rest) ? rest + put : null;
  };
  const stem = word => {
    if (/[0-9:]/.test(word)) return word;
    if (word.length < 4) return word.replace(/([^aeiou])y$/, '$1i');
    let s = cut(word, 'ies', 'i') ?? cut(word, 'ied', 'i') ?? (/(ss|us|is)$/.test(word) ? null : cut(word, 's')) ?? word;
    s = cut(s, 'ing') ?? cut(s, 'ed') ?? (s.length >= 6 ? cut(s, 'ly') : null) ?? s;
    s = (cut(s, 'e') ?? s).replace(/([^aeiou])y$/, '$1i');
    if (s.length < 4 || !/([b-df-hj-np-tv-z])\1$/.test(s)) return s;
    return /[lsz]$/.test(s) && s.match(/[aeiouy]+/g).length < 2 ? s : s.slice(0, -1);
  };
  const split = text => text.toLowerCase().replace(/['’]/g, '').split(/[^a-z0-9:]+/).filter(Boolean);
  const fold = word => (negation.has(word) ? 'no' : word);
  const indexed = text => new Set(split(text).map(fold).map(stem));

  // A how-to's own search words say most, and the first of them is the word it is the home of; its title comes
  // next; the names in its code and the prose around them say least.
  const items = entries.map((entry, order) => ({
    entry,
    order,
    title: indexed(entry.t),
    fields: [
      [indexed(split(entry.k)[0] ?? ''), 10],
      [indexed(entry.k), 8],
      [indexed(entry.t), 6],
      [indexed(entry.f), 2],
      [indexed(entry.d), 2],
      [indexed(entry.x), 1],
    ],
    api: new Set(split(entry.a)),
  }));

  // How well a typed word names an index word: all of it, or the start of it while it is still being typed.
  const fit = (typed, word) => (typed === word ? 1 : typed.length >= 3 && word.startsWith(typed) ? (0.6 * typed.length) / word.length : 0);
  const best = (typed, set) => {
    if (set.has(typed)) return 1;
    let most = 0;
    for (const word of set) most = Math.max(most, fit(typed, word));
    return most;
  };

  return text => {
    const asked = words => words.map(fold).filter(word => word.length > 1 && !filler.has(word));
    const typed = asked(split(text));
    const query = [...new Set(typed)].map(raw => ({ raw, stem: stem(raw), next: typed[typed.indexOf(raw) + 1], before: typed[typed.indexOf(raw) - 1] }));
    if (!query.length) return [];
    // A name typed as code is written, MaxAttempts, is also its words. They add to a how-to that answers the name
    // and ask nothing of one that does not, so the how-to about max attempts stands before every caller of it. Each
    // is a finished word, so it names a whole index word or none.
    const parts = asked(split(text.replace(/([a-z0-9])([A-Z])/g, '$1 $2'))).filter(word => !typed.includes(word));
    query.push(...[...new Set(parts)].map(raw => ({ raw, stem: stem(raw), part: true })));
    // A name in the code is found as written, or as the two words that make it: "rate limit" is RateLimit.
    const named = (word, api) => Math.max(best(word.raw, api), word.next ? best(word.raw + word.next, api) : 0, word.before ? best(word.before + word.raw, api) : 0);
    // For each word the field that holds it best counts, once: [how well it is matched, what that match is worth].
    const hit = (word, item) =>
      (word.part
        ? item.fields.map(([set, weight]) => [+set.has(word.stem), weight])
        : [...item.fields.map(([set, weight]) => [best(word.stem, set), weight]), [named(word, item.api), 3]]
      ).reduce(
        ([well, worth], [fitted, weight]) => [Math.max(well, fitted), Math.max(worth, fitted * weight)],
        [0, 0]
      );
    const hits = items.map(item => query.map(word => hit(word, item)));
    // A word that few how-tos carry says more than one that many do; a word none carries says nothing.
    const rarity = query.map((_, n) => {
      const carried = hits.filter(row => row[n][0] > 0).length;
      return carried ? Math.log(1 + items.length / carried) : 0;
    });
    const counted = query.map((word, n) => (word.raw === 'no' || word.part ? 0 : rarity[n]));
    const whole = counted.reduce((sum, r) => sum + r, 0);
    if (!whole) return [];
    const ranked = items.map((item, i) => {
      const row = hits[i];
      // The share of the question a how-to answers. "no" adds to a how-to that says it and costs none that does not.
      const share = row.reduce((sum, [well], n) => sum + counted[n] * well, 0) / whole;
      const points = row.reduce((sum, [, worth], n) => sum + worth * rarity[n], 0);
      const inTitle = query.filter(word => item.title.has(word.stem)).length;
      return { item, share, score: points * share, inTitle };
    });
    // Most of the question should fit; when no how-to manages that, the closest ones are still worth showing.
    const fits = ranked.filter(r => r.share >= 0.5);
    return (fits.length ? fits : ranked.filter(r => r.share > 0))
      .sort((a, b) => b.score - a.score || b.inTitle - a.inTitle || a.item.order - b.item.order)
      .slice(0, 8)
      .map(r => r.item.entry);
  };
};
