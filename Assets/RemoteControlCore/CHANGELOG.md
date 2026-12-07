# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.3.4] - 2026-12-07

### Fixed
- **No picture at all with a stream larger than 1280x720** (host log `[WebRTC lib] … H264 encode failed with
  code: -12902`). Browsers offer H.264 level 3.1 and VideoToolbox refuses bigger frames at that level; until
  2.3.3 the stream only ran while WebRTC kept the resolution below that and froze at the first step above it.
  The encoder is now created with the level the configured size and rate need
  (`[Video] H.264 level raised from 31 to 40 for 1920x1080 @ 15 fps.`).

## [2.3.3] - 2026-12-07

### Fixed
- **The picture froze while the session stayed up** (`nothing arrives from the headset` in the browser,
  usually seconds after the receiver reported a resolution change). Two things made the hardware encoder
  reconfigure mid-session until it stopped producing frames:
  - The source was told to output the configured size (1920x1080) while Unity pushes frames snapped to a
    multiple of 16 (1920x1072). WebRTC then cropped and rescaled every frame on the CPU. The output format
    now follows the size of the frames actually pushed.
  - No degradation preference was set, so WebRTC stepped the resolution down and up with the bitrate
    estimate. The sender now uses `maintain-resolution`: under load it lowers the frame rate instead.

### Added
- Host log `[Video] encoding WxH <encoder> (limited by …)` whenever the encoded size or encoder changes.
- An encoder watch: when frames are fed but none is encoded for 4 s the host logs it and restarts the
  encoder (`[Video] frames are fed but none was encoded …`, then `[Video] the encoder produces frames again.`).
- WebRTC's own warnings about the encoder reach the host log as `[WebRTC lib] …` (at most 6 lines per 10 s).

## [2.3.2] - 2026-12-04

### Fixed
- **A healthy session is no longer ended by its surroundings.** Three things could tear down a WebRTC session
  whose peer link was fine:
  - The browser closed the peer the moment `connectionState` became `disconnected`, which is a transient
    state (lost packets, a Wi-Fi roam) that ICE usually leaves again within seconds. It now waits 15 s for
    `connected` and only gives up at once on `failed` / `closed`. The host's `Disconnected Grace` default
    goes from 5 s to 15 s to match (a value already serialized in a scene or prefab keeps its old number).
  - The server's `host-timeout` (host heartbeat lapsed: main loop busy with a scene load, signaling gap)
    and `controller-gone` (pairing lease lapsed) ended sessions although the DataChannel was open. The
    controller now ignores `host-timeout` and the host ignores `controller-gone` while the DataChannel is
    open; a peer that is really gone fails ICE on its own.
  - A registration the server could not complete (`server-unavailable`, e.g. Redis reconnecting after a
    cold start) left the socket open and unregistered until Vercel's next forced close, up to 300 s:
    the host vanished from the list and its controller was told `host-timeout`. Both clients now drop
    such a socket and register again with back-off; the host also does so when no `registered` ack
    arrives within 10 s.
- `track.onunmute` no longer depends on the `<video>` element's `readyState`, which could leave the picture
  off for the rest of the session.

### Added
- The browser bridge logs to the browser console as well (`[WebGLRemote] …`), including the reason every
  peer was closed, restarts a `<video>` the browser paused, and reports a stalled picture once per stall:
  `[Video] no decoded frame for 3 s (…): nothing arrives from the headset` or
  `… bytes/s arrive but nothing decodes`, then `[Video] frames are back after N s`.

## [2.3.1] - 2026-09-28

### Fixed
- **A host that cannot answer no longer looks available.** `VisionProSignalingClient` heart-beats from a
  thread-pool task, so a headset whose player loop was paused (app in the background) or blocked (no frames
  rendered) stayed in the controller's list as `available` while its inbox was never dispatched; every
  `Connect` then timed out after 20 s. The heartbeat now pauses once `Update` has not run for
  `Main Loop Stall Seconds` (default 3), the server drops the entry after `deviceTimeout`, and the first
  heartbeat after the stall re-inserts it. A reconnect waits for the loop for the same reason.

## [2.3.0] - 2026-09-09

