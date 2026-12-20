'use strict';

const assert = require('node:assert/strict');
const { createRequire } = require('node:module');
const bridge = require('node:path').resolve(__dirname, '../../../nkn-bridge/index.js');
const { publicKey, publicKeyB } = require('./vectors.json');
const sends = require('./send-vectors.json');
const seed = Buffer.from(Array.from({ length: 32 }, (_, i) => i));

if (require.main !== module) {
  // Child preload. Keep MultiClient.send, Client.send and packet construction real.
  require('node:net').Socket.prototype.connect = () => { throw new Error('Offline send test'); };
  const load = createRequire(bridge);
  const sdk = createRequire(load.resolve('nkn-sdk'));
  assert.equal(sdk('../package.json').version, '1.3.6');
  const { Client } = load('nkn-sdk');
  const { Key, pb } = sdk('./common');
  const receiver = new Key(Buffer.from(seed.map(i => i + 32)).toString('hex'));
  assert.equal(receiver.publicKey, publicKeyB);

  Client.prototype._connect = function () {
    // Only the original client is online, so no subclient prefixes or fanout.
    const expected = sends.find(v => v.sender === this.identifier);
    if (!expected) return;
    assert.equal(this.addr, expected.sender + '.' + publicKey);
    this.node = { pubkey: publicKeyB };
    const packets = [];
    this.ws = { send: bytes => packets.push(bytes), close() {} };
    this.responseManager.add = () => assert.fail('Unexpected reply waiter');
    this.send = async (dest, data, options) => {
      assert.equal(options.noReply, true);
      assert.equal(await Client.prototype.send.call(this, dest, data, options), null);
      assert.equal(packets.length, 1);
      const frame = pb.messages.ClientMessage.deserializeBinary(packets.shift());
      assert.equal(frame.getMessageType(), pb.messages.ClientMessageType.OUTBOUND_MESSAGE);
      const outbound = pb.messages.OutboundMessage.deserializeBinary(frame.getMessage_asU8());
      assert.deepEqual(outbound.getDestsList(), [expected.recipient + '.' + publicKeyB]);
      const payloads = outbound.getPayloadsList_asU8();
      assert.equal(payloads.length, 1);
      const envelope = pb.payloads.Message.deserializeBinary(payloads[0]);
      assert.equal(envelope.getEncrypted(), true);
      const clear = await receiver.decrypt(envelope.getPayload_asU8(), envelope.getNonce_asU8(), publicKey);
      const payload = pb.payloads.Payload.deserializeBinary(clear);
      assert.equal(payload.getType(), pb.payloads.PayloadType.BINARY);
      assert.equal(Buffer.from(payload.getData_asU8()).toString('hex'), expected.hex);
      // The serialized flag is separate from the sender's noReply option.
      process.send({ channel: expected.channel, wireNoReply: payload.getNoReply(),
        messageId: Buffer.from(payload.getMessageId_asU8()).toString('hex') });
      return null;
    };
    setImmediate(() => {
      this.isReady = true;
      for (const ready of this.eventListeners.connect) ready();
    });
  };
} else {
  check().catch(() => {
    // Do not dump command input, key material or child diagnostics.
    console.error('Offline Node SDK send check failed.');
    process.exitCode = 1;
  });
}

function controlFrame() {
  const control = sends.find(v => v.channel === 'control');
  const destination = Buffer.from(control.recipient + '.' + publicKeyB);
  const data = Buffer.from(control.hex, 'hex');
  const header = Buffer.alloc(16);
  header[1] = 2; // Protocol v2, send, control (lane zero).
  header[2] = 1;
  header.writeUInt16LE(destination.length, 6);
  header.writeUInt32LE(data.length, 10);
  return Buffer.concat([header, destination, data]);
}

async function check() {
  const controlRetry = process.argv.includes('--control-retry');
  const { spawn } = require('node:child_process');
  const { once } = require('node:events');
  const { createInterface } = require('node:readline');
  const child = spawn(process.execPath, ['--require', __filename, bridge], {
    env: { ...process.env, NLINK_BRIDGE_FAKE_NKN_RUNTIME: '0' },
    stdio: ['pipe', 'pipe', 'pipe', 'ipc'], timeout: 20000, windowsHide: true
  });
  const exit = once(child, 'close');
  const lines = createInterface({ input: child.stdout });
  const packets = [], acks = [];
  child.on('message', record => {
    packets.push(record);
    // Binary sends have no JSON ACK. Wait for both decrypted SDK packets.
    if (controlRetry && packets.length === 2) child.stdin.end('{"cmd":"shutdown"}\n');
  });
  let diagnostics = '';
  child.stderr.setEncoding('utf8').on('data', chunk => { diagnostics += chunk; });
  const write = cmd => child.stdin.write(JSON.stringify(cmd) + '\n');
  try {
    write({ cmd: 'connect', id: 'connect', identifier: 'peer', seedHex: seed.toString('hex'), numSubClients: 1 });
    for await (const line of lines) {
      assert.ok(!line.includes(seed.toString('hex')));
      const r = JSON.parse(line);
      assert.notEqual(r.event, 'error');
      if (r.event === 'ready') {
        if (controlRetry) {
          const frame = controlFrame();
          child.stdin.write(Buffer.concat([frame, frame]));
          continue;
        }
        for (const v of sends) {
          write({ cmd: 'send', id: v.channel, channel: v.channel, destination: v.recipient + '.' + publicKeyB,
            payloadBase64: Buffer.from(v.hex, 'hex').toString('base64') });
        }
      } else if (r.event === 'ok' && r.cmd === 'send') {
        acks.push(r.id);
        if (acks.length === 3) child.stdin.end('{"cmd":"shutdown"}\n');
      }
    }
    assert.equal((await exit)[0], 0);
    assert.ok(!diagnostics.includes(seed.toString('hex')));
    if (controlRetry) {
      assert.deepEqual(acks, []);
      assert.deepEqual(packets.map(p => p.channel), ['control', 'control']);
      assert.deepEqual(packets.map(p => p.wireNoReply), [false, false]);
      for (const packet of packets) assert.match(packet.messageId, /^[0-9a-f]{16}$/);
      assert.notEqual(packets[0].messageId, packets[1].messageId);
      console.log('Node: identical binary control frames, two distinct SDK IDs, encrypted, exact destination and bytes, noReply=true, no waiters; wire NoReply=false/false');
      return;
    }
    const channels = ['control', 'media', 'bulk'];
    assert.deepEqual(acks, channels);
    assert.deepEqual(packets.map(p => p.channel), channels);
    const wireNoReply = packets.map(p => p.wireNoReply);
    assert.deepEqual(wireNoReply, [false, false, false]);
    console.log('Node: control/media/bulk encrypted, exact destinations and bytes, noReply=true, no waiters; wire NoReply=' +
      wireNoReply.join('/'));
  } finally {
    child.stdin.destroy();
  }
}
