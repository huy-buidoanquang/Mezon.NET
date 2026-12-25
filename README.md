# Mezon.Net Architecture

Four-layer .NET SDK for the Mezon platform:

```
Mezon.Net.Sdk          → Bot/App facade (MezonClient, entities, DI, MMN/SSE)
Mezon.Net.Mmn          → MMN gRPC node client + ZK prove HTTP client
Mezon.Net.Client       → Socket engine (cid map, Envelope, api-over-socket, events)
Mezon.Net.Transport    → TCP (primary) + WebSocket (browser)
Mezon.Net.Core         → Protobuf, contracts, options, protocol maps
```

## Two audiences, two packages

The library is designed around two distinct developer experiences:

| Audience | Package to reference | Entry point | Surface |
|----------|----------------------|-------------|---------|
| Bot / Channel-app dev | `Mezon.Net.Sdk` only | `Mezon.Net.Sdk.MezonClient` | Curated, high-level: `LoginAsync`, entities (`Clan`/`Channel`/`Role`/`Message`/`User`), past-tense events (`ChannelMessageReceived`), builders, MMN, quick menu |
| UI / Client dev | `Mezon.Net.Client` (+ `Transport`/`Core` if needed) | `Mezon.Net.Client.MezonClient` | Full engine: socket lifecycle, generated socket API and realtime facades on `BaseMezonSocketClient`, `Mezon.Net.Models` params/data views, all events |

- `Mezon.Net.Sdk` references `Mezon.Net.Client` transitively (`ProjectReference`), so bot devs add **only** `Mezon.Net.Sdk`.
- On net6.0+, `Mezon.Net.Sdk` also depends on the published `Mezon.Net.Mmn` package (MMN gRPC + ZK). On `netstandard2.1`, MMN APIs are stubbed out.
- The SDK does not expose the underlying engine: `Engine`/`ApiClient` and internal protobuf plumbing are `internal`, so bot code stays on the ergonomic surface. All messaging (including ephemeral) is composed in the Client layer (`MessageSendHelper`), never by hand-building protobuf in the SDK.

### Protobuf boundary (`Mezon.Net.Models`)

Public API types live in `Mezon.Net.Models` (generated under `Mezon.Net.Client/Models/`):

| Direction | Type pattern | Example |
|-----------|--------------|---------|
| Request | `*Params` readonly struct | `ListClanDescParams`, `SendChannelMessageParams` |
| Response | `*Response` view struct (wraps proto, zero extra alloc) | `ChannelMessageResponse`, `ClanDescListResponse`, `AddFavoriteChannelResponse` |
| Events | `*EventData` (implicit → `*Response`) | `ChannelMessageEventData` |

Facades are generated on base classes (not on `MezonClient` directly):

- `BaseMezonClient` — REST/auth bootstrap (~7 methods)
- `BaseMezonSocketClient` — socket API (~215 methods) + **realtime envelope** (23 `*RtAsync` methods) + payload events
- `MezonClient` — connect, heartbeat, event dispatch only

Two socket send paths (parity with mezon-js):

| Path | Generated facade | Example |
|------|------------------|---------|
| Socket API (`/mezon.api.Mezon/...`) | `BaseMezonSocketClient.Api.g.cs` | `SendChannelMessageAsync`, `UpdateChannelMessageAsync` |
| Realtime envelope (direct `Envelope` oneof) | `BaseMezonSocketClient.Realtime.g.cs` | `SendChatMessageRtAsync`, `JoinChannelChatRtAsync`, `LeaveChannelChatRtAsync` |

Realtime methods use the `RtAsync` suffix; mezon-js `write*` maps to `Send*RtAsync`.

`IMezonApiClient` / `IMezonSocketClient` / `ApiClient` are **internal**. Regenerate models/facades with `python tools/generate_protobuf_boundary.py`; run `python tools/compare_mezon_js_parity.py` to verify mezon-js parity.

### Namespace convention

The Client family all lives under `Mezon.Net.*`:

| Namespace | Contains |
|-----------|----------|
| `Mezon.Net.Client` | `MezonClient` (engine), socket clients, events |
| `Mezon.Net.Models` | Public `*Params` / `*Response` / `*EventData` (generated) |
| `Mezon.Net.Abstractions` | `ISession`, `IRestClient`, provider interfaces |
| `Mezon.Net.Client` (`Messaging/`) | `MessageContent`, builders' wire types, internal `MessageSendHelper` |
| `Mezon.Net.Sdk` / `Mezon.Net.Sdk.Managers` | `AddMezonClient()` DI extensions, `DmChannelManager` |

Legacy JSON DTOs under `Mezon.Net.Client/Models/Gateways/` remain for a few auth helpers (`EmailAuthenticationRequest`, …) but are not the primary API surface.

The bot-facing surface lives under `Mezon.Net.Sdk` (and `Mezon.Net.Sdk.Entities`, `Mezon.Net.Sdk.Builders`, ...).

### Event naming

