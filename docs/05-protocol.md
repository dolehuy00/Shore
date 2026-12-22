# 05 — Giao thức

## 1. Cổng & kênh

| Kênh | Giao thức | Cổng | Dùng cho |
|---|---|---|---|
| Discovery | UDP multicast `239.255.47.47` + unicast | `47470/udp` | announce, heartbeat, reply, bye, probe |
| API | HTTPS (TLS 1.2/1.3 theo hệ điều hành, mTLS), HTTP/1.1 | `47471/tcp` | mọi thứ còn lại |
| Âm thanh | UDP unicast, AES-GCM | cổng động của máy nghe | "Phát âm thanh" (§4.7) |

- Cổng 47471 bận (phiên người dùng thứ 2 trên cùng máy) thì dùng cổng động, quảng bá qua `port` trong presence.
- Đổi được qua GPO, nhưng toàn mạng phải dùng **cùng cổng UDP**.

## 2. Gói UDP

```text
┌────────┬──────────┬──────────────────────────────┐
│ "SKP1" │ reserved │ JSON payload (UTF-8)         │
│ 4 byte │ 2 byte   │ ≤ 1194 byte                  │
└────────┴──────────┴──────────────────────────────┘
```

```json
{
  "v": 1,
  "type": "announce",
  "id": "k3f92mxa7q...",
  "name": "Lê Huy · PC-DEV-03",
  "host": "PC-DEV-03",
  "os": "windows",
  "app": "0.1.0",
  "port": 47471,
  "addrs": ["10.1.1.23"],
  "status": "available"
}
```

| Trường | Ý nghĩa | Có từ |
|---|---|---|
| `v` | Phiên bản định dạng gói; khác `1` thì bỏ qua | M1 |
| `type` | `announce` \| `heartbeat` \| `reply` \| `bye` (`probe` từ M2) | M1 |
| `id` | DeviceId (bắt buộc, sai định dạng thì bỏ gói) | M1 |
| `name` | Tên hiển thị, tối đa 64 ký tự | M1 |
| `host`, `os`, `app` | Tên máy, hệ điều hành, phiên bản app | M1 |
| `port` | Cổng HTTPS API | M1 (API có từ M2) |
| `addrs` | Các IPv4 của máy | M1 |
| `status` | `available` \| `busy` | M1 |
| `caps` | Khả năng: `bridge` khi máy đang làm cầu nối; `audio`, `audio-locked` (§4.7); `chat` khi nhận tin nhắn (§4.8); `chat-group` khi nhận tin nhóm (§4.9, không có khi GPO tắt nhóm); máy chủ nhóm chỉ báo `group-server` (và `bridge` nếu kiêm), [23 §5.1](23-group-server.md) | M4 |
| `proto` | Phiên bản API hỗ trợ | (dự kiến) |
| `groups` | Nhóm mà máy này Host (tối đa 5): `[{ id, name, n }]`, `n` = số thành viên | M5 |
| `dept` | Phòng ban trong AD, tối đa 40 ký tự | M6b |
| `av` | Có ảnh ở `GET /hello/avatar`; 8 ký tự hex, đổi khi ảnh đổi | M6b |
| `bridges` | Bridge mà peer đang biết | (bỏ: PEX đã mang danh sách Bridge, gói UDP giữ gọn) |

- Mọi gói (kể cả `heartbeat`) mang **đầy đủ** presence. Gói ~300 byte, nên không cần bản rút gọn. Gói vượt 1200 byte thì bỏ bớt nhóm (từ cuối), rồi tới `dept`.
- `dept` dài quá hoặc `av` sai định dạng thì bỏ cả gói, như `name`.
- Trường thiếu thì dùng giá trị mặc định; trường lạ thì bỏ qua. Nhờ vậy thêm trường ở milestone sau không làm hỏng peer cũ.

> Presence công khai tên và nhóm. Đó là thông tin **ai trong LAN cũng thấy**, cần thiết để xin kết nối hoặc xin vào nhóm.

