'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const { publicKey, publicKeyB } = require('./vectors.json');
const lanes = require('./send-vectors.json');

require('node:net').Socket.prototype.connect = () => { throw new Error('Offline receive test'); };
const load = createRequire(require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js'));
const sdk = createRequire(load.resolve('nkn-sdk'));
assert.equal(sdk('../package.json').version, '1.3.6');
const { Client, MultiClient } = load('nkn-sdk');
const { Key, pb } = sdk('./common');
const messages = sdk('./client/message');
const seed = Buffer.from(Array.from({ length: 32 }, (_, i) => i));
const sender = new Key(seed.toString('hex'));
assert.equal(sender.publicKey, publicKey);

// No dial. Every client in the selected topology is ready to ACK.
Client.prototype._connect = function () {
  this.node = { pubkey: publicKey };
  setImmediate(() => {
    this.isReady = true;
    for (const ready of this.eventListeners.connect) ready();
  });
};

async function inbound(src, id, data, noReply) {
  const payload = messages.newBinaryPayload(data, null, id);
  payload.setNoReply(noReply);
  const { message, nonce } = await sender.encrypt(payload.serializeBinary(), publicKeyB);
  const frame = new pb.messages.InboundMessage();
  frame.setSrc(src);
  frame.setPayload(messages.newMessage(message, true, nonce).serializeBinary());
  return messages.newClientMessage(pb.messages.ClientMessageType.INBOUND_MESSAGE,
    frame.serializeBinary(), pb.messages.CompressionType.COMPRESSION_NONE).serializeBinary();
}

function checkMessage(msg, src, id, hex, noReply) {
  assert.equal(msg.isEncrypted, true);
  assert.equal(msg.noReply, noReply);
  assert.equal(msg.src, src);
  assert.deepEqual(Buffer.from(msg.messageId), id);
  assert.equal(msg.payloadType, pb.payloads.PayloadType.BINARY);
  assert.equal(Buffer.from(msg.payload).toString('hex'), hex);
}

async function overlapCopies(clients, frames, sources, id, hex, noReply) {
  // Hold both decrypted copies immediately before the real MultiClient handlers.
  const gate = Promise.withResolvers();
  const arrivals = [];
  const timer = setTimeout(() => gate.reject(new Error('Missing subclient copy')), 2000);
  try {
    const results = await Promise.all(clients.map((client, i) => {
      const listeners = client.eventListeners.message;
      assert.equal(listeners.length, 1);
      const receive = listeners[0];
      listeners[0] = async msg => {
        listeners[0] = receive;
        arrivals[i] = msg;
        if (arrivals[0] && arrivals[1]) gate.resolve();
        await gate.promise;
        return receive(msg);
      };
      return client._handleMsg(frames[i]);
    }));
    assert.deepEqual(results, [true, true]);
    sources.forEach((src, i) => checkMessage(arrivals[i], src, id, hex, noReply));
  } finally {
    clearTimeout(timer);
  }
}

async function checkSaturation(mc, lane, index, src, checkReplies) {
  // Node has callbacks, not a bounded receive channel. Hold A and B until consumed.
  const delivered = [];
  let gate;
  mc.onMessage(async msg => {
    if (gate) {
      gate.arrived.resolve(msg);
      await gate.release.promise;
    }
    delivered.push(msg);
  });
  for (const noReply of [false, true]) {
    const [a, b, c] = await Promise.all(['41', '42', '43'].map(async (tag, offset) => {
      const id = Buffer.alloc(8);
      id.writeUInt32BE(index * 6 + Number(noReply) * 3 + offset + 1, 4);
      const hex = lane.hex + tag;
      return { id, hex, frame: await inbound(src, id, Buffer.from(hex, 'hex'), noReply) };
    }));
    async function hold(packet) {
      const arrived = Promise.withResolvers(), release = Promise.withResolvers();
      gate = { arrived, release };
      const done = mc.defaultClient._handleMsg(packet.frame);
      const msg = await Promise.race([arrived.promise, done]);
      gate = null;
      checkMessage(msg, src, packet.id, packet.hex, noReply);
      return async () => {
        release.resolve();
        assert.equal(await done, true);
        checkMessage(delivered.shift(), src, packet.id, packet.hex, noReply);
        assert.equal(delivered.length, 0);
        return checkReplies(packet.id, !noReply);
      };
    }

    const drainA = await hold(a);
    const drainB = await hold(b);
    assert.equal(delivered.length, 0);
    await checkReplies(a.id, false);
    const ackA = await drainA();
    assert.equal(await mc.defaultClient._handleMsg(b.frame), true);
    assert.equal(delivered.length, 0);
    await checkReplies(b.id, false);
    const ackB = await drainB();
    assert.equal(await mc.defaultClient._handleMsg(c.frame), true);
    checkMessage(delivered.shift(), src, c.id, c.hex, noReply);
    assert.equal(delivered.length, 0);
    const ackC = await checkReplies(c.id, !noReply);
    console.log('Node', lane.channel, { noReply, delivered: 'ABC', retryB: 0, acks: ackA + ackB + ackC, unexpected: 0 });
  }
}

async function checkLane(lane, index, mode) {
  const overlap = mode === 'overlapping';
  const mc = new MultiClient({ identifier: lane.recipient, seed: seed.map(i => i + 32).toString('hex'),
    originalClient: !overlap, numSubClients: overlap ? 2 : 0, tls: false });
  try {
    const keys = overlap ? ['__0__', '__1__'] : [''];
    assert.deepEqual(Object.keys(mc.clients).sort(), keys);
    const clients = keys.map(key => mc.clients[key]);
    await Promise.all(clients.map(client => new Promise(resolve => client.onConnect(resolve))));
    const src = lane.sender + '.' + publicKey;
    const prefixes = keys.map(key => key ? key + '.' : '');
    const sources = prefixes.map(prefix => prefix + src);
    const received = [], writes = [], pending = [];
    for (const [i, client] of clients.entries()) {
      assert.equal(client.addr, prefixes[i] + lane.recipient + '.' + publicKeyB);
      client.ws = { send: bytes => writes.push({ i, bytes }), close() {} };
      // MultiClient starts ACKs and replies without awaiting them. Join the actual sends.
      for (const method of ['_sendACK', 'send']) {
        const send = client[method].bind(client);
        client[method] = (...args) => {
          const task = send(...args);
          pending.push(task);
          return task;
        };
      }
    }
    async function checkReplies(id, expectAck) {
      await Promise.all(pending.splice(0));
      const ackClients = [];
      for (const { i, bytes } of writes.splice(0)) {
        const packet = pb.messages.ClientMessage.deserializeBinary(bytes);
        assert.equal(packet.getMessageType(), pb.messages.ClientMessageType.OUTBOUND_MESSAGE);
        const out = pb.messages.OutboundMessage.deserializeBinary(packet.getMessage_asU8());
        assert.deepEqual(out.getDestsList(), [sources[i]]);
        const payloads = out.getPayloadsList_asU8();
        assert.equal(payloads.length, 1);
        const envelope = pb.payloads.Message.deserializeBinary(payloads[0]);
        assert.equal(envelope.getEncrypted(), true);
        const clear = await sender.decrypt(envelope.getPayload_asU8(), envelope.getNonce_asU8(), publicKeyB);
        const reply = pb.payloads.Payload.deserializeBinary(clear);
        assert.equal(reply.getType(), pb.payloads.PayloadType.ACK);
        assert.deepEqual(Buffer.from(reply.getReplyToId_asU8()), id);
        assert.equal(reply.getData_asU8().length, 0);
        ackClients.push(i);
      }
      assert.deepEqual(ackClients.sort(), expectAck ? clients.map((_, i) => i) : []);
      return ackClients.length;
    }
    if (mode === 'saturation') {
      await checkSaturation(mc, lane, index, src, checkReplies);
      return;
    }
    mc.onMessage(msg => { received.push(msg); }); // No application reply.

    for (const noReply of [false, true]) {
      const id = Buffer.alloc(8);
      id.writeUInt32BE(index * 2 + Number(noReply) + 1, 4);
      const frames = await Promise.all(sources.map(source => inbound(source, id, Buffer.from(lane.hex, 'hex'), noReply)));
      for (const duplicate of overlap ? [false] : [false, true]) {
        if (overlap) await overlapCopies(clients, frames, sources, id, lane.hex, noReply);
        else assert.equal(await clients[0]._handleMsg(frames[0]), true);
        const acks = await checkReplies(id, !noReply && !duplicate);
        assert.equal(received.length, duplicate ? 0 : 1);
        if (!duplicate) checkMessage(received.shift(), src, id, lane.hex, noReply);
        if (!duplicate) console.log('Node', lane.channel, { overlap, noReply, acks, unexpected: 0 });
      }
    }
  } finally {
    await mc.close();
  }
}

async function check() {
  assert.deepEqual(lanes.map(lane => lane.channel), ['control', 'media', 'bulk']);
  for (const mode of ['sequential', 'overlapping', 'saturation']) {
    for (const [index, lane] of lanes.entries()) await checkLane(lane, index, mode);
    if (mode !== 'saturation') console.log('Node', mode, '12 inputs, 6 exact deliveries, no duplicate ACKs per client.');
  }
}

check().catch(error => {
  console.error('Offline Node SDK receive check failed:', error.code || error.name);
  process.exitCode = 1;
});