| Layer | Pattern | Example |
|-------|---------|---------|
| Sdk (`Mezon.Net.Sdk`) | past tense, no `Event` suffix | `ChannelMessageReceived` |
| Client engine (`Mezon.Net.Client`) | past tense + `Event` suffix | `ChannelMessageReceivedEvent` |
| Lifecycle | past tense verb | `Connected`, `Disconnected`, `Reconnecting` |

Protobuf envelope field/type names (`ChannelArchiveEvent`, `TopicInMessageEvent`, …) are unchanged; only the C# event surface follows the table above.

## Sdk quickstart

```csharp
await using var client = new Mezon.Net.Sdk.MezonClient(new MezonClientOptions(botId, token));
client.ChannelMessageReceived += msg => { ... };
await client.LoginAsync();
var channel = await client.GetChannelAsync(channelId);
await channel.SendTextAsync("Hello");
```

Realtime events are dispatched in order per channel (else per clan) on bounded lanes; see `EventDispatchMode` on
`MezonSocketClientOptions` to switch back to unordered concurrent dispatch.

See [`src/Mezon.Net.Sdk.Example`](src/Mezon.Net.Sdk.Example) for a sample bot host (env/CLI config, commands, graceful shutdown).

### Long messages

One frame to the server holds at most 4,096 bytes, so about 2,900 Vietnamese characters or 4,000 plain letters.
The Sdk takes care of longer messages:

- `SendAsync`, `ReplyAsync` and `SendDMAsync` split a long text at a blank line, a line break or a space, never inside
  a mention, hashtag, emoji or link. The parts are sent in order. The returned ack is the first part, which also holds
  the embed and the buttons; `ack.Parts` lists all of them.
- A reply to a long message, a big embed and a big update cannot be split. They go over HTTP, where the server accepts
  one request a second from each bot. A custom `IRestClient` has to implement the `byte[]` overload of `SendAsync`.
- `SendEphemeralAsync` splits the text and shortens the quoted message.
- A text above 12,288 characters, or an ephemeral message that still does not fit, throws
  `NetworkTransportPayloadTooLargeException` before anything is sent.

When a part fails, the parts after it are not sent and `MessagePartException.SentParts` holds the ones that were.

### Stream channels

Stream channels are served by mezon-streaming-server. `GetStreamPlaybackAsync(new GetStreamPlaybackParams(channelId, publish: true))`
returns a short-lived token and the WHIP URL to publish to (with `publish: false`, a view token and the HLS URL).
The SDK has no media code: publish with your own WebRTC stack, as Mezube does. Fetch a new grant for every
(re)connect, and never log the token, the HLS URL or a WHIP resource URL. `StreamingJoinedData` (with `IsPublisher`),
`StreamingLeavedData` and `StreamingViewerCountChanged` report who is live and how many users watch.

## Socket protocol

- **Outbound:** protobuf `realtime.proto::Envelope` with `cid` 1–65535 (wrap); `cid=0` = server push.
- **Inbound:** leading `0xFF` = raw API response (`cid` u16 BE + `code` u32 BE with FIN `0xff`, chunked; TCP adds a u32 BE length); `0x00` = TCP pong (`cid` u16); `0x82` = unmasked WebSocket binary frame tunnelled over TCP; otherwise an abridged `Envelope` (length in 4-byte words, zero-padded; the real length is found by walking the protobuf fields).
- **API-over-socket:** `Envelope.api_request_event { api_index, api_name, body }` with protobuf body (see `MezonApiMap`, append-only).
- **Auth bootstrap:** minimal HTTP REST for initial session; refresh via socket `SessionRefresh`.

## Projects

| Project | Role |
|---------|------|
| `Mezon.Net.Core` | `IMezonNetworkTransporter`, `MezonFrame`, protobuf (`Internal.Api`, `Internal.Realtime`) |
| `Mezon.Net.Transport` | `MezonNetworkTcpTransporter`, `MezonNetworkWebSocketTransporter` |
| `Mezon.Net.Client` | Unified `MezonClient` (merged former Api+Client) |
| `Mezon.Net.Sdk` | `MezonClient`, entities (`Clan`, `Channel`, `Role`, `Message`, `User`), `AddMezonClient()` DI |
| `Mezon.Net.Sdk.Caching.Redis` | Optional L2 DTO snapshots (Redis/Valkey) |
| `Mezon.Net.Sdk.Caching.Sqlite` | Optional L3 message history (Sqlite WAL) |
| `Mezon.Net.Sdk.Sfu` | Meeting SFU client: rooms, Opus/VP8 RTP in and out, moderation, reconnect (SIPSorcery); see [`docs/sfu.md`](docs/sfu.md) |

Caching guide: [`docs/caching-l2-l3.md`](docs/caching-l2-l3.md). Event → L1 map: [`docs/events-and-cache.md`](docs/events-and-cache.md).

## Build notes

- Protobuf codegen uses `Grpc.Tools`; `Directory.Build.props` and `Mezon.Net.Core.csproj` pick the OS/CPU-specific `protoc` from the restored package when it exists, otherwise Grpc.Tools resolves it.
- Set `NUGET_PACKAGES` if building in isolated environments.
