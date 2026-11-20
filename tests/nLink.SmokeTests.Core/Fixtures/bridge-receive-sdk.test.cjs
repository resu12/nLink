const test = require('node:test');
const assert = require('node:assert/strict');
const { MultiClient } = require('./bridge-receive-sdk.cjs');

test('closing before the next turn suppresses only the retired ready callbacks', async () => {
  const lanes = ['peer', 'peer-media', 'peer-bulk'];
  const seen = [];
  const retired = lanes.map(id => new MultiClient({ identifier: id }));
  retired.forEach((client, i) => client.onConnect(() => seen.push('retired:' + lanes[i])));
  retired.forEach(client => client.close());
  lanes.forEach(id => new MultiClient({ identifier: id }).onConnect(() => seen.push('current:' + id)));
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(seen, lanes.map(id => 'current:' + id));
});

test('a control release and a media close affect only their own connection', async () => {
  function connection() {
    const [control, media] = ['peer', 'peer-media', 'peer-bulk'].map(identifier => new MultiClient({ identifier }));
    const frames = [];
    media.onMessage(({ src, data }) => frames.push([src, ...data]));
    return { control, media, frames };
  }

  const old = connection();
  const first = old.media.send('hold-media.fixture', Buffer.from([1]));
  const next = connection(); // Same identifiers, different client objects.
  assert.throws(() => next.control.send('release-media.fixture'), /media gate not occupied/);
  const second = next.media.send('hold-media.fixture', Buffer.from([42]));
  const canceled = assert.rejects(first, /fixture media lane closed/);
  old.media.close();
  await canceled;
  assert.throws(() => old.control.send('release-media.fixture'), /media gate not occupied/);
  assert.deepEqual(old.frames, [['entered-media.fixture', 1]]);
  assert.deepEqual(next.frames, [['entered-media.fixture', 42]]);
  next.control.send('release-media.fixture');
  await second;
  assert.deepEqual(next.frames, [['entered-media.fixture', 42], ['hold-media.fixture', 42]]);
});

test('releasing bulk does not release or close held media on the same connection', async () => {
  const [control, media, bulk] = ['peer', 'peer-media', 'peer-bulk'].map(identifier => new MultiClient({ identifier }));
  const seen = [];
  for (const lane of [media, bulk]) lane.onMessage(({ src }) => seen.push(src));
  const m = media.send('hold-media.fixture', Buffer.from([1]));
  const b = bulk.send('hold-bulk.fixture', Buffer.from([2]));
  control.send('release-bulk.fixture');
  await b;
  assert.deepEqual(seen, ['entered-media.fixture', 'entered-bulk.fixture', 'hold-bulk.fixture']);
  control.send('release-media.fixture');
  await m;
  assert.equal(seen.at(-1), 'hold-media.fixture');
});

test('named bulk holds can all enter; release selects one and close rejects only the retiring holds', async () => {
  function connection() {
    const [control, , bulk] = ['peer', 'peer-media', 'peer-bulk'].map(identifier => new MultiClient({ identifier }));
    const seen = [];
    bulk.onMessage(({ src }) => seen.push(src));
    return { bulk, seen,
      hold: id => bulk.send(`hold-bulk-${id}.fixture`, Buffer.from([id])),
      release: id => control.send(`release-bulk-${id}.fixture`) };
  }
  const old = connection();
  const sends = [1, 2, 3, 4].map(old.hold);
  assert.deepEqual(old.seen, [1, 2, 3, 4].map(id => `entered-bulk-${id}.fixture`));
  old.release(2);
  await sends[1];
  assert.throws(() => old.release(2), /bulk gate not occupied/);
  const next = connection();
  const survivor = next.hold(1);
  const canceled = [0, 2, 3].map(i => assert.rejects(sends[i], /fixture bulk lane closed/));
  old.bulk.close();
  await Promise.all(canceled);
  assert.throws(() => old.release(1), /bulk gate not occupied/);
  assert.deepEqual(old.seen.filter(src => src.startsWith('hold-')), ['hold-bulk-2.fixture']);
  next.release(1);
  await survivor;
  assert.deepEqual(next.seen, ['entered-bulk-1.fixture', 'hold-bulk-1.fixture']);
});
