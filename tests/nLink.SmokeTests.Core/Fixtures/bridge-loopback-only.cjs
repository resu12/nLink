'use strict';

// Preload for the real Node bridge, not an SDK replacement. Discovery and
// WebSocket traffic must go to the same test listener, never a public seed.
const assert = require('node:assert/strict');
const { Socket } = require('node:net');
const { createRequire } = require('node:module');
const rpc = new URL(process.env.NLINK_TEST_LOOPBACK_RPC);
assert.equal(rpc.protocol, 'http:');
assert.ok(['127.0.0.1', '[::1]'].includes(rpc.hostname) && rpc.port);
const host = rpc.hostname === '[::1]' ? '::1' : rpc.hostname;
const connect = Socket.prototype.connect;
Socket.prototype.connect = function (...args) {
  const options = Array.isArray(args[0]) ? args[0][0] : args[0];
  if (!options || options.path || options.host !== host || String(options.port) !== rpc.port) {
    throw new Error('Rejected non-fixture connection');
  }
  return connect.apply(this, args);
};

const load = createRequire(process.argv[1]);
assert.equal(process.versions.node, '24.13.1');
assert.equal(createRequire(load.resolve('nkn-sdk'))('../package.json').version, '1.3.6');
