// Preloaded only by the stdio contract test. Bind require('nkn-sdk') to this file
// even if a real SDK is installed. Never construct a network client.
const { registerHooks } = require('node:module');
const { EventEmitter } = require('node:events');
const { pathToFileURL } = require('node:url');
// The bridge owns its timers. Only the summary-clock transcripts also advance sampling intervals.
const clockMode = process.env.NLINK_FIXTURE_RETRY_CLOCK;
const delayBulkReady = process.env.NLINK_FIXTURE_DELAY_BULK_READY === '1';
const tlsOnlyRpc = process.env.NLINK_FIXTURE_TLS_ONLY_RPC;
const unreadyRpc = process.env.NLINK_FIXTURE_UNREADY_RPC;
const reconnectRpc = process.env.NLINK_FIXTURE_RECONNECT_RPC;
const retryClock = ['1', 'summary'].includes(clockMode) ? require('node:test').mock.timers : null;
retryClock?.enable({ apis: clockMode === 'summary'
  ? ['Date', 'setTimeout', 'setInterval'] : ['Date', 'setTimeout'], now: Date.now() });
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
let bootstrapClients = 0;
let nextGates;
// Opt-in SDK-entry witness, shared across the old and replacement fixture clients.
const controlEntries = process.env.NLINK_FIXTURE_TRACE_CONTROL_SENDS === '1' ? [] : null;
const rejectAllSubclients = new Set(['rr-reject-all.fixture', 'rr-fanout-refused.fixture', 'rr-fanout-not-ready-once.fixture']);
exports.MultiClient = class extends EventEmitter {
  constructor({ identifier, rpcServerAddr, seedRPCServerAddr, tls }) {
    super();
    if (reconnectRpc) {
      // Old plain, replacement plain, then only the replacement may try TLS.
      const attempt = Math.floor(bootstrapClients++ / 3);
      const peer = attempt === 0 ? 'original' : 'replacement';
      if (attempt > 2 || identifier !== peer + ['', '-media', '-bulk'][nextLane] ||
          rpcServerAddr !== reconnectRpc || seedRPCServerAddr !== reconnectRpc || tls !== (attempt === 2))
        throw new Error('Unexpected fixture reconnect bootstrap');
      this.withholdReady = !tls;
    } else if (tlsOnlyRpc || unreadyRpc) {
      // Three clients per attempt: A plain, A TLS, then (only if A stays unready) B plain.
      const attempt = Math.floor(bootstrapClients++ / 3);
      const expectedRpc = attempt === 2 ? 'https://rpc-b.test' : (unreadyRpc || tlsOnlyRpc);
      if (attempt > (unreadyRpc ? 2 : 1) || rpcServerAddr !== expectedRpc ||
          seedRPCServerAddr !== expectedRpc || tls !== (attempt === 1))
        throw new Error('Unexpected fixture RPC bootstrap');
      this.withholdReady = unreadyRpc ? rpcServerAddr === unreadyRpc : !tls;
    }
    this.addr = identifier + '.fixture';
    if (identifier === 'no-unsubscribe-fixture') this.unsubscribe = undefined;
    if (nextLane === 0) {
      this.releaseGates = nextGates = { control: new Map(), media: new Map(), bulk: new Map() };
      this.holdGate = nextGates.control;
    } else {
      this.lane = nextLane === 1 ? 'media' : 'bulk';
      this.holdGate = nextGates[this.lane];
      if (this.lane === 'media') this.controlGate = nextGates.control;
      if (nextLane === 2) nextGates = undefined;
    }
    nextLane = (nextLane + 1) % 3;
    if (this.lane === 'bulk' && identifier === 'round-robin-fixture-bulk') {
      // Advertise readiness and record SDK arguments; the bridge chooses the ID.
      this.readyClientIDs = () => ['sub-2', '', 'sub-10'];
      this.sendWithClient = async (id, dst, data, ...options) => {
        // Record the SDK's opaque message ID as bytes, independent of Buffer's JSON shape.
        const recorded = options.map(o => o?.messageId === undefined ? o : {
          ...o, messageId: Buffer.isBuffer(o.messageId) ? o.messageId.toString('base64') : null
        });
        await this.receive({
          src: 'bulk-subclient-call.fixture',
          data: Buffer.from(JSON.stringify([id, dst, Buffer.isBuffer(data), data.toString('base64'), ...recorded]))
        });
        if (rejectAllSubclients.has(dst) || (dst === 'rr-reject-original.fixture' && id === ''))
          throw new Error('Fixture subclient refused.');
      };
    }
  }
  onConnect(handler) {
    if (this.withholdReady) return;
    const ready = () => { if (!this.closed) handler(); };
    if (delayBulkReady) setTimeout(ready, this.lane === 'bulk' ? 2500 : 0);
    else setImmediate(ready);
    if (process.env.NLINK_FIXTURE_HEALTH_DISCONNECTS === '1' && this.lane !== 'bulk') {
      const media = this.lane === 'media';
      setTimeout(() => { if (!this.closed) this.emit(media ? 'disconnect' : 'close'); }, media ? 1000 : 3000);
    }
  }
  onConnectFailed(handler) {
    if (!this.lane && process.env.NLINK_FIXTURE_HEALTH_SDK_ERRORS === '1')
      setTimeout(() => { if (!this.closed) handler(); }, 1000);
  }
  onWsError(handler) {
    if (this.lane && process.env.NLINK_FIXTURE_HEALTH_SDK_ERRORS === '1')
      setTimeout(() => { if (!this.closed) handler(new Error('offline fixture')); }, 1000);
  }
  onMessage(handler) {
    this.receive = handler;
    if (process.env.NLINK_FIXTURE_INJECT_HEALTH_RECEIVES === '1') {
      const payloads = { control: [[0, 255]], media: [[1], [2, 3]], bulk: [[4], [5], [6, 7, 8]] };
      setImmediate(() => {
        if (!this.closed) for (const bytes of payloads[this.lane ?? 'control'])
          handler({ src: 'health-receive.fixture', data: Buffer.from(bytes) });
      });
    } else if (process.env.NLINK_FIXTURE_INJECT_HEALTH_RECEIVES === 'ages') {
      const times = { control: [500, 3000], media: [1500], bulk: [2500] };
      for (const ms of times[this.lane ?? 'control'])
        setTimeout(() => { if (!this.closed) handler({ src: 'health-age.fixture', data: Buffer.from([1]) }); }, ms);
    }
  }
  subscribe(topic) {
    if (clockMode === 'summary' && topic === 'tick-health-window.fixture') {
      if (tlsOnlyRpc || unreadyRpc || reconnectRpc) {
        // Let the bridge's async fallback finish between the timeout and the next sample.
        return (async () => {
          for (let elapsed = 0; elapsed < 2000; elapsed += 500) {
            retryClock.tick(500);
            await new Promise(resolve => setImmediate(resolve));
          }
        })();
      }
      // Step to each scheduled callback, so Date.now() is its arrival time, not the window end.
      const step = delayBulkReady || process.env.NLINK_FIXTURE_INJECT_HEALTH_RECEIVES === 'ages' ? 500 : 2000;
      for (let elapsed = 0; elapsed < 2000; elapsed += step) retryClock.tick(step);
      return;
    }
    this.receive({ src: 'sender.fixture', topic, data: Buffer.from([0, 10, 13, 128, 255]) });
  }
  async unsubscribe(...args) {
    const data = Buffer.from(JSON.stringify(args));
    this.receive({ src: 'unsubscribe-enter.fixture', data });
    await new Promise(resolve => setImmediate(resolve));
    const failure = args[0].startsWith('reject:') ? args[0].slice('reject:'.length) : null;
    this.receive({ src: failure ? 'unsubscribe-reject.fixture' : 'unsubscribe-return.fixture', data });
    if (failure) throw new Error(failure);
  }
  async publish(topic, payload, ...options) {
    const data = Buffer.from(JSON.stringify([topic, Buffer.isBuffer(payload), ...options]));
    this.receive({ src: 'publish-enter.fixture', data });
    await new Promise(resolve => setImmediate(resolve));
    const reject = topic === 'publish-reject.fixture';
    this.receive({ src: reject ? 'publish-reject.fixture' : 'publish-return.fixture', data: payload });
    if (reject) throw new Error('Fixture publish refused.');
  }
  send(destination, data, ...options) {
    if (controlEntries && !this.lane) controlEntries.push(destination);
    if (this.closed) throw new Error('fixture lane closed');
    if (controlEntries && this.lane === 'media' && destination === 'read-control-entries.fixture') {
      this.receive({ src: destination, data: Buffer.from(JSON.stringify(controlEntries)) });
      return;
    }
    if (this.readyClientIDs && (rejectAllSubclients.has(destination) || destination === 'rr-reject-original.fixture')) {
      const observed = this.receive({
        src: 'bulk-fanout-call.fixture',
        data: Buffer.from(JSON.stringify([destination, Buffer.isBuffer(data), data.toString('base64'), ...options]))
      });
      const refused = destination === 'rr-fanout-refused.fixture';
      const firstNotReady = destination === 'rr-fanout-not-ready-once.fixture' && !this.fanoutNotReadyAttempted;
      if (refused || firstNotReady) {
        if (this.holdGate.has('bulk-fanout')) throw new Error('fanout gate already occupied');
        if (firstNotReady) this.fanoutNotReadyAttempted = true;
        return new Promise((_, reject) => {
          this.holdGate.set('bulk-fanout', {
            release: () => reject(new Error(refused ? 'Fixture fanout refused.' : 'Client not ready.')),
            reject
          });
        });
      }
      return observed;
    }
    if (destination === 'json-send.fixture' || destination === 'json-send-reject.fixture') {
      const args = Buffer.from(JSON.stringify([destination, Buffer.isBuffer(data), ...options]));
      this.receive({ src: 'json-send-enter.fixture', data: args });
      return new Promise(resolve => setImmediate(resolve)).then(() => {
        const reject = destination === 'json-send-reject.fixture';
        this.receive({ src: reject ? 'json-send-rejected.fixture' : 'json-send-return.fixture', data });
        if (reject) throw new Error('Fixture send refused.');
      });
    }
    // A key identifies a synthetic send, not a scheduler slot. All four named
    // bulk sends can enter the SDK; the real bridge decides which ones may start.
    const gateCommand = /^(hold|release)-(control|media|bulk(?:-[1-4])?)\.fixture$/.exec(destination);
    const rejectKey = /^not-ready-(bulk-[12])\.fixture$/.exec(destination)?.[1];
    if (this.releaseGates && rejectKey) {
      const held = this.releaseGates.bulk.get(rejectKey);
      if (!held) throw new Error('bulk gate not occupied');
      this.releaseGates.bulk.delete(rejectKey);
      held.reject(new Error('Client not ready.'));
      return;
    }
    if (this.releaseGates && retryClock && destination === 'tick-retry-clock.fixture') {
      retryClock.tick(data[0]);
      this.receive({ src: destination, data });
      return;
    }
    if (this.lane === 'media' && retryClock && destination === 'tick-control-clock.fixture') {
      retryClock.tick(data.readUInt16LE());
      this.receive({ src: destination, data });
      return;
    }
    const key = destination === 'release-bulk-fanout.fixture' ? 'bulk-fanout' : gateCommand?.[2];
    const lane = key === 'control' || key === 'media' ? key : 'bulk';
    if (gateCommand?.[1] === 'hold') {
      if ((this.lane ?? 'control') !== lane || this.holdGate.has(key)) throw new Error('lane gate unavailable');
      return new Promise((resolve, reject) => {
        this.holdGate.set(key, {
          release: () => { this.receive({ src: destination, data }); resolve(); },
          reject
        });
        this.receive({ src: `entered-${key}.fixture`, data });
      });
    }
    if (gateCommand?.[1] === 'release' || key === 'bulk-fanout') {
      const gate = lane === 'control' ? this.controlGate : this.releaseGates?.[lane];
      const held = gate?.get(key);
      if (!held) throw new Error(`${lane} gate not occupied`);
      gate.delete(key);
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
    if (this.lane === 'bulk' && destination === 'transient-once.fixture') {
      if (!this.transientAttempted) {
        this.transientAttempted = true;
        this.receive({ src: 'attempted-transient.fixture', data });
        throw new Error('Client not ready.');
      }
      this.receive({ src: destination, data });
      return;
    }
    if (this.lane === 'bulk' && destination === 'transient-always.fixture') {
      this.receive({ src: 'attempted-exhaustion.fixture', data });
      throw new Error('Client not ready.');
    }
    if (this.lane === 'bulk' && destination === 'transient-sequence.fixture') {
      // SDK outcomes only: not-ready, not-ready, success, not-ready, success.
      this.sequenceEntries = (this.sequenceEntries ?? 0) + 1;
      if ([1, 2, 4].includes(this.sequenceEntries)) {
        this.receive({ src: 'attempted-transient.fixture', data });
        throw new Error('Client not ready.');
      }
      this.receive({ src: destination, data });
      return;
    }
    if (destination !== 'loopback.fixture') throw new Error('offline fixture has no outbound peer');
    this.receive({ src: destination, data });
  }
  close() {
    this.closed = true;
    // A rejected reconnect has no control client left to advance the summary clock via subscribe.
    if (clockMode === 'summary' && this.addr === 'tick-after-close.fixture')
      setImmediate(() => retryClock.tick(2000));
    if (this.holdGate) {
      for (const held of this.holdGate.values()) held.reject(new Error(`fixture ${this.lane} lane closed`));
      this.holdGate.clear();
    }
  }
};