### Added
- **Host-owned lists.** `RemoteListPayload` / `RemoteListItem` (`Runtime/Core/`) carry a list the host
  pushes to the controller so both render the same rows. It travels as JSON inside `HostMessage.payload`,
  the same way `HostStateSnapshot` already does, because `JsonUtility` cannot nest. The DTO lives in the
  package rather than in either app on purpose: `JsonUtility` matches by field name, so two hand-copied
  copies that drift by one field lose that field silently, with no exception. Every item carries a stable
  `id` plus a `generation`, and `RemoteListSelectArgs` echoes that generation back on a click, which is
  what lets a host refuse a click made against a list it has already replaced instead of acting on
  whatever now sits in that position.
- **`HostStateRouter`** (`Runtime/Core/`) flattens the host's return channel into one stream. On connect
  the host does not replay individual `state` messages — it sends one `snapshot` holding every cached
  topic, so a controller that only handled `msg.IsState` displayed nothing until something changed on the
  host, which is indistinguishable from a broken link. The router caches every topic before fanning any
  of them out and raises `SnapshotApplied` once at the end, so a controller can apply a coherent view
  (list before selection) instead of reacting entry by entry. Capture state is surfaced separately, since
  "DataChannel open" is not "video flowing".
- **`RemoteListView`, `RemoteListRow`, `RemoteTabBar`, `RemoteListIconSet`** (`Runtime/UI/`) — the
  controller side of a host-owned list and tab bar, domain-agnostic and prefab-driven. The host stays
  authoritative: a click is a request, and the highlight follows the selection topic the host publishes
  back, never the local click. `RemoteListView` reuses row objects rather than destroying them, because
  `Destroy` is deferred to end-of-frame and fresh rows would otherwise share a layout group with the
  outgoing ones for a frame and visibly jump. Sprites are never transferred — `presentationKey` names
  which local sprite the controller should use.
- `ROSTER_SYNC.md` — how to wire a host-owned list end to end, on both the host and the controller.

### Changed
- **The host now warns about oversized outbound messages.** `_maxCommandBytes` only ever guarded inbound
  commands; outbound sends fail silently (the `.jslib` returns 0 and the browser reports nothing). The new
  `_maxOutboundWarnBytes` budget logs before that happens, and `SendSnapshot` logs the serialized snapshot
  size. This matters most for the snapshot, which re-escapes every cached `state` payload into a single
  message: topics that each fit comfortably can still overflow the replay together.

## [2.2.0] - 2026-09-08

### Removed
- **The ScreenCaptureKit backend.** It needed the Xcode 27 SDK, was never compiled into a shipped build
  (`EnableScreenCaptureKit` was always `false`), and its source selection — screens, applications, windows —
  has nothing to offer a fully immersive app, which is the case that actually broke. Keeping a beta-only,
  never-executed path that documents itself as a capture solution is how the ReplayKit assumption misled us
  in the first place. Gone: the native `VPRScreenCaptureKitSource`, the `VPR_ENABLE_SCREENCAPTUREKIT` /
  `VPR_HAS_SCK` plumbing, the `ScreenCaptureKit.framework` link in the Xcode post-processor, and
  `CaptureBackend.ScreenCaptureKit`. The enum value `2` is left as a gap, so a scene that still has it
  serialized falls through to ReplayKit exactly as it did before.

### Changed
- **`Auto` now resolves to `UnityCamera` when a `VisionCameraStreamer` is in the scene.** Leaving the backend
  on `Auto` in an immersive project produced a black stream and said nothing about it. The host logs which
  way it resolved. An explicitly chosen backend is never overridden.
- **The spectator stream is built to stay cheap.** The Vision Pro must not slow down for a preview, so: the
  camera is disabled and rendered on demand — only the frames that are actually streamed, at 15 fps a quarter
  of a 60 fps camera's work; it renders at the stream resolution so the encoder never rescales; HDR, MSAA,
  post-processing, the depth texture and shadows are all off (URP's knobs via reflection, so the package keeps
  no render-pipeline dependency); rendering goes through `RenderPipeline.SubmitRenderRequest` under an SRP
  because `Camera.Render()` is a legacy-pipeline call; one readback is in flight at a time and a late frame is
  dropped rather than queued; and the vertical flip moved into the row copy the native side makes anyway,
  which removed a second `RenderTexture` and a full-screen blit per frame.
- **`NetworkConfig` video defaults lowered to 960x540 @ 15 fps, 1200 kbit/s** and range-capped at
  1280x720 @ 30. Size, rate and bitrate all reach the encoder (`adaptOutputFormat`, `maxBitrateBps`,
  `maxFramerate`), and the streamer logs a note if the configured cost is heavy for the headset.
