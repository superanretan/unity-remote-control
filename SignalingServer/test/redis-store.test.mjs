// RedisStore pub/sub wiring without a Redis server: the connections are fakes whose SUBSCRIBE answers are scripted.

import { test } from "node:test";
import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import { RedisStore, reconnectDelay } from "../src/store/redis.js";
import { sleep } from "./helpers.mjs";

// Stand-in for one ioredis connection. PUBLISH reaches every fake subscribed to the channel, like Redis pub/sub.
class FakeRedis extends EventEmitter {
  constructor(bus, subscribeOutcomes) {
    super();
    this.bus = bus;
    this.subscribeOutcomes = subscribeOutcomes;
    this.channels = new Set();
    this.subscribeCalls = 0;
    bus.add(this);
  }

  defineCommand() {}
  async ping() { return "PONG"; }
  async quit() {}

  async subscribe(channel) {
    this.subscribeCalls++;
    const outcome = this.subscribeOutcomes.shift() ?? "ok";
    if (outcome !== "ok") throw new Error(outcome);
    this.channels.add(channel);
    return this.channels.size;
  }

  async publish(channel, payload) {
    for (const c of this.bus) if (c.channels.has(channel)) setImmediate(() => c.emit("message", channel, payload));
    return 1;
  }
}

function makeStore(subscribeOutcomes) {
  const bus = new Set();
  const clients = [];
  const store = new RedisStore("redis://fake", {
    log: () => {},
    // The constructor builds the command connection first, then the subscriber.
    createClient: () => { const c = new FakeRedis(bus, clients.length === 0 ? [] : subscribeOutcomes); clients.push(c); return c; },
  });
  return { store, sub: clients[1] };
}

test("a lost first SUBSCRIBE leaves the store deaf only until resubscribe() succeeds", async () => {
  const { store, sub } = makeStore(["Reached the max retries per request limit (which is 2)"]);
  const events = [];
  store.subscribe((ev) => events.push(ev));
  await sleep(10);

  await store.publish({ t: "wake", room: "r", id: "before" });
  await sleep(10);
  assert.deepEqual(events, [], "nothing arrives while the channel is not subscribed");

  await store.resubscribe();
  await store.publish({ t: "wake", room: "r", id: "after" });
  await sleep(10);
  assert.deepEqual(events.map(e => e.id), ["after"]);
  assert.equal(sub.subscribeCalls, 2);
});

test("ready() retries a SUBSCRIBE that failed before instead of replaying the old rejection", async () => {
  const { store, sub } = makeStore(["connect ETIMEDOUT"]);
  await sleep(10);
  await store.ready();
  assert.equal(sub.subscribeCalls, 2);
  assert.ok(sub.channels.size === 1);
});

test("concurrent resubscribe() calls share one SUBSCRIBE", async () => {
  const { store, sub } = makeStore([]);
  await sleep(10);
  const before = sub.subscribeCalls;
  await Promise.all([store.resubscribe(), store.resubscribe(), store.ready()]);
  assert.equal(sub.subscribeCalls, before + 1);
});

test("reconnect back-off: real failures grow it to 5 s, an attempt that sat frozen retries at once", () => {
  assert.deepEqual([1, 2, 3, 4, 9].map(t => reconnectDelay(t, 10000)), [1000, 2000, 4000, 5000, 5000]);
  assert.equal(reconnectDelay(9, 8 * 60 * 1000), 50, "an 8 min connect attempt was frozen, not refused");
});

test("each connection times its own attempt from its connecting event", () => {
  let clock = 1_000_000;
  const opts = [];
  const clients = [];
  new RedisStore("redis://fake", {
    log: () => {},
    now: () => clock,
    createClient: (_u, o) => {
      opts.push(o);
      const c = new FakeRedis(new Set(), []);
      clients.push(c);
      return c;
    },
  });
  const [cmdOpts, subOpts] = opts;
  assert.equal(subOpts.commandTimeout, 5000);
  assert.equal(cmdOpts.commandTimeout, undefined);

  clients[0].emit("connecting");
  clients[1].emit("connecting");
  clock += 9000;                                   // cmd: a real connect timeout
  assert.equal(cmdOpts.retryStrategy(5), 5000);

  clock += 7 * 60 * 1000;                          // instance frozen, then thawed: both attempts fail now
  assert.equal(cmdOpts.retryStrategy(6), 50);
  assert.equal(subOpts.retryStrategy(6), 50);

  clients[0].emit("connecting");                  // the retry itself is timed afresh
  clock += 2000;
  assert.equal(cmdOpts.retryStrategy(7), 5000);
  assert.equal(subOpts.retryStrategy(7), 50, "sub has not started a new attempt yet");

  clients[1].emit("connecting");
  clients[1].emit("ready");
  clock += 30 * 60 * 1000;                         // a connection that was up for 30 min drops: normal back-off
  assert.equal(subOpts.retryStrategy(1), 1000);
});