## 3. HTTP API — quy ước

- Base path `/api/v1`, mTLS, JSON camelCase, thời gian ISO-8601 UTC, ID là ULID.
- **Mỗi endpoint khai báo mức quyền tối thiểu** (`Any`, `GroupMember`, `Trusted`, `Recipient`, `Host`). Middleware kiểm tra trước khi vào handler ([04 §3](04-identity-security.md)).
- Lỗi dạng `application/problem+json`:

```json
{ "status": 403, "code": "not_trusted", "title": "Not trusted" }
```

| `code` | HTTP | Ý nghĩa |
|---|---|---|
| `not_trusted` | 403 | Cần Kết nối (hoặc cùng nhóm) trước |
| `not_recipient` | 403 | Không nằm trong danh sách người nhận của offer |
| `blocked` | 403 | Bị chặn (trả giống `not_trusted` để không lộ thông tin) |
| `unsupported_version` | 426 | Phiên bản không tương thích |
| `rate_limited` | 429 | Gửi yêu cầu quá nhiều |
| `not_found` | 404 | Offer/file/nhóm không tồn tại |
| `offer_closed` | 410 | Offer đã bị thu hồi / hết hạn |
| `source_changed` | 412 | File nguồn bị đổi (`If-Range`/ETag không khớp) |

`GET /api/v1/hello` luôn ổn định, dùng để thương lượng phiên bản.

## 4. Endpoint

### 4.1 Chung & Kết nối

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| GET | `/hello` | Any | Tên, phiên bản, `proto`, `caps` (như presence; bản trước 2026-12 không có) |
| GET | `/hello/avatar` | Any | Ảnh đại diện (AD mức 1, [13](13-active-directory.md)) |
| GET | `/identity/attestation?nonce=` | Any | Chứng thực bằng cert AD (AD mức 3) |
| POST | `/pairing/request` | Any (rate limit) | `{ pairingId, nonce, name, host, apiPort, note, invite? }` → `202 { nonce, name, host }`. Gửi lại cùng `pairingId` thì nhận lại cùng câu trả lời. `invite` từ mã QR (docs/04-identity-security.md §4.4) còn hiệu lực thì quyết định là `accepted` ngay |
| GET | `/pairing/{id}/decision` | Any (chỉ người xin) | Long-poll tối đa 25 giây → `{ status: pending \| accepted \| declined \| expired \| cancelled }` |
| DELETE | `/pairing/{id}` | Any (chỉ người xin) | Người xin hủy |
| POST | `/pairing/revoke` | Trusted | Ngắt kết nối: bên nhận quên người gọi |
| GET | `/peers/known` | Trusted | PEX → `{ peers: [{ deviceId, name, address, discoveryPort }], bridges: [{ deviceId, address, port }] }`. Chỉ peer mình nghe trực tiếp, không gồm người gọi |

