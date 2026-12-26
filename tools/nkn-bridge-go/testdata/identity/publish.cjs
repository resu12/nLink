'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const { publicKey, publicKeyB } = require('./vectors.json');
const [control] = require('./send-vectors.json');
const topic = 'offline.publish';
const data = Buffer.from(control.hex, 'hex');

require('node:net').Socket.prototype.connect = () => { throw new Error('Offline publish test'); };
const load = createRequire(require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js'));
const sdk = createRequire(load.resolve('nkn-sdk'));
assert.equal(sdk('../package.json').version, '1.3.6');
const { Client, MultiClient } = load('nkn-sdk');
const { pb } = sdk('./common');
const messages = sdk('./client/message');

Client.prototype._connect = function () {
  this.node = { pubkey: this.identifier === control.sender ? publicKeyB : publicKey };
  this.responseManager.add = () => assert.fail('Unexpected reply waiter');
  setImmediate(() => {
    this.isReady = true;
    for (const ready of this.eventListeners.connect) ready();
  });
};

async function check() {
  const peer = (identifier, offset) => new MultiClient({ identifier, originalClient: true,
    numSubClients: 0, tls: false, seed: Buffer.from(Array.from({ length: 32 }, (_, i) => i + offset)).toString('hex') });
  const tx = peer(control.sender, 0), rx = peer(control.recipient, 32);
  try {
    const sender = tx.clients[''], receiver = rx.clients[''];
    const packets = [], deliveries = [];
    sender.ws = { send: bytes => packets.push(bytes), close() {} };
    receiver.ws = { send() {}, close() {} }; // No application reply; SDK ACKs are tested separately.
    await Promise.all([sender, receiver].map(client => new Promise(resolve => client.onConnect(resolve))));
    assert.equal(sender.addr, control.sender + '.' + publicKey);
    assert.equal(receiver.addr, control.recipient + '.' + publicKeyB);
    rx.onMessage(msg => { deliveries.push(msg); });

    for (const pending of [false, true]) {
      const queries = [];
      tx.getSubscribers = async (name, options) => {
        queries.push({ name, ...options });
        return { subscribers: pending ? [] : [receiver.addr], subscribersInTxPool: pending ? [receiver.addr] : [] };
      };
      await tx.publish(topic, data, { txPool: true });
      assert.deepEqual(queries, [{ name: topic, offset: 0, limit: 1000, txPool: true }]);
      assert.equal(packets.length, 1);
      const packet = pb.messages.ClientMessage.deserializeBinary(packets.shift());
      assert.equal(packet.getMessageType(), pb.messages.ClientMessageType.OUTBOUND_MESSAGE);
      const outbound = pb.messages.OutboundMessage.deserializeBinary(packet.getMessage_asU8());
      assert.deepEqual(outbound.getDestsList(), [receiver.addr]);
      const payloads = outbound.getPayloadsList_asU8();
      assert.equal(payloads.length, 1);

      // Replace only the node routing wrapper. Never supply a topic to the receiver.
      const inbound = new pb.messages.InboundMessage();
      inbound.setSrc(sender.addr);
      inbound.setPayload(payloads[0]);
      const frame = messages.newClientMessage(pb.messages.ClientMessageType.INBOUND_MESSAGE,
        inbound.serializeBinary(), pb.messages.CompressionType.COMPRESSION_NONE);
      assert.equal(await receiver._handleMsg(frame.serializeBinary()), true);
      assert.equal(deliveries.length, 1);
      const msg = deliveries.shift();
      assert.equal(msg.src, sender.addr);
      assert.equal(msg.isEncrypted, true);
      assert.equal(msg.payloadType, pb.payloads.PayloadType.BINARY);
      assert.equal(Buffer.from(msg.payload).toString('hex'), control.hex);
      assert.equal(msg.topic, undefined);
      assert.equal(Boolean(msg.isTopic || msg.isTopicMessage), false);
      console.log('Node publish:', pending ? 'pending' : 'confirmed', 'one encrypted delivery, exact bytes and source, no topic');
    }
    let queries = 0;
    tx.getSubscribers = async () => {
      queries++;
      return { subscribers: [], subscribersInTxPool: [] };
    };
    await assert.rejects(tx.publish(topic, data, { txPool: true }),
      { name: 'InvalidDestinationError', message: 'no destinations' });
    assert.equal(queries, 1);
    assert.equal(packets.length, 0);
    console.log('Node publish: no subscribers, rejected with zero packets');
  } finally {
    await Promise.all([tx.close(), rx.close()]);
  }
}

const deadline = setTimeout(() => {
  console.error('Offline Node SDK publish check timed out.');
  process.exit(1);
}, 10000);
check().catch(error => {
  console.error('Offline Node SDK publish check failed:', error.code || error.name,
    error.stack?.split('\n').find(line => line.includes('publish.cjs:')));
  process.exitCode = 1;
}).finally(() => clearTimeout(deadline));
