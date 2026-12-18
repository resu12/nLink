'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const bridge = require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js');
const { publicKey, publicKeyB, cases, seedErrors } = require('./vectors.json');

// Public test vectors only. Never read a wallet, identity file or user-supplied seed.
const seed = Buffer.from(Array.from({ length: 32 }, (_, i) => i));
const seedB = Buffer.from(Array.from({ length: 32 }, (_, i) => i + 32));

if (require.main !== module) {
  // Preload in the child only. Keep the actual SDK Key and MultiClient address
  // construction, but replace the transport Client before any lane is created.
  require('node:net').Socket.prototype.connect = () => { throw new Error('Offline identity test'); };
  const load = createRequire(bridge);
  const sdk = createRequire(load.resolve('nkn-sdk'));
  assert.equal(sdk('../package.json').version, '1.3.6');
  const { Key } = sdk('./common');
  class KeyOnlyClient {
    constructor(options) {
      this.key = new Key(options.seed);
      assert.equal(this.key.publicKey, options.seed === seedB.toString('hex') ? publicKeyB : publicKey);
    }
    onConnect(handler) { setImmediate(handler); }
    onConnectFailed() {}
    onMessage() {}
    onWsError() {}
    close() {}
  }
  sdk('./client/client').default = KeyOnlyClient;
  assert.equal(load('nkn-sdk').Client, KeyOnlyClient);
} else {
  check().catch(() => {
    // Never print a child record, command, or assertion diff containing seed material.
    console.error('Offline identity check failed.');
    process.exitCode = 1;
  });
}

