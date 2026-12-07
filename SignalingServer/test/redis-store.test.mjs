// RedisStore pub/sub wiring without a Redis server: the connections are fakes whose SUBSCRIBE answers are scripted.

import { test } from "node:test";
import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import { RedisStore } from "../src/store/redis.js";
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