### 4.2 Gửi file — endpoint trên **máy người nhận** (Hộp nhận)

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/inbox/offers` | Trusted, hoặc GroupMember (nếu offer có `groupId`) | Giao offer |
| POST | `/inbox/offers/{offerId}/withdrawn` | Người gửi của offer | Người gửi thu hồi |

```json
{
  "offerId": "01J8Z4...",
  "createdAt": "2026-09-23T08:15:00Z",
  "expiresAt": "2026-09-24T08:15:00Z",
  "groupId": null,
  "note": "Bản build 1.4.2",
  "totalSize": 2576980377,
  "files": [
    { "fileId": "f1", "relativePath": "build/app-1.4.2.zip", "size": 2576980377, "modifiedAt": "2026-09-23T07:59:12Z" },
    { "fileId": "d1", "relativePath": "build/logs/", "size": 0, "isDirectory": true }
  ]
}
```

`note` dài tối đa 20 000 ký tự. **Gửi văn bản** (một link, một đoạn chữ) là offer có `note` và `files` rỗng: người nhận coi như đã nhận ngay khi offer tới (không có gì để tải, không gửi receipt), người gửi đánh dấu người nhận là `completed` khi giao offer thành công. Offer không có cả file lẫn `note` bị từ chối.

### 4.3 Gửi file — endpoint trên **máy người gửi**

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| GET | `/offers/{offerId}/files/{fileId}` | Recipient | Dữ liệu; hỗ trợ `Range`, `If-Range`, `ETag` |
| GET | `/offers/{offerId}/files/{fileId}/thumbnail` | Recipient | Bản nhỏ của một ảnh: JPEG cạnh dài ≤ 640 px, đứng đúng chiều, `image/jpeg`. Không phải ảnh, quá 100 MB hay không đọc được: `404`. Không đổi trạng thái người nhận ([19 §7](19-transfers-preview.md)) |
| GET | `/offers/{offerId}/files/{fileId}/hash` | Recipient | `{ sha256 }`. Server chờ hash nền tối đa 10 giây rồi mới trả `202` (đang tính, hỏi lại sau) |
| POST | `/offers/{offerId}/receipts` | Recipient | `{ status: "downloading" \| "completed" \| "partial" \| "failed" \| "declined" }`. `partial` = đã lấy file mình chọn, offer vẫn mở |

`Recipient` = DeviceId nằm trong `recipients` của offer **và** vẫn còn quyền (Trusted, hoặc còn là thành viên nhóm của offer).

### 4.4 Nhóm — endpoint trên **Host**

Quyền `Any` ở middleware; handler tự quyết theo DeviceId người gọi. Ai không liên quan đều nhận `404`, không biết thêm gì.

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/groups/{groupId}/join-requests` | Any (rate limit) | `{ name, host, note }` → `202 { status: "pending" }`, hoặc `200 { status: "member" }` nếu đã được mời / đã là thành viên. `429` khi gửi nhiều hoặc bị từ chối 3 lần trong 24 giờ, `503` khi nhóm đủ 100 người |
| GET | `/groups/{groupId}/state?since=&wait=` | Thành viên / người đang xin | Long-poll tối đa 25 giây → `{ status, version, name, members: [{ deviceId, name, isHost, address, discoveryPort }], roster }`. `status`: `member` (kèm danh sách, chờ đến khi `version` khác `since`), `pending` (chờ quyết định), `declined`. `roster`: danh sách Host đã ký, `now`: giờ của Host lúc trả lời ([07 §4.1](07-groups.md)); Host bản cũ không có. Người khác, người bị loại, nhóm đã đóng: `404` |
| POST | `/groups/{groupId}/roster` | Host của nhóm (máy nhận kiểm) | Host báo bản danh sách mới vừa ký → `204` (nhận, hay không mới hơn); chữ ký sai `400`; không phải Host của nhóm mình đang ở: `404` |
| GET | `/groups/{groupId}/roster?since=` | Thành viên (theo danh sách máy được gọi) | Danh sách Host đã ký mà máy này đang giữ, nếu `version` lớn hơn `since` → `{ groupId, version, name, hostId, hostKey, members: [{ deviceId, name, isHost }], removed: [{ deviceId, at, backAt? }], sig, hostOnly }`; không thì `204`. Cho thành viên không gọi được Host ([07 §4.1](07-groups.md)) |
| POST | `/groups/{groupId}/leave` | Any | Rời nhóm, hoặc rút yêu cầu đang chờ |
| POST | `/groups/{groupId}/commands` | Any; chỉ trên máy chủ nhóm | Lệnh của chủ nhóm, ký bằng khóa thiết bị: `{ kind, target, text, issuedAt, key, sig, authorName }` → `204`. `kind`: `create` (ai cũng được), `approve`, `decline`, `invite`, `remove`, `rename`, `close`, `add-owner`, `remove-owner`, `history`. `400` sai chữ ký hay lệnh phát lại, `403 not_owner`, `404` không có nhóm hay máy không phải máy chủ, `409` id đã dùng, `503` hết giới hạn ([23 §5.2](23-group-server.md)) |
| GET | `/groups/{groupId}/keys?after=&epoch=` | Thành viên; máy chủ nhóm, nhóm mã hóa ([24](24-group-e2e.md)) | Lệnh từ thứ `after`, đợt khóa từ `epoch` → `{ length, commands, cards, epochs, waiting }`; `wraps` trong mỗi đợt chỉ có khóa bọc cho người gọi |
| POST | `/groups/{groupId}/keys` | Như trên | Đợt khóa mới: `{ epoch, head, commit, previous?, key, sig, wraps }` → `204`; không dựa trên lệnh mới nhất, hay đợt đang có còn dùng được: `409` `out_of_date` |
| POST | `/groups/{groupId}/keys/wraps` | Như trên | `{ epoch, wraps }`: trao khóa cho thành viên còn thiếu → `204` |
| POST | `/groups/{groupId}/card` | Như trên | Thẻ khóa của người gọi `{ deviceKey, encryptionKey, createdAt, sig }` → `204` |

