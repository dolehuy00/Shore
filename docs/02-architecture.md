# 02 — Kiến trúc

## 1. Nguyên tắc

1. **Không có server.** Mọi máy chạy cùng một app, vừa là client vừa là server (HTTPS nhúng: Kestrel trên desktop, `MiniHttpServer` trên Android, ADR-015).
2. **Vai trò theo hành động, không theo máy.** Người gửi phục vụ file của mình; người tạo nhóm làm **Host** quản lý thành viên. Bất kỳ client nào cũng có thể bật thêm vai trò **Bridge** (xem [08](08-host-roles.md)).
3. **Người gửi sở hữu, người nhận tự quyết.** Gửi là copy. Người nhận kéo dữ liệu về và giữ vĩnh viễn.
4. **Mặc định từ chối.** Peer chưa tin cậy chỉ được xin phép ([04 §3](04-identity-security.md)).
5. **Đơn giản trước.** Không lưu tiến độ qua lần khởi động lại, không tải từ nhiều nguồn, không đồng bộ phân tán. Rớt mạng ngắn thì nối lại trong cùng phiên chạy.
6. **Tách phần phụ thuộc hệ điều hành** sau interface để port Linux/macOS sau này.

## 2. Sơ đồ thành phần

```text
┌──────────────────────────── Shore.exe ────────────────────────────────┐
│                                                                             │
│   Desktop Shell: Avalonia UI · Tray · Toast · Kéo thả · Single-instance     │
│                 │ Commands / Events (in-process)                            │
│  ┌──────────────▼─────────────────────── Engine ─────────────────────────┐  │
│  │  Identity ── TrustStore                                               │  │
│  │                                                                       │  │
│  │  Discovery ─┬─ Multicast          (cùng subnet)                       │  │
│  │             ├─ KnownEndpoints     (địa chỉ đã từng kết nối)           │  │
│  │             ├─ PeerExchange       (peer kể cho nhau)                  │  │
│  │             ├─ GroupHost          (Host nhóm cho biết thành viên)     │  │
│  │             ├─ Bridge             (client bật vai trò Bridge)         │  │
│  │             ├─ SubnetProbe        (quét dải IP cấu hình)              │  │
│  │             └─ Manual             (IP/hostname nhập tay)              │  │
│  │                      ▼                                                │  │
│  │             PeerDirectory ──► Connector (chọn địa chỉ, mTLS)          │  │
│  │                                                                       │  │
│  │  Api (mTLS) ─► PeerApi: route + quyền (Any/Member/Trusted/Recipient)  │  │
│  │  Pairing · Offers (gửi) · Inbox + Downloader (nhận) · Groups · Bridge │  │
│  │  Storage (SQLite) · EventBus                                          │  │
│  └───────────────────────────────────────────────────────────────────────┘  │
│  Platform abstraction: ISecretProtector INetworkInfo IFirewallInspector     │
│                        IFileTagger INotifier IAutoStart IPolicyProvider     │
│                        IDirectoryInfo (AD, tùy chọn)                        │
└─────────────────────────────────────────────────────────────────────────────┘
```

## 3. Cấu trúc solution

```text
Shore/
├── docs/
├── src/
│   ├── Shore.Core/              ← domain, DTO giao thức, crypto, interface. Không I/O mạng.
│   ├── Shore.Engine/            ← discovery, API (PeerApi, MiniHttpServer), transfers, groups, bridge, storage
│   ├── Shore.Engine.Kestrel/    ← peer API trên Kestrel (desktop)
│   ├── Shore.Platform.Windows/  ← DPAPI, firewall, MOTW, toast, auto-start, AD
│   ├── Shore.UI/                ← phần giao diện dùng chung desktop và Android: view model của Tin nhắn, Âm thanh,
│   │                                     Thống kê…, Themes (màu, icon, menu, chuyển động), dịch AXAML, chọn ngôn ngữ / giao diện
│   ├── Shore.Desktop/           ← Avalonia app (MVVM), composition root
│   ├── Shore.Server/            ← máy chủ nhóm: Engine không giao diện, Windows Service (docs/23-group-server.md)
│   └── Shore.Android/           ← Avalonia.Android (docs/14-android.md); không nằm trong .sln (cần workload android)
├── tests/
│   ├── Shore.Core.Tests/
│   ├── Shore.Engine.Tests/
│   ├── Shore.Platform.Windows.Tests/
│   ├── Shore.UI.Tests/          ← chữ hiển thị và trạng thái của view model dùng chung (không cần cửa sổ)
│   └── Shore.IntegrationTests/  ← (từ M1) nhiều Engine trong 1 process trên loopback
├── installer/                         ← WiX (MSI)
└── Shore.sln
```

