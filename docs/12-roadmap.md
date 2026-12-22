# 12 — Lộ trình

Mỗi milestone kết thúc bằng một bản **chạy được, demo được**. Trọng tâm là **M1–M3**: thấy nhau, kết nối, gửi file.

## M0 — Nền móng ✅ (2026-09-23)

- Solution + project theo [02 §3](02-architecture.md); build CI.
- Generic Host, Serilog, cấu hình (settings.json + đọc GPO).
- `DeviceIdentity`: khóa P-256, cert tự ký, DPAPI, DeviceId.
- SQLite + migration runner.
- Avalonia shell: cửa sổ chính rỗng, tray, single-instance.

**Xong khi:** mở app thấy DeviceId của mình; đóng/mở lại vẫn giữ nguyên.

## M1 — Thấy nhau (cùng subnet) ✅ (2026-10-01)

- Multicast discovery: announce / heartbeat / reply / bye, nhiều interface, lọc adapter ảo.
- `PeerDirectory`, trạng thái Online/Stale/Offline.
- Màn hình "Xóm" + trạng thái của mình (Online/Bận/Ẩn).
- Chẩn đoán mạng bản đầu.

**Xong khi:** 3 máy cùng subnet thấy nhau trong ≤ 3 giây; rút dây thì máy đó Offline trong ≤ 30 giây.

## M2 — Kết nối & quyền hạn ✅ (2026-10-01)

- Kestrel + mTLS; `PeerConnector`; `GET /hello`.
- **AccessPolicy** (Any / Trusted / GroupMember / Recipient) + rate limit cho Unknown. Viết test cho từng endpoint.
- Kết nối: xin → chấp nhận, mã 6 số, ngắt kết nối, chặn, tên gợi nhớ.
- Manual (thêm máy theo hostname/IP) + Known Endpoints.

**Xong khi:** máy chưa kết nối chỉ gọi được 3 endpoint công khai (có test chứng minh); kết nối được máy khác subnet bằng hostname, và tự thấy lại sau khi khởi động lại app.

## M3 — Gửi & nhận file ⭐ (trọng tâm)

### M3a ✅ (2026-10-01)

- Offer: tạo, giao (kể cả khi người nhận online sau), thu hồi, hết hạn, lưu DB.
- Hộp nhận: tải / bỏ qua / để sau / tải lại / hủy; mở file, mở thư mục.
- Downloader: stream, hash incremental, `.skpart`, **Reconnecting + Range/If-Range tải tiếp** trong cửa sổ 60 giây, Lỗi → Tải lại.
- Người gửi: phục vụ Range/ETag, hash nền có cache, snapshot khi file bị khóa (có hỏi), phát hiện file gốc bị đổi, tối đa 16 stream (vượt thì trả `503 busy`, bên nhận coi như rớt mạng ngắn).
- Gửi nhiều file, thư mục, nhiều người nhận; trùng tên; Mark of the Web; kiểm tra dung lượng.
- UX: kéo thả lên thẻ, Ctrl+click chọn nhiều, menu Gửi file…/Gửi thư mục…, popup góc màn hình khi có file đến, trang Hộp nhận / Đã gửi, badge số offer mới.
- Đo trên loopback (một máy, cùng ổ đĩa): 4 GB trong 34,9 giây tính cả kiểm tra SHA-256 (~117 MB/s trung bình, ~176 MB/s lúc truyền). Kill máy gửi giữa chừng rồi bật lại: bên nhận tải tiếp và checksum khớp.

### M3b ✅ (2026-10-01)

- Click chọn thẻ / Ctrl+click chọn nhiều; `Ctrl+V` gửi file đang copy cho người đã chọn.
- "Chọn file…" tải một phần offer → trạng thái "Đã nhận x/y file", sau đó "Tải phần còn lại". Bên gửi thấy "đã nhận một phần" và offer vẫn mở (receipt `partial`).
- Tự nhận file theo từng liên hệ (menu chuột phải, tối đa 2 GB); offer tự nhận không hiện popup.
- Màn hình Cài đặt "Gửi & nhận": tên hiển thị (đổi là phát presence mới ngay), thư mục nhận, thư mục con theo người gửi, thời hạn offer, thời gian chờ kết nối lại, luôn sao chép tạm. Mục bị GPO khóa thì chỉ đọc.
- Benchmark 10.000 file × 4 KB, cả hai đầu trên một máy: ~69 giây (~145 file/giây), giới hạn bởi việc tạo file của hệ điều hành/antivirus (đo riêng: 290–590 file/giây chỉ phía nhận). Kèm sửa: giới hạn 10.000 **file** (thư mục không tính), checksum long-poll (bỏ chờ 1 giây mỗi file nhỏ), lọc log từng request của ASP.NET Core (110.033 dòng → 22 dòng).
- **Chưa làm:** benchmark LAN 1 Gbps giữa hai máy thật. Windows toast chuyển sang M6 (làm cùng package identity).