Nhóm mã hóa: `commands` thêm `prev` (mã băm lệnh trước, `""` ở lệnh đầu; sai thì `409` `out_of_date`) và `card` (với `create`, `invite`), thêm `kind` `leave` do chính người rời ký; `join-requests` thêm `card`; lời mời thêm `encrypted: true` và được trả lời `{ card }`; `state` thêm `encrypted: true`.

Nhóm trên máy chủ nhóm (G3): `state` thêm `owners` (chủ nhóm trước), và với chủ nhóm thêm `requests: [{ deviceId, name, host, note, requestedAt }]`; `roster` thêm `owners`, ký với mục đích `shore-group-roster/2`.

### 4.5 Nhóm — endpoint trên **người được mời**

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/groups/invitations` | Any (rate limit) | `{ groupId, groupName, hostName, hostId? }` → `202`. Người gọi là Host, hoặc chủ nhóm của nhóm trên máy chủ: khi đó `hostId` là máy chủ và `hostName` là tên chủ nhóm. Đồng ý = gửi `join-requests` tới Host (máy chủ), được vào ngay |

Endpoint gửi file (§4.2, §4.3) dùng quyền **Trusted hoặc cùng nhóm**: middleware cho qua khi người gọi là Trusted hoặc có chung ít nhất một nhóm, handler kiểm tra đúng nhóm của offer (`groupId`).

### 4.6 Bridge (khi bật)

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/bridge/register` | Any | `{ name, host, os, app, status, port }` → `{ leaseSeconds: 60, observedAddr }`. DeviceId lấy từ chứng chỉ TLS. Renew mỗi 20 giây |
| DELETE | `/bridge/register` | Any | Hủy đăng ký |
| GET | `/bridge/peers?since=&wait=` | Any | Long-poll tối đa 25 giây → `{ version, full, peers: [{ deviceId, name, host, os, app, status, address, port }], removed: [deviceId] }`. `since=0` hoặc quá cũ → `full: true` |

Bridge chỉ trả thông tin **vốn đã công khai** qua presence (tên, địa chỉ, nhóm), nên `Any` là đủ. Máy không bật Bridge trả `404 not_found`; đầy (2.000 máy) trả `503 busy`.

### 4.7 Âm thanh ("Phát âm thanh" / "Nghe")

Máy (máy tính hay điện thoại) bật **Phát âm thanh** thì presence có capability `audio`; liên hệ, và từ 2026-11-02 cả người cùng nhóm ([21](21-chat-audio.md)), thấy và tự bấm **Nghe**. Hai hành động đó là sự đồng ý của hai bên, không có hộp hỏi thêm.

