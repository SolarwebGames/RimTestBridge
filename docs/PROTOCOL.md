# RimTestBridge wire protocol (version 3)

Version 3 is WebSocket only (extending v2 with compact discovery, result projection, batch chaining, and slimmer default payloads). The `hello` reply carries `protocolVersion`, and clients should refuse a different major version.

## Connecting

```
ws://127.0.0.1:8765/            (any path)
```

The handshake is rejected in these cases:

| Response | When |
|---|---|
| `426` | A request that isn't a WebSocket upgrade. |
| `403` | A `Host` other than `127.0.0.1`, `localhost` or `[::1]`, with an optional matching port. |
| `403` | Any request that carries an `Origin` header (that is, a browser). |
| `400` | `Sec-WebSocket-Version` isn't `13`, or the key is missing. |
| `401` | A token is configured but missing or wrong. Send it as `Authorization: Bearer <token>` or as the query string `?token=<token>`. |

All messages are UTF-8 JSON text frames, up to 32 MB each. The server sends WebSocket pings every 15 s.

## Client → server

Each message carries an `id`, which can be any JSON value; the client library uses increasing integers. The reply carries the same `id`. Many requests can be in flight on one socket at once, and their replies may arrive in any order.

| `type` | Fields | Reply |
|---|---|---|
| `rpc` (the default when there is a `command` field) | `command`, `params` (object), `select` (string or string[] of JSON paths to project), `timeoutMs` (default 30000), `includeLogs` (default true) | `rpcResult` |
| `batch` | `items: [{command, params, id?, silent?, select?}]`, `return` (`all` \| `last` \| `named` \| `summary`, default `all`), `stopOnError` (default true), `timeoutMs`, `includeLogs` (default false). Items may reference earlier results via `${id}`, `${id.path}`, or positional `${0}`. | `batchResult` |
| `subscribe` | `topics` (array or a comma string; `"*"` means all), `logLevel`, `tickInterval`, `frameFps`, `frameScale` | `subscribed` |
| `unsubscribe` | `topics` (empty means all) | `unsubscribed` |
| `cancel` | `id`: the request to cancel. Alternatively, give the cancel its own `id` plus `target`. | The cancelled request gets an `rpcResult` with error `CANCELLED`. With `target`, the cancel message also gets `{cancelled: bool}`. |
| `hello` | none | `rpcResult` with `protocolVersion`, `bridgeVersion`, `pid`, `commandCount`, `topics`, `health`, `extras` (game version, active mods) |
| `ping` | none | `pong` |

Three `rpc` commands are answered on the socket thread, so they work while the game is loading: `bridge.health`, `bridge.hello` and `bridge.commands` (which takes `filter` and `detail`: `categories` | `compact` | `full`; defaults to `categories` when unfiltered, `compact` when filtered, and `full` on exact command name match). Every other command is queued and runs on RimWorld's main thread, once per frame. A synchronous command finishes in the frame it starts. An asynchronous one, such as `time.stepTicks`, is stepped every frame until it finishes, until it hits `timeoutMs`, or until it is cancelled.

Errors include self-correcting hints: `UNKNOWN_COMMAND` suggests closest commands with compact signatures, `MISSING_PARAM`/`INVALID_PARAM` include `Usage: <signature>`, and `UNKNOWN_DEF` performs case-insensitive fallback before suggesting closest defNames. Parameter helpers also accept forgiving aliases (`thingId`/`id`/pawn name for `pawnId`, `pos`/`cell` objects for `x`/`z`).

Closing the socket cancels every request still in flight on it.

## Server → client

```jsonc
// Result of rpc
{"type":"rpcResult","id":7,"ok":true,"result":{...},"logs":[{"seq":1,"level":"Warning","message":"...","timestamp":"..."}],"durationMs":1.2,"ticksGame":4242}
{"type":"rpcResult","id":8,"ok":false,"error":{"code":"MISSING_PARAM","message":"...","stackTrace":null}}

// Result of batch: ok is true when the batch ran; check result.failed for item failures
{"type":"batchResult","id":9,"ok":true,"result":{"count":3,"okCount":2,"failed":true,
  "results":[{"command":"spawn.thing","ok":true,"result":{...}},{"command":"x","ok":false,"error":{...}},{"command":"y","ok":false,"skipped":true}]}}

// Event for a subscribed topic
{"type":"event","topic":"watch","seq":12,"ticksGame":60500,"data":{"kind":"colonistDowned","detail":"Hypoxia","message":"..."}}

// This client fell behind and the server dropped its oldest queued events
{"type":"dropped","count":120}

// A message that could not be handled (bad JSON, unknown type...)
{"type":"error","id":null,"ok":false,"error":{"code":"INVALID_JSON","message":"..."}}
```

Results and errors are never dropped. Events go through a bounded queue for each client, 4096 deep. A slow client loses its oldest events and is sent a `dropped` marker, so the game never waits on a client.

## Topics

| Topic | Data | Options |
|---|---|---|
| `logs` | `{seq, timestamp, level, message, stackTrace}` | `logLevel`: Message, Warning or Error |
| `watch` | `{seq, tick, kind, detail, message}`. Kinds: colonistDied, colonistDowned, fire, letter, incident, mentalBreak, message. | |
| `state` | The health snapshot, sent when the scene, program state, pause state, map count or long event changes. | |
| `tick` | `{ticksGame, speed, paused, tps, meanTickTimeMs}` | `tickInterval`: game ticks between events (default 60) |
| `tests` | `runStarted`, `testStarted`, `testFinished` (with the result), `runFinished` and `runCancelled` | |
| `frame` | `{format:"png", base64, bytes}` | `frameFps`, capped by the bridge setting |
| `sample` | `{id, tick, n, value, error?}` from samplers started with `sample.start` | the sampler's `every` |
| *anything else* | Whatever a mod publishes with `BridgeEvents.Publish(topic, payload)` | |

## Error codes

Common codes are `UNKNOWN_COMMAND`, `MISSING_PARAM`, `INVALID_PARAM`, `UNKNOWN_DEF`, `NO_MAP`, `NOT_PLAYING`, `THING_NOT_FOUND`, `PAWN_NOT_FOUND`, `TIMEOUT`, `CANCELLED`, `UNHANDLED_EXCEPTION` (with `stackTrace`), `REFLECTION_DISABLED` and `CONDITION_TIMEOUT`. Commands added by mods define their own codes.