**Xong khi:** gửi 20 GB đạt ≥ 90 MB/s và hash khớp; rút dây 20 giây rồi cắm lại thì tải tiếp; rút 2 phút thì báo Lỗi rõ ràng, và [Tải lại] tải tiếp thành công (từ 2026-12-22 `.skpart` được giữ lại cho việc này).

## M4 — Khác subnet tự động & triển khai

### M4a ✅ (2026-10-01)

- **PEX** (chỉ Trusted): liên hệ kể cho nhau peer mình nghe trực tiếp; peer học được chỉ hiện sau khi trả lời probe.
- **Giữ kết nối khác subnet:** peer ngoài subnet đang nghe trực tiếp được probe mỗi 5 giây, nên hai bên không rớt khỏi danh sách sau 30 giây.
- **Bridge:** registry trong RAM, khóa theo chứng chỉ người gọi, lease 60 giây; client long-poll (thay SSE, xem ADR-010), tối đa 3 Bridge. Client biết Bridge qua `caps: ["bridge"]`, PEX và địa chỉ cấu hình (GPO `BridgeAddresses` / Cài đặt). Thẻ hiện "qua cầu nối".
- **Subnet Probe:** dải CIDR (GPO `ProbeSubnets` / Cài đặt), tối đa /22, 100 gói/giây, 10 phút một lần.
- Cài đặt "Máy ở mạng khác" (bật cầu nối, địa chỉ cầu nối, dải IP; GPO `AllowBridge` / `EnableBridge` khóa được), Chẩn đoán hiện trạng thái cầu nối.
- Test trên loopback: PEX, Bridge end-to-end (đăng ký → thấy nhau → rời là biến mất), registry (version, lease, long-poll), quét dải IP.

### M4b ✅ (2026-10-02)

- MSI per-machine bằng WiX v5 (`deploy/build-msi.ps1`): app self-contained, shortcut Start menu, rule firewall theo chương trình (Domain + Private), tự khởi động xuống tray, tham số `AUTOSTART` / `FIREWALL_RULES` / `DOWNLOAD_DIR` / `BRIDGE_ADDRESSES`, đóng app đang chạy khi nâng cấp/gỡ.
- ADMX + ADML (en-US, vi-VN) cho 10 chính sách app đang đọc (sau thêm `DisableGroups`, `AuditLog`).
- **Chưa làm:** Authenticode (chưa có chứng chỉ, xem [11 §7](11-windows-deployment.md)); lab 2 subnet trên máy thật; cài thử MSI trên máy sạch.

**Xong khi:** 2 subnet thấy nhau sau một lần Kết nối bắc cầu, hoặc ngay lập tức nếu có Bridge.

## M5 — Nhóm ✅ (2026-10-02)

- `GroupStore` (nhóm, thành viên, yêu cầu; kiểm tra "cùng nhóm") + `GroupService` (Host: tạo, đổi tên, đóng, duyệt/từ chối, loại, mời; thành viên: xin vào, rời, long-poll danh sách — ADR-011).
- Quyền "Trusted hoặc cùng nhóm" cho offer có `groupId`; người bị loại mất quyền ngay khi danh sách cập nhật.
- Nhóm quảng bá trong presence (`groups`), "Nhóm trong mạng" → [Xin vào]; địa chỉ thành viên → probe, nên thấy nhau khác subnet.
- UI trang Nhóm: tạo, thẻ nhóm (thành viên online, yêu cầu chờ duyệt, Gửi file cho nhóm, Mời…, Đổi tên, Đóng, Rời), lời mời, thông báo; popup yêu cầu vào nhóm / lời mời; kéo file vào nhóm → chọn người nhận; thẻ "Xóm" của người cùng nhóm gửi được file; badge.
- GPO `DisableGroups` (+ ADMX).
- Sau M5 (2026-11-01): mục "Mời vào nhóm…" trên thẻ người ở trang Xóm (PC).
- **Chưa làm:** thử với nhóm 6 máy thật.

Kế hoạch ban đầu:

- `GroupHostService` / `GroupMemberService`, SSE.
- Tạo nhóm, hiện trong mạng, xin vào → duyệt, Host mời → đồng ý, rời / loại / đóng.
- Quyền "cùng nhóm" cho offer; gửi cho nhóm (chọn người nhận); cache thành viên khi Host offline.
- Nhóm là nguồn discovery (địa chỉ thành viên khác subnet).

**Xong khi:** nhóm 6 máy (có máy khác subnet) gửi file cho nhau không cần Kết nối từng cặp; Host tắt thì vẫn gửi được; người bị loại không gửi được nữa.

## M6 — Hoàn thiện

### M6a ✅ (2026-10-05)