- `VisionCameraStreamer` copies an assigned `Source Camera`'s settings onto its own camera instead of taking
  that camera over, so nothing in the host scene changes behaviour when streaming starts.

## [2.1.0] - 2026-09-08

### Added
- **`UnityCamera` capture backend + `VisionCameraStreamer`.** The system capture APIs capture the
  app's *window*. A fully immersive Unity app renders through Compositor Services and never draws into that
  window, so the browser received a steady 21 fps of uniformly dark frames — measured end to end: the GL
  upload was proven correct (a pixel read back out of the Unity texture before the first upload was the
  magenta the app wrote, after it `rgba(37,37,37,255)`), the raw `<video>` overlay was equally black, and
  `webrtc-internals` reported 2446 frames decoded with zero loss. No amount of work downstream fixes a black
  source. The new backend skips the system capture: `VisionCameraStreamer` renders a spectator camera into a
  `RenderTexture`, reads it back with `AsyncGPUReadback` and pushes the pixels through the new
  `VPR_PushFrameBGRA` into a pooled IOSurface-backed `CVPixelBuffer`. By default the camera follows
  `Camera.main`, so the operator sees roughly what the wearer sees; assign `Source Camera` for a fixed view.
  It never touches the XR camera — a `targetTexture` there would break stereo rendering.
- **The ReplayKit path describes its first frame** (pixel format, size, plane count, mean luma). A mean near
  zero says the captured surface itself is black, which is one log line instead of an afternoon.

### Changed
- **The controller asks for H.264 first.** The offer comes from the browser, so the host's
  `preferredCodec` could never win: negotiation landed on VP8 and the Vision Pro encoded 720p in software
  (`libvpx`). `WebGLRemoteBridge` now reorders the video transceiver's codecs with `setCodecPreferences`.

## [2.0.3] - 2026-09-08

### Added
- **Video pipeline diagnostics.** With `texSubImage2D` accepted by the driver the WebGL controller still
  showed a flat grey quad, which is what an untouched `Texture2D` looks like — so the question moved from
  "why is the upload rejected" to "where does the frame actually go". `RemoteVideoView._diagnostics`
  (on by default) fills every freshly created texture with magenta, shows the raw `<video>` overlay, and
  reports once every two seconds which gate in `updateTexture` is dropping frames, including how many
  frames the browser has actually presented through `requestVideoFrameCallback`. The `.jslib` reads one
  pixel back out of `GL.textures[texId]` twice: before the first upload, where it must be the magenta
  Unity wrote (anything else proves `GetNativeTexturePtr` did not hand us that texture), and after the
  first upload, where it must be the frame. A build stamp is logged on init so a stale deployment is
  obvious. Set `_diagnostics` to false to silence all of it.

## [2.0.2] - 2026-09-08

### Fixed
- **The WebGL controller never showed a single video frame.** Unity's WebGL2 backend allocates `Texture2D`
  storage with `glTexStorage2D`, which makes the texture **immutable**, so the per-frame
  `gl.texImage2D(..., videoElement)` in `WebGLRemoteBridge.jslib` was rejected with
  `GL_INVALID_OPERATION: glTexImage2DRobustANGLE: Texture is immutable` — every upload, on every frame.
  The `RawImage` stayed black while the DataChannel worked perfectly, because commands never touch the
  texture path. Frames now go in through `texSubImage2D`, the only legal upload into immutable storage;
  the first frame of each texture is verified with `glGetError` and falls back to `texImage2D` if the
  storage turns out to be mutable (WebGL1).
- **Frames were uploaded against a stale resolution.** `texSubImage2D` requires the source video to match
  the texture exactly, and the visionOS encoder ramps 320x180 → 480x270 → 640x360 → 960x540 → 1280x720 over
  the first seconds of every session. `RemoteVideoView` now passes the allocated size down and the `.jslib`
  skips any frame whose resolution has already moved on, re-emitting `video-size` so the texture is
  reallocated first — the likely source of the one-off
  `GL_INVALID_VALUE: glCopySubTextureCHROMIUM: Offset overflows texture dimensions` as well.
- `RemoteVideoView` clears its cached native texture pointer before `Destroy()`ing the `Texture2D`, so an
  upload can never land in a recycled GL texture id, and the upload path restores the previous texture
  binding and `UNPACK_FLIP_Y_WEBGL` state even when it throws.

## [2.0.1] - 2026-09-08

