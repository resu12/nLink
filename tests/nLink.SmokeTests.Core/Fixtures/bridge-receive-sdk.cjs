// Preloaded only by the stdio contract test. Bind require('nkn-sdk') to this file
// even if a real SDK is installed. Never construct a network client.
const { registerHooks } = require('node:module');
const { EventEmitter } = require('node:events');
const { pathToFileURL } = require('node:url');
registerHooks({
  resolve(name, context, next) {
    return name === 'nkn-sdk'
      ? { url: pathToFileURL(__filename).href, shortCircuit: true }
      : next(name, context);
  }
});

// The bridge constructs control, media, then bulk for each connection.
// Only the control/media pair shares a gate, even when identifiers are reused.
let nextLane = 0;
let nextMediaGate;
exports.MultiClient = class extends EventEmitter {
  constructor({ identifier }) {
    super();
    this.addr = identifier + '.fixture';
    if (nextLane === 0) this.releaseGate = nextMediaGate = {};
    if (nextLane === 1) {
      this.holdGate = nextMediaGate;
      nextMediaGate = undefined;
    }
    nextLane = (nextLane + 1) % 3;
  }
  onConnect(handler) { setImmediate(() => { if (!this.closed) handler(); }); }
  onMessage(handler) { this.receive = handler; }
  subscribe(topic) {
    this.receive({ src: 'sender.fixture', topic, data: Buffer.from([0, 10, 13, 128, 255]) });
  }
  send(destination, data) {
    if (this.closed) throw new Error('fixture lane closed');
    if (destination === 'hold-media.fixture') {
      if (!this.holdGate || this.holdGate.pending) throw new Error('media gate unavailable');
      return new Promise((resolve, reject) => {
        this.holdGate.pending = {
          release: () => { this.receive({ src: destination, data }); resolve(); },
          reject
        };
        this.receive({ src: 'entered-media.fixture', data });
      });
    }
    if (destination === 'release-media.fixture') {
      const held = this.releaseGate?.pending;
      if (!held) throw new Error('media gate not occupied');
      this.releaseGate.pending = undefined;
      held.release();
      return;
    }
    if (destination === 'disconnect.fixture' || destination === 'close.fixture') {
      this.emit(destination === 'close.fixture' ? 'close' : 'disconnect');
      return;
    }
    if (destination === 'topic-loopback.fixture') {
      this.receive({ src: destination, topic: 'ver=4;b=123', data });
      return;
    }
    if (destination !== 'loopback.fixture') throw new Error('offline fixture has no outbound peer');
    this.receive({ src: destination, data });
  }
  close() {
    this.closed = true;
    const held = this.holdGate?.pending;
    if (held) {
      this.holdGate.pending = undefined;
      held.reject(new Error('fixture media lane closed'));
    }
  }
};