Trong danh sách **Đang nghe**, máy phát làm được ba việc **riêng cho từng máy**: **Cho điều khiển** (mặc định tắt, nhớ theo máy; chỉ máy tính, vì cần bấm phím media), **Ngừng phát** (ngắt máy đó, máy đó bấm Nghe lại được) và **Không cho nghe** (ngắt và từ chối máy đó cho tới khi tắt rồi bật lại Phát âm thanh; danh sách này không lưu).

Máy phát có thể đặt **mật khẩu nghe** (tùy chọn, nhớ lâu dài). Khi đó presence thêm `audio-locked`. Máy phát chỉ lưu `audioPasswordHash` trong settings.json: PBKDF2-SHA256 100 000 vòng, `base64(salt 16 byte · hash 32 byte)`. Máy nghe nhập một lần; mật khẩu dùng được thì lưu theo từng máy phát trong `audio-passwords.bin` (mã hóa bằng `ISecretProtector`), lần sau gửi kèm tự động; bị từ chối thì xóa và hỏi lại. Đổi hay bỏ mật khẩu không ngắt máy đang nghe.

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/audio/listeners` | Trusted hoặc cùng nhóm | Trên máy phát. `{ sessionId, key, port, password? }`: `key` là 32 byte (base64) máy nghe vừa tạo, `port` là cổng UDP máy nghe đang mở ở địa chỉ gọi tới → `200 { control }` (`control`: máy phát cho máy nghe này bấm phím media ở đây, xem dưới; máy phát bản cũ trả `204`, coi như không). Chưa bật phát (hoặc không thu được loa) `404`; có mật khẩu mà không gửi `403 password_required`, sai `403 wrong_password`; sai 5 lần trong một phút thì `429 rate_limited` đến hết phút đó; đủ 4 máy nghe `503 busy`; máy phát đã **Không cho nghe** máy này `403 removed` (đến khi tắt rồi bật lại phát). Gọi lại thì thay phiên cũ |
| POST | `/audio/listeners/{sessionId}/keys` | Trusted hoặc cùng nhóm | **Điều khiển**: `{ key }` với `key` là `play-pause`, `next`, `previous`, `volume-up`, `volume-down` hoặc `mute` → `204`, máy phát bấm phím media đó như trên bàn phím (Windows). Chỉ máy đang nghe, đúng phiên của nó, và được **Cho điều khiển**: không thì `404`; phím lạ `400` |
| DELETE | `/audio/listeners/{sessionId}` | Trusted hoặc cùng nhóm | Máy nghe dừng nghe |
| POST | `/audio/listening/{sessionId}/ended` | Trusted hoặc cùng nhóm | Trên máy nghe: phiên đã dừng. Body tùy chọn `{ reason }`: `stopped` (máy phát **Ngừng phát** cho máy này, nghe lại được), `removed` (**Không cho nghe**); không có body là máy phát đã tắt phát |
| POST | `/audio/listening/{sessionId}/control` | Trusted hoặc cùng nhóm | Trên máy nghe: `{ allowed }`, máy phát vừa cho (hay thôi cho) máy này điều khiển → `204`. Máy nghe bản cũ trả `403`, máy phát bỏ qua |

**Luồng UDP** (máy phát → máy nghe), mỗi datagram một khung 10 ms:

- Âm thanh của máy (Windows: WASAPI loopback của loa mặc định; Android: playback capture, chỉ media, game và unknown, trừ chính Shore) 48 kHz stereo, Opus "restricted low delay" 128 kbps CBR. Chỉ thu khi có người nghe; nén một lần, niêm phong riêng cho từng máy nghe.
- Datagram: `version (1) · sequence (4) · sender time µs (8)` để rõ, sau đó `khung (2 + n) · khung trước (2 + n)` mã hóa AES-GCM (nonce = loại + sequence, header là associated data), tag 16 byte. Mất một gói thì phát từ bản sao trong gói sau.
- Máy nghe giữ khung trong bộ đệm jitter: **Thấp** 30 ms, **Ổn định** 80 ms. Khi luồng đến trễ (Wi-Fi điện thoại quét mạng làm gián đoạn 50–140 ms), máy nghe chờ thay vì bỏ khung, tạm phát âm Opus đoán và nâng mức đệm (tối đa 120 ms); vài giây yên ổn thì hạ dần về mức gốc.
- **Bảo toàn** (100 ms, tối đa 3 s) không bỏ khung nào nghe được để giảm trễ: khung thiếu được chờ tới 300 ms cho bản gửi lại; mất hẳn thì đoán và đệm thêm 50 ms; mạng gián đoạn hay mất gói thì mức đệm tăng theo. Trễ thừa chỉ được cắt ở các khung im lặng (dưới khoảng −66 dB, tối đa 4 khung mỗi lượt); sau 10 giây yên ổn mức đệm hạ 1 khung mỗi 0,5 giây.
- Mỗi giây máy nghe gửi về một keep-alive (`0xA1 · counter (4) · 1 byte niêm phong · tag`) tới đúng cổng nguồn của luồng. Máy phát bỏ máy nghe sau 6 giây không có keep-alive; máy nghe dừng sau 8 giây không có âm thanh.
- Máy phát trả lời mỗi keep-alive bằng `0xA3 · cùng counter (4) · 1 byte niêm phong · tag` (nonce loại 3): máy nghe đo thời gian khứ hồi để hiện **Ping**. Máy phát cũ không trả lời thì Ping hiện "—".
- **Xin gửi lại** (mọi mức trễ): khi gói mới hơn đã tới mà một khung vẫn thiếu (và không có bản sao trong gói sau), máy nghe gửi `0xA2 · counter (4) · sequence (4) × 1..64 · tag` (niêm phong với nonce loại 2, counter riêng) tới cổng nguồn; hỏi lại một khung sau 30 ms nếu chưa tới. Máy phát giữ 300 gói đã niêm phong gần nhất (3 s) cho từng máy nghe và gửi lại nguyên văn những gói còn giữ.
- Máy tính giữ Wi-Fi ở media streaming mode và tắt background scan khi đang thu hay đang nghe (`WlanSetInterface`).
- **Âm lượng trên máy này** (máy nghe): 0–150 %, nhân vào tiếng đã giải mã ngay trước khi ra loa, đổi mượt trong một khung 10 ms, tiếng to quá thì giữ ở mức tối đa. Không đụng âm lượng hệ thống hay máy phát (khác "Nhỏ đi / To lên" của Điều khiển, là phím âm lượng của máy phát). Nhớ riêng theo từng máy phát (`listenVolumes` trong settings.json, ghi sau tối đa 1 giây); để 0 % thì lần nghe sau bắt đầu lại ở 100 %.

### 4.8 Tin nhắn ([15](15-chat.md))

Chỉ giữa hai liên hệ. Người gửi lưu tin trước rồi mới gửi; máy kia không tới được thì tin chờ và đi lần lượt khi máy kia online (và thử lại 30 giây một lần khi đang online). Presence có `chat`; bản cũ trả `403` cho route lạ, nên tin gửi tới đó thành **lỗi**.

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/chat/messages` | Trusted | `{ id, sentAt, kind, text?, durationMs?, wave?, audio? }` → `204`. `id` 32 chữ số hex do người gửi tạo, xếp theo thời gian (UUIDv7); đã có thì vẫn `204` và bỏ qua (gửi lại an toàn). `kind` `text` cần `text` 1–4.000 ký tự; `voice` cần `audio` (file Ogg Opus, base64, tối đa 2 MB), `durationMs` 1 ms–5 phút và `wave` tối đa 48 byte; `kind` khác (bản sau) được giữ, không có chữ. `sentAt` muộn hơn giờ máy nhận thì lấy giờ máy nhận. Sai định dạng `400`; quá 20 tin/giây `429` |
| POST | `/chat/receipts` | Trusted | `{ readUpTo }`: máy gọi đã đọc các tin của mình tới `id` này → `204` |
| POST | `/chat/recalls` | Trusted | `{ ids, offers? }`: tổng 1–500 `id` tin và offer **máy gọi đã gửi** cho máy này, cần thu hồi → `204`. Tin đó thành `kind` `recalled` (không chữ, không âm thanh, đã đọc); offer thành "đã thu hồi" (dừng tải, ảnh tự tải để hiện trong Tin nhắn bị xóa, file người nhận tự tải thì giữ). `id` không có hay của máy khác thì bỏ qua. Sai định dạng `400`. Chờ gửi khi offline như receipt; bản cũ trả `403`, hoặc `400` khi chỉ có `offers`, thì người gọi thôi (offer vẫn được ngừng chia sẻ qua `/inbox/offers/{offerId}/withdrawn`). Thời hạn 5 phút do máy gọi giữ |

