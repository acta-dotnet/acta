// What a reader types into the question on /learn, and the how-to that must answer it: the asks of learn/asks.json,
// run against the index the generated hub carries and the ranking script it loads. Run after `Acta.Emit -- docs`: node --test "tests/LearnSearch/*.test.js".
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.join(__dirname, '..', '..');
const read = file => fs.readFileSync(path.join(root, file), 'utf8');
const hub = read('site/learn.html');
const index = JSON.parse(/<script type="application\/json" id="how-to-index">([\s\S]*?)<\/script>/.exec(hub)[1]);
const asks = JSON.parse(read('learn/asks.json'));

// The scripts the hub runs, in its order. The ranking is loaded the way the page loads it: a plain script that sets
// one global.
const scripts = Array.from(hub.replace(/<!--[\s\S]*?-->/g, '').matchAll(/<script src="([^"]+)"/g), tag => tag[1]);
const ranking = scripts.find(src => src.endsWith('/learn-search.js'));
const page = vm.createContext({});
if (ranking) vm.runInContext(read('site' + ranking), page);
const find = page.learnSearch?.(index);
// The answer is an array of the page's own world; copied here so an assertion compares it with one of this file's. A
// how-to is named by its number, a tutorial by its name.
const answers = query => Array.from(find(query), entry => entry.u.split('/').pop().replace(/^(\d{3})-.*$/, '$1'));

test('every index entry carries what the ranking and a result line read', () => {
  for (const entry of index) {
    for (const field of ['u', 't', 's', 'k', 'f', 'a', 'x', 'd', 'm']) {
      assert.equal(typeof entry[field], 'string', `${entry.u} has no "${field}"`);
    }
  }
});

test('the hub loads the ranking before the script that calls it', () => {
  const caller = scripts.findIndex(src => src.endsWith('/learn.js'));
  assert.ok(ranking, 'site/learn.html does not load learn-search.js');
  assert.ok(caller >= 0, 'site/learn.html does not load learn.js');
  assert.ok(scripts.indexOf(ranking) < caller, 'learn-search.js must come before learn.js');
  assert.match(read('site' + scripts[caller]), /\blearnSearch\(/, 'learn.js does not call learnSearch');
});

test('there is an index to ask, and there are asks', () => {
  assert.ok(index.length > 0, 'the hub carries no how-to');
  assert.ok(Object.keys(asks.first).length > 0, 'learn/asks.json has no ask');
  assert.ok(asks.nothing.length > 0, 'learn/asks.json names no question that must find nothing');
});

for (const [query, wanted] of Object.entries(asks.first)) {
  test(`"${query}" finds ${[].concat(wanted).join(' or ')} first`, () => {
    const found = answers(query);
    assert.ok([].concat(wanted).includes(found[0]), `found ${found.join(', ') || 'nothing'}`);
  });
}

for (const query of asks.nothing) {
  test(`"${query}" finds nothing`, () => assert.deepEqual(answers(query), []));
}

test('a gap is not also an ask', () => {
  for (const query of asks.gaps) assert.ok(!(query in asks.first), `"${query}" is in both lists`);
});
