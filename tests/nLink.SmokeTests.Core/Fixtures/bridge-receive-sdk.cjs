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

exports.MultiClient = class extends EventEmitter {
  constructor({ identifier }) { super(); this.addr = identifier + '.fixture'; }
  onConnect(handler) { setImmediate(handler); }
  onMessage(handler) { this.receive = handler; }
  subscribe(topic) {
    this.receive({ src: 'sender.fixture', topic, data: Buffer.from([0, 10, 13, 128, 255]) });
  }
  send(destination, data) {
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
  close() {}
};
