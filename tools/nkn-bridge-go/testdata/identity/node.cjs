'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const bridge = require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js');
const { publicKey, cases } = require('./vectors.json');

// Public test vector only. Never read a wallet, identity file or user-supplied seed.
const seed = Buffer.from(Array.from({ length: 32 }, (_, i) => i));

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
      assert.equal(this.key.publicKey, publicKey);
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
  check().catch(err => { console.error(err); process.exitCode = 1; });
}

async function check() {
  const { spawn } = require('node:child_process');
  const { once } = require('node:events');
  const { createInterface } = require('node:readline');
  const child = spawn(process.execPath, ['--require', __filename, bridge], {
    env: { ...process.env, NLINK_BRIDGE_FAKE_NKN_RUNTIME: '0' },
    stdio: ['pipe', 'pipe', 'inherit'], timeout: 20000, windowsHide: true
  });
  const exit = once(child, 'close');
  const lines = createInterface({ input: child.stdout });
  let index = 0;
  function connect() {
    child.stdin.write(JSON.stringify({ cmd: 'connect', id: index, connectId: String(index),
      identifier: cases[index].input, seedBase64: seed.toString('base64') }) + '\n');
  }
  try {
    connect();
    for await (const line of lines) {
      const r = JSON.parse(line);
      assert.notEqual(r.event, 'error');
      if (r.event !== 'ready') continue;
      assert.equal(r.connectId, String(index));
      const expected = cases[index].lanes.map(id => id ? id + '.' + publicKey : publicKey);
      assert.deepEqual([r.controlAddress, r.mediaAddress, r.bulkAddress], expected);
      assert.equal(r.address, expected[0]);
      if (++index < cases.length) connect();
      else child.stdin.end('{"cmd":"shutdown"}\n');
    }
    assert.equal((await exit)[0], 0);
    assert.equal(index, cases.length);
    console.log(`Node SDK 1.3.6: public key and ${index * 3} lane addresses matched (${index} cases).`);
  } finally {
    child.stdin.destroy();
  }
}