async function check() {
  const { spawn } = require('node:child_process');
  const { createHash } = require('node:crypto');
  const { once } = require('node:events');
  const { createInterface } = require('node:readline');
  const seedHex = seed.toString('hex');
  const seedBase64 = seed.toString('base64');
  assert.notEqual(publicKeyB, publicKey);
  const invalidHex = 'g'.repeat(64);
  const invalidBase64 = '!'.repeat(44);
  const rpcs = ['https://rpc-a.test', 'https://rpc-b.test'];
  const rpcKeys = ['abaaf283', '6a213cc8'];
  const malformed = [
    [{ seedHex, seedBase64 }, seedErrors.conflict],
    [{ seedHex: invalidHex, seedBase64: invalidBase64 }, seedErrors.conflict],
    [{ seedHex: seedHex.slice(1) }, seedErrors.invalidHex],
    [{ seedHex: invalidHex }, seedErrors.invalidHex],
    [{ seedBase64: invalidBase64 }, seedErrors.invalidBase64]
  ];
  const requests = [
    // Same identifier, A -> B -> rejected -> A. Only the seed changes identity.
    { test: cases[0], fields: { seedBase64 } },
    { test: { ...cases[0], publicKey: publicKeyB }, fields: { seedBase64: seedB.toString('base64') } },
    { test: cases[0], fields: { seedBase64: Buffer.concat([seed, Buffer.of(32)]).toString('base64') }, reason: seedErrors.wrongSize },
    { test: cases[0], fields: { seedBase64 } },
    // Each SDK rejection consumes RPC A; the next valid connect must select RPC B.
    { test: cases[0], fields: { seedHex: seed.subarray(0, 31).toString('hex') }, reason: seedErrors.wrongSize },
    { test: cases[0], fields: { seedHex: ' ' + seedHex.toUpperCase() + ' ', seedBase64: '' } },
    { test: cases[0], fields: { seedBase64: '!' + seedBase64.slice(0, -1), seedHex: '' } },
    // Follow every early rejection with a valid connect so two skipped turns can't cancel out.
    ...malformed.flatMap(([fields, reason], i) => [
      { test: cases[0], fields, reason },
      { test: cases[i], fields: { seedBase64 } }
    ]),
    ...cases.slice(malformed.length).map(test => ({ test, fields: { seedBase64 } })),
    ...cases.map(test => ({ test, fields: { seedHex } }))
  ];
  const secrets = new Set(requests.flatMap(r => Object.values(r.fields)).filter(Boolean));
  secrets.add(seedHex.toUpperCase());
  secrets.add(seedBase64.slice(0, -1));
  secrets.add(seedB.toString('hex'));
  secrets.add(seedB.toString('hex').toUpperCase());
  secrets.add(seedB.toString('base64').slice(0, -1));
  const child = spawn(process.execPath, ['--require', __filename, bridge], {
    env: { ...process.env, NLINK_BRIDGE_FAKE_NKN_RUNTIME: '0' },
    stdio: ['pipe', 'pipe', 'pipe'], timeout: 20000, windowsHide: true
  });
  let diagnostics = '';
  child.stderr.setEncoding('utf8').on('data', chunk => { diagnostics += chunk; });
  const exit = once(child, 'close');
  const lines = createInterface({ input: child.stdout });
  let index = 0;
  let ack = false;
  let awaitingHealth = false;
  let selections = 0;
  const progress = [];
  function connect() {
    const { test, fields } = requests[index];
    child.stdin.write(JSON.stringify({ cmd: 'connect', id: index, connectId: String(index),
      identifier: test.input, seedRpc: rpcs.join(';'), preflightRpcEnabled: true, ...fields }) + '\n');
  }
  function advance() {
    ack = false;
    if (++index < requests.length) connect();
    else child.stdin.end('{"cmd":"shutdown"}\n');
  }
  try {
    connect();
    for await (const line of lines) {
      for (const secret of secrets) assert.ok(!line.includes(secret));
      const r = JSON.parse(line);
      if (awaitingHealth && r.event === 'bridge_transport_health_summary') {
        assert.equal(progress.length, 0);
        assert.equal(r.connect_id, String(index));
        assert.equal(r.connect_key, createHash('sha1').update(String(index)).digest('hex').slice(0, 8));
        const last = (selections - 1) % rpcs.length;
        assert.equal(r.selected_rpc, rpcs[last]);
        assert.equal(r.selected_rpc_key, rpcKeys[last]);
        assert.equal(r.selected_rpc_stage, 'initial');
        assert.equal(r.ready_emitted, 0);
        assert.deepEqual([r.control_ready, r.media_ready, r.bulk_ready], [0, 0, 0]);
        assert.equal(r.client_ready_age_ms, -1);
        awaitingHealth = false;
        advance();
        continue;
      }
      if (r.event?.startsWith('rpc_')) {
        assert.equal(r.connectId, String(index));
        progress.push(r);
        continue;
      }
      if (!['ok', 'ready', 'error'].includes(r.event)) continue;
      assert.equal(awaitingHealth, false);
      const { test, reason } = requests[index];
      if (!ack && (!reason || reason === seedErrors.wrongSize)) {
        assert.deepEqual(progress.map(p => p.event), ['rpc_preflight', 'rpc_selected']);
        const selected = progress[1];
        assert.equal(selected.rpc, rpcs[selections++ % 2]);
        assert.equal(selected.stage, 'initial');
        assert.equal(selected.tls, 0);
        progress.length = 0;
      }
      assert.equal(progress.length, 0);
      if (r.event === 'ready') {
        assert.ok(ack && !reason);
        assert.equal(r.connectId, String(index));
        const key = test.publicKey ?? publicKey;
        const expected = test.lanes.map(id => id ? id + '.' + key : key);
        assert.deepEqual([r.controlAddress, r.mediaAddress, r.bulkAddress], expected);
        assert.equal(r.address, expected[0]);
      } else {
        assert.equal(r.cmd, 'connect');
        assert.equal(r.id, index);
        assert.equal(ack, false);
        if (r.event === 'ok') {
          assert.ok(!reason);
          ack = true;
          continue;
        }
        assert.ok(reason);
        assert.equal(r.reason, reason);
        // Don't let the next valid connect replace the rejected attempt before the tick.
        awaitingHealth = true;
        continue;
      }
      advance();
    }
    assert.equal((await exit)[0], 0);
    for (const secret of secrets) assert.ok(!diagnostics.includes(secret));
    assert.equal(index, requests.length);
    console.log(`Node SDK 1.3.6: A -> B -> rejected -> A: 3 ACKs, 3 ready, 9 lane addresses; ${cases.length * 3} addresses per encoding, ${malformed.length + 2} rejection summaries, 2 normalization cases; no seed echoes.`);
  } catch {
    console.error(`Offline identity check failed at request index ${index}.`);
    process.exitCode = 1;
  } finally {
    child.stdin.destroy();
  }
}
