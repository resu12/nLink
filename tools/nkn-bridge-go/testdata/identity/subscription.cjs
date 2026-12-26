'use strict';

const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const { createRequire } = require('node:module');
const { cases, publicKey } = require('./vectors.json');
require('node:net').Socket.prototype.connect = () => { throw new Error('Offline subscription test'); };
const load = createRequire(require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js'));
const sdk = createRequire(load.resolve('nkn-sdk'));
assert.equal(sdk('../package.json').version, '1.3.6');
const { MultiClient } = load('nkn-sdk');
const { transaction } = sdk('./common').pb;

async function check() {
  const digest = createHash('sha256');
  const stop = new Error('Stopped before signing');
  const topic = 'offline.subscribe';
  for (const { lanes: [identifier] } of cases) {
    for (const subscribe of [true, false]) {
      let calls = 0;
      const client = {
        getPublicKey: () => publicKey,
        getNonce: async () => 17,
        createTransaction(payload, nonce) {
          calls++;
          assert.equal(nonce, 17);
          const kind = subscribe ? transaction.Subscribe : transaction.Unsubscribe;
          assert.equal(payload.getType(), subscribe ? transaction.PayloadType.SUBSCRIBE_TYPE : transaction.PayloadType.UNSUBSCRIBE_TYPE);
          const body = kind.deserializeBinary(payload.getData_asU8());
          assert.equal(Buffer.from(body.getSubscriber_asU8()).toString('hex'), publicKey);
          assert.equal(body.getIdentifier(), identifier);
          assert.equal(body.getTopic(), topic);
          if (subscribe) {
            assert.equal(body.getDuration(), 1440);
            assert.equal(body.getMeta(), '');
          }
          digest.update(Buffer.from(payload.serializeBinary()).toString('hex') + '\n');
          throw stop;
        }
      };
      const operation = subscribe ? MultiClient.prototype.subscribe.call(client, topic, 1440, identifier)
        : MultiClient.prototype.unsubscribe.call(client, topic, identifier);
      await assert.rejects(operation, error => error === stop);
      assert.equal(calls, 1);
    }
  }
  assert.equal(cases.length, 8);
  const expected = require('node:fs').readFileSync(require('node:path').join(__dirname, 'subscription.sha256'), 'utf8').trim();
  assert.equal(digest.digest('hex'), expected);
  console.log('Node: 16 unsigned subscription payloads match the shared digest');
}

check().catch(error => {
  console.error('Offline Node SDK subscription failed:', error.code || error.name,
    error.stack?.split('\n').find(line => line.includes('subscription.cjs:')));
  process.exitCode = 1;
});