### Fixed
- **visionOS Xcode wiring never ran.** `RemoteControlVisionOSPostProcessor` resolved the project through
  `PBXProject.GetPBXProjectPath()`, which hardcodes `Unity-iPhone.xcodeproj`; a visionOS build emits
  `Unity-VisionOS.xcodeproj`, so the post-processor logged a warning and returned — no LiveKitWebRTC package,
  no ReplayKit, no Info.plist keys. `WebRtcHostBridge.mm` then failed with `#error "No WebRTC framework found."`
  and a cascade of `Unknown type name 'RC_RTC'`. The project and the app target are now resolved by name with
  a `*.xcodeproj` fallback.
- **LiveKitWebRTC is a dynamic framework** — it is now linked from the app target as well, so Xcode embeds it
  into the `.app` instead of only into `UnityFramework`.
- **`WebRtcHostBridge.mm` did not compile against LiveKitWebRTC.** LiveKit prefixes enums and enum constants
  too (`RTC_OBJC_TYPE` → `LKRTC…`), so the bare `RTCPeerConnectionState`, `RTCSdpSemanticsUnifiedPlan`,
  `RTCDataChannelStateOpen`, `RTCVideoRotation_0`, … now all go through the `RC_RTC()` macro.
- **Signaling server could not be deployed to Vercel.** `package.json` had a `main` field pointing at `server.js`,
  so Vercel's Node detection treated the project as a server app and failed with
  `No entrypoint found in "/vercel/path0"` — `.vercelignore` deliberately withholds `server.js` so the functions in
  `api/` stay in charge. The field is gone and `vercel.json` now declares `"framework": null`.
- **`GET /api/health` returned 404 on Vercel.** The endpoint was implemented inside the shared `handleHttp`, which
  the local `server.js` serves for every path, but a Function only receives the path its file maps to. Added
  `api/health.js` and a `/health` rewrite, plus a test asserting that every path the server answers has a matching
  file under `api/` — behavioural tests cannot see this class of bug.
  Verified against the live deployment: `state: ok`, `store: redis`, `pubsub: ok`, `lua: ok`, which also confirms the
  Lua scripts against a real Redis engine for the first time.

## [2.0.0] - 2026-09-07

Full write-up: [REMOTE_CONTROLLER.md](../../REMOTE_CONTROLLER.md).

### Added
- **Host → controller return channel.** `HostMessage` versioned envelope (`state` / `snapshot` / `capture` / `ack`,
  `schemaVersion` 1) with `ToJson` / `FromJson`. `VisionProWebRtcHost.TrySend(...)`, `SetState`, `CaptureState`;
  new SO channel `HostMessageSendChannel` (host input) and `HostMessageReceivedChannel` (controller output, raised
  by `WebGLRemoteTransport`, plus `OnHostMessage` event). Full state snapshot right after the DataChannel opens,
  incremental `state` afterwards; capture state (`starting` / `streaming` / `stopped` / `error:<code>`) reported
  independently of the DataChannel.
- `RemoteCommand.requestId` (optional) + `ack` reply; `WebGLRemoteTransport.Auto Request Id` option.
- `NetworkConfig.SignalingToken` + `SignalingConnectUrl` (`?token=…` appended for both clients).
- `NetworkConfig.IceServerEntry` (`urls`, `username`, `credential`) list and `IceServerEntries`; TURN credentials
  reach `RTCPeerConnection` in the browser and one `RTCIceServer` per entry on visionOS.
- Signaling server issues short-lived TURN credentials (`TURN_URLS` / `TURN_SECRET`, coturn REST scheme); the
  browser merges them into its ICE configuration.
- Signaling server: token / rooms (`ROOM_TOKEN`, `ROOM_TOKENS`), `Origin` allowlist (`ALLOWED_ORIGINS`), input
  validation, explicit `unauthorized` / `origin-not-allowed` errors surfaced on `LogChannel` (close codes 4401 / 4403).
- Signaling server runs as a **Vercel Function** (WebSocket, Fluid compute, `maxDuration: 300`) with all state in
  **Redis** (registry, pairing lease, per-recipient mailboxes, pub/sub doorbell); `api/signaling.js`, `api/devices.js`,
  `vercel.json`; local `server.js` kept (in-memory store when `REDIS_URL` is unset). 25 tests + soak script.
