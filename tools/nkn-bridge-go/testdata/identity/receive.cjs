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

// No dial. The original client is the only one available to ACK.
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

async function checkLane(lane, index) {
  const mc = new MultiClient({ identifier: lane.recipient, seed: seed.map(i => i + 32).toString('hex'),
    originalClient: true, numSubClients: 0, tls: false });
  try {
    await new Promise(resolve => mc.onConnect(resolve));
    const client = mc.defaultClient;
    assert.equal(client.addr, lane.recipient + '.' + publicKeyB);
    const src = lane.sender + '.' + publicKey;
    const received = [], writes = [], pending = [];
    client.ws = { send: bytes => writes.push(bytes), close() {} };
    // MultiClient starts ACKs and replies without awaiting them. Join the actual sends.
    for (const method of ['_sendACK', 'send']) {
      const send = client[method].bind(client);
      client[method] = (...args) => {
        const task = send(...args);
        pending.push(task);
        return task;
      };
    }
    mc.onMessage(msg => { received.push(msg); }); // No application reply.

    for (const noReply of [false, true]) {
      const id = Buffer.alloc(8);
      id.writeUInt32BE(index * 2 + Number(noReply) + 1, 4);
      const frame = await inbound(src, id, Buffer.from(lane.hex, 'hex'), noReply);
      for (const duplicate of [false, true]) {
        assert.equal(await client._handleMsg(frame), true);
        await Promise.all(pending.splice(0));
        assert.equal(received.length, duplicate ? 0 : 1);
        if (!duplicate) {
          const msg = received.shift();
          assert.equal(msg.isEncrypted, true);
          assert.equal(msg.noReply, noReply);
          assert.equal(msg.src, src);
          assert.deepEqual(Buffer.from(msg.messageId), id);
          assert.equal(msg.payloadType, pb.payloads.PayloadType.BINARY);
          assert.equal(Buffer.from(msg.payload).toString('hex'), lane.hex);
        }

        let acks = 0, unexpected = 0;
        for (const bytes of writes.splice(0)) {
          const packet = pb.messages.ClientMessage.deserializeBinary(bytes);
          assert.equal(packet.getMessageType(), pb.messages.ClientMessageType.OUTBOUND_MESSAGE);
          const out = pb.messages.OutboundMessage.deserializeBinary(packet.getMessage_asU8());
          assert.deepEqual(out.getDestsList(), [src]);
          const payloads = out.getPayloadsList_asU8();
          assert.equal(payloads.length, 1);
          const envelope = pb.payloads.Message.deserializeBinary(payloads[0]);
          assert.equal(envelope.getEncrypted(), true);
          const clear = await sender.decrypt(envelope.getPayload_asU8(), envelope.getNonce_asU8(), publicKeyB);
          const reply = pb.payloads.Payload.deserializeBinary(clear);
          if (reply.getType() === pb.payloads.PayloadType.ACK &&
              id.equals(reply.getReplyToId_asU8()) && !reply.getData_asU8().length) acks++;
          else unexpected++;
        }
        assert.equal(acks, noReply || duplicate ? 0 : 1);
        assert.equal(unexpected, 0);
        if (!duplicate) console.log('Node', lane.channel, { noReply, acks, unexpected });
      }
    }
  } finally {
    await mc.close();
  }
}

async function check() {
  assert.deepEqual(lanes.map(lane => lane.channel), ['control', 'media', 'bulk']);
  for (const [index, lane] of lanes.entries()) await checkLane(lane, index);
  console.log('Node: 12 inputs, 6 exact deliveries, no duplicate deliveries or duplicate ACKs.');
}

check().catch(error => {
  console.error('Offline Node SDK receive check failed:', error.code || error.name);
  process.exitCode = 1;
});