```text
Desktop ──► UI ──► Engine ──► Core ◄── Platform.Windows
Android ──► UI
   Desktop ─────────────────────────► Platform.Windows (đăng ký DI)
```

- `UI` là thư viện Avalonia (2026-10-31): những gì hai app trước đây chép chung bằng link từng file. Code chỉ của một app (cửa sổ, dịch vụ hộp thoại, tab Android…) vẫn nằm ở app đó.

- `Core` không tham chiếu ASP.NET Core và không tham chiếu Windows.
- `Engine` không tham chiếu ASP.NET Core (để chạy được trên Android); chỉ `Engine.Kestrel` tham chiếu `Microsoft.AspNetCore.App`.
- Engine có thể chạy headless (không UI) cho integration test và cho chế độ `--headless` sau này.

## 4. Công nghệ

| Hạng mục | Lựa chọn | Lý do |
|---|---|---|
| Runtime | **.NET 10 (LTS)** | LTS hiện hành, chạy Win/Linux/Mac |
| UI | **Avalonia 12** + CommunityToolkit.Mvvm | Cross-platform, XAML quen thuộc (ADR-002) |
| Hosting | Generic Host | DI, config, logging, BackgroundService |
| HTTP server | `PeerApi` + Kestrel nhúng (desktop) hoặc `MiniHttpServer` (Android) | mTLS, streaming hiệu quả; Kestrel không chạy trên Android (ADR-015) |
| HTTP client | `HttpClient` + `SocketsHttpHandler` | Kiểm tra cert tùy biến, pool kết nối |
| Serialize | System.Text.Json + source generator | Nhanh, hợp trimming |
| DB | SQLite (`Microsoft.Data.Sqlite`) + Dapper | Nhẹ, 1 file |
| Crypto | ECDSA P-256, SHA-256, TLS 1.3 | Có sẵn trong BCL |
| Logging | Serilog | File xoay vòng |
| Test | xUnit v3 (Microsoft.Testing.Platform), `Assert` có sẵn | Không thêm thư viện assertion; `dotnet test --solution Shore.sln` |
| Installer | WiX (MSI) | GPO/Intune, tham số lúc cài |

## 5. Mô hình tiến trình

- **Một tiến trình / người dùng Windows**. Chặn chạy trùng bằng named `Mutex` + named pipe. Lần mở thứ hai (vd: "Gửi bằng Shore" từ Explorer) chuyển đường dẫn file cho tiến trình đang chạy.
- Đóng cửa sổ thì thu xuống tray, Engine vẫn chạy (để nhận file, để Host nhóm tiếp tục hoạt động).
- **Thoát app hẳn** thì mọi lượt tải đang chạy chuyển Lỗi; offer của mình tạm không tải được (vẫn mở, sẽ phục vụ lại khi mở app nếu chưa hết hạn); nhóm mình Host hiện "Host offline".

## 6. Engine — các module

| Module | Trách nhiệm |
|---|---|
| Identity | Sinh/lưu/nạp khóa thiết bị, cert TLS tự ký |
| TrustStore | Liên hệ tin cậy, chặn, cài đặt riêng từng peer |
| Discovery | Các `IDiscoverySource` → `PeerSighting` |
| PeerDirectory | Trạng thái hợp nhất của mọi peer, địa chỉ ứng viên |
| Connector | Chọn địa chỉ, happy-eyeballs, pin DeviceId, `HttpClient` theo peer |
| Api | Endpoint HTTPS cho peer khác gọi vào |
| AccessPolicy | Kiểm tra quyền mọi request theo mức quan hệ; rate limit với Unknown |
| Pairing | Xin / chấp nhận / ngắt kết nối |
| Offers | Phía gửi: tạo offer, giao cho người nhận (kể cả khi họ online sau), phục vụ file (Range), hash cache, snapshot, thu hồi, hết hạn |
| Inbox + Downloader | Phía nhận: Hộp nhận, tải, nối lại khi rớt mạng, verify, đổi tên |
| Groups | `GroupHostService` (khi mình là Host), `GroupMemberService` (khi mình là thành viên) |
| BridgeRegistry | Registry presence khi bật vai trò Bridge |
| Storage | SQLite, migration, repository |
| EventBus | Sự kiện cho UI (peer online, offer đến, tiến độ…) |