### 4.9 Tin nhóm ([16](16-group-chat.md))

Giữa các thành viên một nhóm, theo danh sách thành viên của máy được gọi; không cần là liên hệ. Tác giả gửi tới từng thành viên khác và ký mỗi tin bằng khóa thiết bị (ECDSA P-256 trên các trường của tin, [16 §3.5](16-group-chat.md)). Route mở cho mọi máy không bị chặn; handler trả `403` mã `not_member` khi người gọi (hay máy này) không trong nhóm đó, khác với `not_trusted` mà bản cũ trả cho route lạ: tác giả thử lại `not_member` trong 2 phút (danh sách các máy lệch nhau một lúc), còn `not_trusted` là bản cũ. GPO tắt nhóm: `404`.

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/chat/groups/{groupId}/messages` | Thành viên | `{ id, authorId, authorName, authorKey, sentAt, kind, sig, text?, durationMs?, wave?, audio? }` → `204`. Như `/chat/messages`; `authorId` phải là người gọi, `authorKey` (SubjectPublicKeyInfo, base64) có SHA-256 đúng bằng `authorId`, `sig` đúng với các trường đã ký; sai thì `400`. `sentAt` không bị kẹp (mọi máy phải xếp như nhau), nhưng muộn hơn giờ máy nhận quá 1 ngày thì `400`. `authorName` không ký, chỉ để hiện. Nhóm "Chỉ nhắn khi Host online" lúc máy nhận chưa nghe Host: `403` `host_offline`, gửi lại sau ([16 §3.7](16-group-chat.md)) |
| POST | `/chat/groups/{groupId}/receipts` | Thành viên | `{ readUpTo }`: máy gọi đã đọc tin **của máy này** trong nhóm tới `id` đó → `204`. Chỉ gửi cho tác giả |
| POST | `/chat/groups/{groupId}/recalls` | Thành viên | `{ recalls: [{ id, sig }] }`, 1–500 lệnh thu hồi do tác giả (người gọi) ký (kèm `sentAt` của tin) → `204`. Tin đó thành `recalled`; lệnh ký sai hay tin không phải của người gọi thì bỏ qua |

**Nhóm trên máy chủ nhóm** (G4, [23 §5.3](23-group-server.md)): `messages`, `edits`, `recalls`, `reactions` gửi tới **máy chủ**, không tới thành viên (thành viên trả `404`, trừ thu hồi trong `recalls.offers` của file gửi thẳng cho vài người). `messages` thêm `number` (≥ 1, được ký); số không lớn hơn số máy chủ đang có thì `409` `number_taken`. `recalls` thêm `key`, `sentAt`, `number`; `reactions` thêm `key`, `sig`. `receipts` không dùng. Trên máy chủ có thêm:

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| GET | `/chat/groups/{groupId}/feed?after=` | Thành viên | Nhật ký sau mốc đó → `{ entries: [{ seq, kind, author, message?, edit?, recall?, reaction?, upTo?, offer?, offerId? }], next, more, floor, joined, number }`. `next`: mốc cho lần sau; `floor`: tới đó máy chủ không còn giữ hay không cho xem; `joined`: tới đó là trước khi người gọi vào nhóm; `number`: số tin mới nhất của người gọi. Tối đa 200 mục, khoảng 6 MB nội dung |
| POST | `/chat/groups/{groupId}/read` | Thành viên | `{ seq }`: đã đọc nhật ký tới đó → `204` |

File gửi cho cả nhóm (G5, [23 §5.4](23-group-server.md)) cũng lên máy chủ; mỗi lần gọi máy chủ kiểm người gọi đang là thành viên:

| Method | Path | Quyền | Mô tả |
|---|---|---|---|
| POST | `/inbox/offers` | Thành viên | Offer có `groupId` của nhóm trên máy chủ → `200 { done, expiresAt?, received? }`; `received`: mỗi file đã có bao nhiêu byte. Gọi lại để tải tiếp. `507` `quota_exceeded` \| `server_full`; `410` khi máy chủ đã xóa |
| POST | `/offers/{offerId}/files/{fileId}/parts?at=` | Tác giả | Thân là tối đa 2 MiB từ byte `at` → `{ received }`. `at` không đúng chỗ đang có thì không ghi gì, `received` nói chỗ đúng |
| POST | `/offers/{offerId}/files/{fileId}/thumbnail` | Tác giả | Bản nhỏ của ảnh, tối đa 1 MiB → `204` |
| POST | `/offers/{offerId}/signed` | Tác giả | `{ offerId, createdAt, note, files: [{ fileId, relativePath, size, modifiedAt, sha256 }], key, sig }` → `{ done: true, expiresAt }`. `409` `busy` khi còn thiếu, `409` `hash_mismatch` khi khác thứ đã nhận (offer bị xóa) |
| GET | `/offers/{offerId}/files/{fileId}` | Thành viên | Như §4.3; `410` khi hết hạn hay đã ngừng. Không có `/hash`: mã băm nằm trong danh sách đã ký |

Nhật ký thêm `kind`: `offer` (danh sách đã ký, kèm `expiresAt`), `withdrawn` (`offerId`), `offer-recall` (`recall`, có chữ ký), `taken` (`offerId`, chỉ cho tác giả: `author` đã tải đủ). Thu hồi gửi lên ở `recalls.serverOffers`.

`GET /groups/{groupId}/state` thêm tham số `chat={mốc}`; trả lời thêm `chat: true` khi nhật ký có mục mới (nếu chỉ có vậy thì `members` rỗng) và `newFromJoin`. Lệnh `history` (`text`: `all` | `join`) đổi `newFromJoin`.

Tới G1 (2026-12-20) còn `GET /chat/groups/{groupId}/index` và `POST /chat/groups/{groupId}/fetch`, để thành viên kéo tin thiếu từ nhau. Từ G1 chúng trả như mọi route lạ (`403` `not_trusted`) ([16 §3.6](16-group-chat.md)).

## 5. Timeout & giới hạn

| Tham số | Giá trị |
|---|---|
| TCP connect | 3 giây / ứng viên |
| Request điều khiển | 10 giây |
| Stream: không có byte mới | 15 giây → Reconnecting |
| Cửa sổ kết nối lại | 60 giây (15–300, cấu hình được) |
| Offer mở tối đa | 24 giờ (cấu hình được) |
| JSON request tối đa | 1 MB (≤ 10.000 file/offer) |
| Body từ máy không phải liên hệ, không cùng nhóm | 64 KB; Android: body phải tới hết trong 60 giây |
| Kết nối vào API | 256, tối đa 32 mỗi địa chỉ IP |
| Phản hồi đọc trọn (trừ dữ liệu file) | 16 MB |
| File song song / người nhận | 4 |
| Stream đồng thời phía người gửi | 16 |
| Tin nhắn | 4.000 ký tự; thoại 5 phút, 2 MB; 20 tin/giây mỗi máy gửi |