- Windows toast không cần package identity (ADR-012): file gửi đến [Tải] [Bỏ qua] [Xem], xin vào nhóm [Duyệt] [Từ chối], lời mời [Đồng ý] [Từ chối]; toast bị tắt thì dùng cửa sổ nhỏ như cũ.
- Cửa sổ **Gửi nhanh**: phím tắt `Ctrl+Alt+S` (tắt được trong Cài đặt), menu tray; thả/chọn file, chọn liên hệ + người cùng nhóm (gửi gần đây ở trên), một offer cho mỗi nhóm.
- Menu chuột phải **"Gửi bằng Shore…"** (verb cổ điển do MSI ghi, file + thư mục), `--send`; app đang chạy gom các mục vào một cửa sổ.
- Interface `INotifier`, `IGlobalHotkey` trong Core (cho bản Linux/macOS sau này).
- **Chưa làm:** menu cấp 1 trên Windows 11 (cần ký số); thử trên máy thật: toast, menu Explorer sau khi cài MSI, chọn 100+ file.

### M6b ✅ (2026-10-12)

- **AD mức 1** ([13](13-active-directory.md) §2): tên thật, phòng ban, ảnh (cache khi offline); presence `dept` + `av`, `GET /hello/avatar`, Bridge chuyển tiếp; thẻ hiện ảnh + phòng ban, Xóm xếp theo phòng ban, ô tìm người. Mức 2 đã có từ M4b.
- **Sao lưu/khôi phục danh tính** ([04](04-identity-security.md) §1.1, ADR-013): file `.skbackup` có mật khẩu (khóa + liên hệ + nhóm), khôi phục áp dụng khi app khởi động lại.
- **Chuẩn bị port Linux/macOS** ([02](02-architecture.md) §9, ADR-014): Desktop build `net10.0` khi đích không phải Windows; khóa trong thư mục quyền 700; cross-publish `linux-x64` / `osx-arm64` được; Core + Engine test chạy trên WSL Ubuntu.
- **Chưa làm:** AD trên domain thật (chỉ test bằng dữ liệu giả), mức 3–4 (cần AD CS); chạy giao diện trên Linux/macOS thật, libsecret / Keychain, gói cài Linux/macOS; tìm theo email.

### Nhật ký kiểm tra ✅ (2026-10-23)

- GPO `AuditLog` (+ ADMX): ghi vào Windows Event Log (Application, nguồn `Shore`, MSI đăng ký) gửi/nhận file kèm SHA-256, từ chối, liên hệ, vào/rời nhóm ([11 §9](11-windows-deployment.md)). Không ghi nội dung tin nhắn.
- **Chưa làm:** cài MSI thật rồi gom sự kiện bằng Windows Event Forwarding.

## M7 — Android ✅ (A0–A6, 2026-10-16)

Xem [14](14-android.md): A0 spike trên điện thoại thật (mTLS, multicast) → A1 tách Engine khỏi ASP.NET Core → A2 nhận file → A3 gửi từ menu Chia sẻ → A4 chạy nền & thông báo → A5 nhóm → A6 phát hành APK.

- Sau A6 (2026-10-19 → 10-20): nghe / phát âm thanh, quét mã QR để Kết nối, gửi chữ đã chép, tự gửi ảnh, widget màn hình chính.
- Sau A6 (2026-11-01): "Chạy nền" tự chạy lại sau khi khởi động lại máy (chưa thấy chạy trên máy thật: Nubia chặn app ngoài danh sách của hãng, [14](14-android.md) A4).
- Giữ service đủ 30 phút liên tục: đạt (2026-12-20, Nubia làm Host, tắt màn hình 30 phút, [20 §7](20-phone-host.md)).
- **Chưa làm:** quyền mạng LAN của Android 17; chạy workflow phát hành trên GitHub.

## M8 — Tin nhắn ✅ (C1–C5, 2026-10-21)

Xem [15](15-chat.md): C1 Engine văn bản → C2 giao diện (PC: trang Tin nhắn; điện thoại: gộp Hộp nhận + Đã gửi thành tab File, thêm tab Tin nhắn) → C3 tin nhắn thoại → C4 thẻ file trong hội thoại, xóa, hoàn thiện → C5 chat nhóm ([16](16-group-chat.md)).

## Dọn giao diện (U5–U7)

Xem [17](17-ui-cleanup.md): U5 gom chỗ trùng (văn bản chỉ ở Tin nhắn, Hộp nhận + Đã gửi thành trang File, máy mình một chỗ) → U6 văn bản trống → U7 làm gọn từng trang (danh sách File chia ngày + lọc, bớt chữ, Âm thanh "Nâng cao", Cài đặt chia mục).

## Kiểm thử (xuyên suốt)

| Loại | Nội dung |
|---|---|
| Unit | DeviceId, mã 6 số, sanitize đường dẫn, máy trạng thái offer/tải, AccessPolicy |
| Integration | Nhiều Engine trong 1 process trên loopback, discovery giả lập |
| Bảo mật | Mọi endpoint bị gọi bởi Unknown / thành viên đã bị loại / người không có trong recipients → phải `403` |
| Fault injection | Ngắt mạng 5s / 30s / 120s giữa chừng, đổi IP người gửi, file nguồn đổi, đĩa đầy, hash sai |
| Mạng thật | Lab 2 VLAN |
| Hiệu năng | 1 Gbps / 2.5 Gbps; 1 × 50 GB; 50.000 file nhỏ |
| UX | Thử với 3–5 người dùng thật sau M3 |