Giao tiếp Shell ↔ Engine: Shell gọi application service (`ITransferService.SendAsync(peers, paths)`). Engine đẩy trạng thái qua `IEventBus`. Tiến độ được gộp ≤ 4 lần/giây.

## 7. Luồng chính: A gửi file cho B

```mermaid
sequenceDiagram
    participant UA as UI (A)
    participant EA as Engine (A)
    participant EB as Engine (B)
    participant UB as UI (B)
    EA-->>EB: UDP presence (hoặc biết nhau qua PEX/Bridge/nhập tay)
    Note over EA,EB: A và B đã Kết nối (Trusted) hoặc cùng nhóm
    UA->>EA: Kéo thả file vào thẻ B
    EA->>EB: POST /api/v1/inbox/offers (mTLS)
    EB-->>UB: Hộp nhận + toast "A gửi 2 file (2.4 GB)"
    UB->>EB: Tải
    loop mỗi file (tối đa 4 file song song)
        EB->>EA: GET /api/v1/offers/{id}/files/{fileId} (Range khi nối lại)
        EA-->>EB: stream
        EB->>EA: GET .../hash
        EB->>EB: So SHA-256, đổi tên .skpart → tên thật
    end
    EB->>EA: POST /api/v1/offers/{id}/receipts (completed)
    EA-->>UA: "B đã nhận"
```

## 8. Xử lý lỗi

- Mọi thao tác mạng có timeout.
- Tải file rớt giữa chừng → **nối lại và tải tiếp bằng Range** trong cửa sổ 60 giây; quá thì Lỗi, bấm [Tải lại] thì đi tiếp ([06 §5](06-file-transfer.md)).
- Request điều khiển (giao offer, receipts, hello) được retry nhẹ với backoff. Giao offer thất bại vì người nhận offline thì để lại, giao khi họ online.
- Lỗi trả về dạng `application/problem+json` với `code` ổn định ([05](05-protocol.md)).
- Khởi động app thì tải tiếp các transfer đang chạy lúc app tắt và dọn các file `.skpart` không còn tải tiếp được.

## 9. Port sang Linux/macOS

Từ M6b, `Shore.Desktop` build được cho Linux/macOS (`dotnet publish src/Shore.Desktop -r linux-x64` hoặc `-r osx-arm64`, chạy được cả từ Windows): khi đích không phải Windows, project dùng `net10.0` và không tham chiếu `Platform.Windows`. Core + Engine test chạy trên Linux (WSL Ubuntu): pass hết trừ các test chỉ đúng với Windows (multicast trên địa chỉ loopback riêng, khóa file đang ghi).

| Phần | Windows | Linux/macOS hiện tại | Linux/macOS sau này |
|---|---|---|---|
| Bảo vệ khóa | DPAPI | Thư mục dữ liệu quyền `700` (ADR-014) | libsecret / Keychain |
| Firewall | Rule qua installer | Không làm gì | Hướng dẫn / prompt của hệ thống |
| Thông báo | Windows Toast | Cửa sổ nhỏ của app | libnotify / UserNotifications |
| Phím tắt Gửi nhanh | `RegisterHotKey` | Không có (mở từ tray) | Tùy desktop environment |
| Menu "Gửi bằng…" | Verb trong MSI | Không có | Nautilus script / Finder Quick Action |
| Auto-start | HKLM Run (MSI) | Không có | XDG autostart / LaunchAgent |
| Mark of the Web | ADS `Zone.Identifier` | Không đánh dấu | xattr quarantine (mac) |
| AD | System.DirectoryServices | Không hỗ trợ | LDAP thuần (nếu cần) |
| File đang bị ghi | Mở bị từ chối → sao chép tạm | Không phát hiện được: gửi thẳng, file đổi giữa chừng thì người nhận báo lỗi hash | Như hiện tại |
| Gói cài | MSI | Chưa có | AppImage / .deb, .dmg |

Chưa thử chạy giao diện trên Linux/macOS thật (tray cần StatusNotifier trên Linux; macOS chưa ký số sẽ bị Gatekeeper chặn).
