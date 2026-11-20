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
// Each connection's control lane releases its own independent media and bulk gates.
let nextLane = 0;
let nextGates;
exports.MultiClient = class extends EventEmitter {
  constructor({ identifier }) {
    super();
    this.addr = identifier + '.fixture';
    if (nextLane === 0) {
      this.releaseGates = nextGates = { media: {}, bulk: {} };
    } else {
      this.lane = nextLane === 1 ? 'media' : 'bulk';
      this.holdGate = nextGates[this.lane];
      if (nextLane === 2) nextGates = undefined;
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
    if (destination === 'hold-media.fixture' || destination === 'hold-bulk.fixture') {
      if (destination !== `hold-${this.lane}.fixture` || this.holdGate.pending) throw new Error('lane gate unavailable');
      return new Promise((resolve, reject) => {
        this.holdGate.pending = {
          release: () => { this.receive({ src: destination, data }); resolve(); },
          reject
        };
        this.receive({ src: `entered-${this.lane}.fixture`, data });
      });
    }
    if (destination === 'release-media.fixture' || destination === 'release-bulk.fixture') {
      const lane = destination === 'release-media.fixture' ? 'media' : 'bulk';
      const gate = this.releaseGates?.[lane];
      const held = gate?.pending;
      if (!held) throw new Error(`${lane} gate not occupied`);
      gate.pending = undefined;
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
      held.reject(new Error(`fixture ${this.lane} lane closed`));
    }
  }
};
