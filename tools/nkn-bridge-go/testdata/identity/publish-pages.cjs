'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const { publicKeyB } = require('./vectors.json');
const [control] = require('./send-vectors.json');
require('node:net').Socket.prototype.connect = () => { throw new Error('Offline pagination test'); };
const load = createRequire(require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js'));
assert.equal(createRequire(load.resolve('nkn-sdk'))('../package.json').version, '1.3.6');
const { MultiClient } = load('nkn-sdk');

// Exercise the SDK's real pagination, stopping at the send boundary.
async function check(tail, reject = false) {
  const topic = 'offline.publish';
  const address = id => id + '.' + publicKeyB;
  const first = Array.from({ length: 1000 }, (_, i) => address('peer' + i));
  const pending = address('pending');
  const last = tail ? [address('last')] : [];
  const calls = [], sends = [];
  const fixture = {
    async getSubscribers(name, options) {
      calls.push({ name, ...options });
      if (calls.length > 2) throw new Error('Unexpected extra page');
      if (calls.length === 1) return { subscribers: first.slice(), subscribersInTxPool: [pending] };
      if (reject) throw new Error('Second page failed');
      return { subscribers: last.slice() };
    },
    async send(destinations, data, options) {
      sends.push({ destinations, hex: Buffer.from(data).toString('hex'), noReply: options.noReply });
    }
  };
  const publish = MultiClient.prototype.publish.call(fixture, topic, Buffer.from(control.hex, 'hex'), { txPool: true });
  if (reject) await assert.rejects(publish, /Second page failed/);
  else await publish;
  assert.deepEqual(calls, [
    { name: topic, offset: 0, limit: 1000, txPool: true },
    { name: topic, offset: 1000, limit: 1000 }
  ]);
  if (reject) {
    assert.deepEqual(sends, []);
    console.log('Node publish: second page failed, zero sends');
    return;
  }
  assert.deepEqual(sends, [{ destinations: [...first, ...last, pending], hex: control.hex, noReply: true }]);
  console.log('Node publish: offsets 0/1000; final page', tail, 'one send to', first.length + tail + 1, 'subscribers');
}

check(0).then(() => check(1)).then(() => check(0, true)).catch(error => {
  console.error('Offline Node SDK pagination failed:', error.code || error.name);
  process.exitCode = 1;
});
