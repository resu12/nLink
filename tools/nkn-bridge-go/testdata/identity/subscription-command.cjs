'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const { createHash } = require('node:crypto');
const path = require('node:path');
const bridge = path.resolve(__dirname, '../../../nkn-bridge/index.js');
const { cases } = require('./vectors.json');

if (require.main !== module) {
  require('./node.cjs'); // Key-only clients, no SDK transport.
  const { MultiClient } = createRequire(bridge)('nkn-sdk');
  MultiClient.prototype.getNonce = async () => 17;
  MultiClient.prototype.createTransaction = async function (payload, nonce) {
    assert.equal(nonce, 17);
    process.send(Buffer.from(payload.serializeBinary()).toString('hex'));
    throw new Error('unsigned fixture stop');
  };
} else {
  check().catch(() => {
    console.error('Offline Node bridge subscription failed.');
    process.exitCode = 1;
  });
}

async function check() {
  const { spawn } = require('node:child_process');
  const { once } = require('node:events');
  const { createInterface } = require('node:readline');
  const seedHex = Buffer.from(Array.from({ length: 32 }, (_, i) => i)).toString('hex');
  const child = spawn(process.execPath, ['--require', __filename, bridge], {
    env: { ...process.env, NLINK_BRIDGE_FAKE_NKN_RUNTIME: '0' },
    stdio: ['pipe', 'pipe', 'pipe', 'ipc'], timeout: 20000, windowsHide: true
  });
  const done = once(child, 'close');
  const records = [], expected = [], payloads = [];
  child.on('message', data => payloads.push(data));
  let diagnostics = '';
  child.stderr.setEncoding('utf8').on('data', chunk => { diagnostics += chunk; });
  const write = cmd => child.stdin.write(JSON.stringify(cmd) + '\n');
  const connect = i => {
    const id = String(i);
    expected.push(['ok', 'connect', id], ['ready', id]);
    write({ cmd: 'connect', id, connectId: id, identifier: cases[i].input, seedHex, numSubClients: 1 });
  };
  let index = 0;
  try {
    connect(index);
    for await (const line of createInterface({ input: child.stdout })) {
      assert.ok(!line.includes(seedHex));
      const r = JSON.parse(line);
      if (r.event === 'ready') {
        records.push(['ready', r.connectId]);
        for (const cmd of ['subscribe', 'unsubscribe']) {
          const id = cmd + index;
          expected.push(['error', cmd, id, 'unsigned fixture stop']);
          write({ cmd, id, topic: ' offline.subscribe ' });
        }
      } else if (r.event === 'ok') {
        records.push(['ok', r.cmd, r.id]);
      } else if (r.event === 'error') {
        records.push(['error', r.cmd, r.id, r.reason]);
        if (r.cmd === 'unsubscribe') {
          if (++index < cases.length) connect(index);
          else {
            expected.push(['disconnected', 'shutdown']);
            child.stdin.end('{"cmd":"shutdown"}\n');
          }
        }
      } else if (r.event === 'disconnected') {
        records.push([r.event, r.reason]);
      }
    }
    assert.equal((await done)[0], 0);
    assert.ok(!diagnostics.includes(seedHex));
    assert.deepEqual(records, expected);
    assert.equal(payloads.length, 16);
    const digest = createHash('sha256').update(payloads.join('\n') + '\n').digest('hex');
    assert.equal(digest, require('node:fs').readFileSync(path.join(__dirname, 'subscription.sha256'), 'utf8').trim());
    console.log('Node bridge: 8 connects, 16 unsigned payloads match, 16 correlated rejections');
  } finally {
    child.stdin.destroy();
    if (child.exitCode === null) child.kill();
  }
}
