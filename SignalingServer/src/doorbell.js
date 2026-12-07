const DOORBELL_ROOM = "__doorbell";
const MISSED_TICKS = 2;   // one missed tick is normal after a frozen instance thaws
const FAST_DRAIN_MS = 1000;

// An instance that no longer hears its own pub/sub drains its mailboxes on a timer until it does (README: "doorbell").
export function createDoorbell({ instanceId, store, log, drainAll, onHeard }) {
  let state = "pending";
  let outstanding = false;
  let missed = 0;
  let fastDrainTimer = null;

  function stopFastDrain() {
    if (fastDrainTimer) { clearInterval(fastDrainTimer); fastDrainTimer = null; }
  }

  async function ring() {
    if (outstanding) missed++;
    if (state !== "degraded" && missed >= MISSED_TICKS) {
      state = "degraded";
      log(`[WARN] [doorbell] instance ${instanceId} does not hear its own pub/sub — draining mailboxes every ${FAST_DRAIN_MS} ms until it does`);
      fastDrainTimer = setInterval(drainAll, FAST_DRAIN_MS);
      if (typeof fastDrainTimer.unref === "function") fastDrainTimer.unref();
    }
    if (state === "degraded" && typeof store.resubscribe === "function") store.resubscribe().catch(() => {});
    outstanding = true;
    await store.publish({ t: "doorbell", room: DOORBELL_ROOM, instance: instanceId });
  }

  function onEvent(ev) {
    if (ev.instance !== instanceId) return;
    outstanding = false;
    missed = 0;
    const recovered = state === "degraded";
    state = "ok";
    if (recovered) {
      stopFastDrain();
      log(`[doorbell] instance ${instanceId} hears its pub/sub again`);
    }
    onHeard(recovered);
  }

  return { ring, onEvent, stop: stopFastDrain, get state() { return state; } };
}
