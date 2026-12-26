'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const bridge = require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js');
const { publicKeyB } = require('./vectors.json');
const [control] = require('./send-vectors.json');

if (require.main !== module) {
  // Reuse the offline SDK packet capture, including decryption and no-reply checks.
  require('./send.cjs');
  const { MultiClient } = createRequire(bridge)('nkn-sdk');
  MultiClient.prototype.getSubscribers = async function (name, { offset, limit, txPool }) {
    process.send({ name, offset, limit, txPool: Boolean(txPool) });
    if (name === 'empty') return { subscribers: [], subscribersInTxPool: [] };
    if (name === 'failed' && offset === 0) {
      return { subscribers: Array.from({ length: 1000 }, (_, i) => 'peer' + i + '.' + publicKeyB),
        subscribersInTxPool: [] };
    }
    if (name === 'pending') {
      return { subscribers: [], subscribersInTxPool: [control.recipient + '.' + publicKeyB] };
    }
    throw new Error('fixture page limit');
  };
} else {
  check().catch(error => {
    console.error('Offline Node bridge publish failed:', error.code || error.name,
      error.stack?.split('\n').find(line => line.includes('publish-command.cjs:')));
    process.exitCode = 1;
  });
}

async function check() {
  const { spawn } = require('node:child_process');
  const { once } = require('node:events');
  const { createInterface } = require('node:readline');
  const child = spawn(process.execPath, ['--require', __filename, bridge], {
    env: { ...process.env, NLINK_BRIDGE_FAKE_NKN_RUNTIME: '0' },
    stdio: ['pipe', 'pipe', 'pipe', 'ipc'], timeout: 20000, windowsHide: true
  });
  const done = once(child, 'close');
  const replies = [], queries = [], packets = [];
  child.on('message', record => (record.name ? queries : packets).push(record));
  const seed = Buffer.from(Array.from({ length: 32 }, (_, i) => i)).toString('hex');
  let diagnostics = '';
  child.stderr.setEncoding('utf8').on('data', chunk => { diagnostics += chunk; });
  const write = cmd => child.stdin.write(JSON.stringify(cmd) + '\n');
  try {
    write({ cmd: 'connect', id: 'connect', identifier: control.sender, seedHex: seed, numSubClients: 1 });
    let ready = 0;
    for await (const line of createInterface({ input: child.stdout })) {
      assert.ok(!line.includes(seed));
      const r = JSON.parse(line);
      if (r.event === 'ready') {
        assert.equal(++ready, 1);
        for (const [id, hex] of [['empty', '01'], ['failed', '02'], ['pending', control.hex]]) {
          write({ cmd: 'publish', id, topic: ' ' + id + ' ', payloadBase64: Buffer.from(hex, 'hex').toString('base64') });
        }
        write({ cmd: 'ping', id: 'after' });
      } else if (r.type === 'pong') {
        replies.push([r.type, r.id]);
        child.stdin.end('{"cmd":"shutdown"}\n');
      } else if (r.cmd === 'publish' || r.event === 'error' || (r.event === 'ok' && r.cmd !== 'connect')) {
        replies.push([r.event, r.cmd, r.id, r.reason]);
      }
    }
    assert.equal((await done)[0], 0);
    assert.ok(!diagnostics.includes(seed));
    assert.deepEqual(replies, [
      ['error', 'publish', 'empty', 'no destinations'],
      ['error', 'publish', 'failed', 'fixture page limit'],
      ['ok', 'publish', 'pending', undefined],
      ['pong', 'after']
    ]);
    assert.deepEqual(queries, ['empty', 'failed', 'failed', 'pending'].map((name, i) =>
      ({ name, offset: i === 2 ? 1000 : 0, limit: 1000, txPool: i !== 2 })));
    assert.deepEqual(packets.map(p => p.channel), ['control']);
    console.log('Node bridge: empty and failed rejected, one pending publish, pong; one encrypted control packet');
  } finally {
    child.stdin.destroy();
    if (child.exitCode === null) child.kill();
  }
}