- Signaling server provisioning safety net: the Redis connection string is read from `REDIS_URL`, `KV_URL`,
  `REDIS_TLS_URL` or `UPSTASH_REDIS_URL` (whatever the Vercel Marketplace integration injected); a REST URL is
  refused with an actionable message; a missing store on Vercel is fatal instead of silently starting an
  in-memory instance, and every client is answered `server-misconfigured:<slug>` so the reason reaches
  `LogChannel`. Boot self-test pings Redis, verifies the pub/sub doorbell and dry-runs every Lua script.
  New `GET /api/health?token=…` returns the whole verdict as JSON; the `/` status line no longer claims `ok`
  without checking. Subscriber keepalive added (providers reap idle connections).
- Browser controller: stable 128-bit `clientId` (sessionStorage + Web Locks; rotates on close code 4000),
  `pagehide` disconnect (ignoring bfcache), `signaling-rejected` event, identical device lists no longer rebuild the dropdown.
- Host announces `deviceTimeout` in `register-device` (from `NetworkConfig.DeviceTimeout`), so server and asset can no longer drift.
- Editor: **Create Prefabs** creates the two new channels and wires them.
- **Usable as a real package.** New menu item **Tools ▸ Remote Control ▸ WebRTC ▸ Create SO Assets** generates the
  full set of ScriptableObjects (config, channels, registries) in the *consuming* project under
  `Assets/RemoteControl/SO/`. A package installed from a Git URL lives in `Library/PackageCache` and is read-only,
  so the Editor tooling now resolves its asset folders at runtime instead of writing into the package.
- Deployment without a repo import: `SignalingServer/.vercelignore` (keeps `server.js` out of the upload so
  Vercel does not capture it as the server entrypoint) and `npm run deploy` → `npx vercel --prod` from the folder.
- `Deploy~/webgl-vercel.json` — ready-made `Content-Encoding` / `Content-Type` headers for a compressed Unity
  WebGL build hosted on Vercel, verified against a Brotli build with decompression fallback off.
- **[INTEGRATION.md](../../INTEGRATION.md)** — end-to-end guide: deploy the signaling server, install the package,
  generate the assets, build a custom controller UI, set up the Vision Pro host, build and upload WebGL.

### Changed
- **Breaking:** `NetworkConfig.IceServersJson()` returns an array of `RTCIceServer` objects instead of URL strings
  (both bundled consumers accept either format).
- **Breaking:** signaling protocol — `register-controller` carries a client-generated `clientId`; a WebSocket close no
  longer removes a host, releases a pairing or notifies the peer; `disconnect{host-timeout}` only on stale
  heartbeat, new `disconnect{controller-gone}` on pairing-lease expiry. Requires the 2.0 server.
- Signaling URL on Vercel: `wss://<project>.vercel.app/api/signaling` (serialized field `_signalingServerUrl` unchanged).
- `NetworkConfig.DeviceTimeout` default 6 → 15 s; server `DEVICE_TIMEOUT` default 6 → 15 s; server `TICK_MS`
  default 5000 → 10000 (a 30 s pairing lease is still refreshed three times per period, at half the Redis
  command rate); functions pinned to `fra1` in `vercel.json`.
- `NetworkConfig._iceServers` (string[]) migrated automatically to `_iceServerEntries` via `ISerializationCallbackReceiver`.
- `VisionProSignalingClient` connects to `SignalingConnectUrl`, logs the server's close reason.
- Prefabs `RemoteControl_VisionProHost` / `RemoteControl_WebGLClientCore` wired to the new channels (no consumer action).

### Fixed
- Controller `clientId` changed on every signaling reconnect, so the host rejected `ice-candidate` / `disconnect`
  after a Wi-Fi hiccup or a forced socket close.
- A duplicated browser tab could steal the original tab's `answer` and kill its session.

## [1.0.0] - 2026-04-19

### Added
- Core command system with `RemoteCommand` JSON serialization
- Handler-based command dispatch via `ICommandHandler` / `CommandHandlerBase`
- Runtime registries: `CommandTargetRegistry`, `CommandHandlerRegistry`
- `CommandProcessor` for event-driven command routing
- ScriptableObject event channels: `CommandEventChannel`, `StringEventChannel`, `VoidEventChannel`
- `TransportHost` — Unity Transport server (listens for incoming commands)
- `TransportClient` — Unity Transport client (sends commands to host)
- `NetworkConfig` ScriptableObject for port / connection settings
- `NetworkUtility` for local IP discovery
- `CommandTarget` MonoBehaviour for registering scene objects
- `DebugLogUI` for on-screen TMP debug logging
- Editor menu to auto-create all required ScriptableObject assets
- Basic Demo sample with Host scene (cube) and Controller scene (color buttons)
