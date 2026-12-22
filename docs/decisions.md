# Quyết định kiến trúc (ADR)

Mỗi mục: **Bối cảnh → Quyết định → Hệ quả**. Trạng thái: `Đề xuất` / `Chấp nhận` / `Thay thế`.

---

## ADR-001 — Thuần P2P, không có server riêng

**Trạng thái:** Chấp nhận (v0.2, thay thế bản v0.1 "Node tùy chọn")

**Bối cảnh:** Ban đầu có ý tưởng Node chạy dạng Windows Service. Người dùng muốn mô hình ngang cấp hoàn toàn: ai mở nhóm hoặc khởi tạo kết nối thì máy đó điều phối.

**Quyết định:** Một app duy nhất. Vai trò theo hành động: người gửi phục vụ file của mình, Group Host (người tạo nhóm) quản lý thành viên, Bridge (tùy chọn, bật trên bất kỳ client nào).

**Hệ quả:**
- ✅ Không phải vận hành server, không có điểm lỗi chung.
- ✅ Một sản phẩm, một installer.
- ❌ Người nhận chỉ tải được khi người gửi online; không duyệt thành viên mới được khi Host offline.
- ❌ Khác subnet cần một lần bắc cầu, trừ khi có Bridge.

---

## ADR-002 — Avalonia cho UI

**Trạng thái:** Chấp nhận

**Bối cảnh:** Windows trước, Linux/macOS sau. UI là trọng tâm sản phẩm.

**Quyết định:** Avalonia + CommunityToolkit.Mvvm. Tính năng riêng Windows (toast, Explorer, AD) đặt sau interface trong `Platform.Windows`.

**Hệ quả:** ✅ Một code UI cho mọi OS. ❌ Toast và menu Explorer phải làm riêng cho từng OS.

---

## ADR-003 — Discovery nhiều lớp, không cần server

**Trạng thái:** Chấp nhận

**Bối cảnh:** Có máy khác subnet. Multicast không qua router. Không có server.

**Quyết định:** Multicast + Known Endpoints + PEX + Group Host + Bridge (tùy chọn) + Subnet Probe + Manual, hợp nhất trong `PeerDirectory`. Danh tính luôn xác minh bằng mTLS.

**Hệ quả:** ✅ Cùng subnet không cần cấu hình; khác subnet chỉ cần bắc cầu một lần, hoặc tự động nếu có Bridge. ❌ Nhiều code discovery, cần lab nhiều subnet để test.

---

## ADR-004 — Nhóm chỉ là danh sách thành viên do Host quản lý

**Trạng thái:** Chấp nhận (v0.3, thay thế "Host giữ mục chia sẻ" của v0.2 và mô hình phân tán của v0.1)

**Bối cảnh:** Người dùng muốn đơn giản: ai muốn vào thì xin, Host duyệt; người gửi quyết định gửi cho ai.

**Quyết định:** Nhóm **không chứa file**. Host chỉ quản lý thành viên (xin vào → duyệt, mời → đồng ý, loại, đóng) và phát sự kiện qua SSE. Gửi trong nhóm = một Offer mà người gửi chọn người nhận từ danh sách thành viên. Thành viên cache danh sách để vẫn gửi được khi Host offline.

**Hệ quả:** ✅ Rất đơn giản; một cơ chế gửi duy nhất. ✅ Host offline không làm tê liệt nhóm. ❌ Người vào nhóm sau không thấy file đã gửi trước đó (đúng ý đồ: người gửi quyết định).

---

## ADR-005 — ECDSA P-256 cho danh tính thiết bị

**Trạng thái:** Chấp nhận

**Quyết định:** P-256 cho cert TLS; DeviceId = SHA-256(SPKI). Có sẵn trong BCL, không cần thư viện ngoài.

---

## ADR-006 — MSI (WiX)

**Trạng thái:** Chấp nhận

**Quyết định:** Một MSI per-machine có tham số, tạo rule firewall, phân phối bằng GPO/Intune. Không có bản per-user (M4b). Dùng **WiX v5**: v6 không thêm gì cần cho gói này (upgrade code không bắt buộc, WixUI không custom action, thay đổi Burn) nhưng kèm Open Source Maintenance Fee và bước chấp nhận EULA khi build. Chưa ký Authenticode (chưa có chứng chỉ).

**Hệ quả:** ✅ Hợp môi trường doanh nghiệp. ✅ Ai build từ mã nguồn cũng không vướng điều khoản phí. ❌ Không tự cập nhật, cập nhật qua kênh IT. ❌ Máy không có quyền admin thì không cài được. ❌ Chưa ký nên SmartScreen cảnh báo.

---

## ADR-007 — Gửi file: Offer do người gửi sở hữu, người nhận tự tải, nối lại trong phiên

**Trạng thái:** Chấp nhận (v0.3)

**Bối cảnh:** Người dùng xác định: người gửi là chủ file và chọn gửi cho ai; người nhận thấy file và tự quyết; gửi là copy, nhận xong là vĩnh viễn; rớt mạng ngắn thì chạy tiếp, không nối lại được thì fail.

**Quyết định:**
- **Offer** = file + danh sách người nhận, mở đến khi thu hồi / hết hạn (mặc định 24 giờ). Dùng chung cho 1–1, nhiều người, nhóm.
- Người nhận thấy offer trong **Hộp nhận**; tải hết / chọn file / bỏ qua / để sau.
- Người nhận `GET` stream. Rớt mạng → **Reconnecting**, thử lại với backoff, tải tiếp bằng `Range` + `If-Range/ETag` trong **cửa sổ 60 giây**. Quá thì Failed, [Tải lại] nếu offer còn mở.
- ~~Quá cửa sổ thì xóa `.skpart`; tiến độ chỉ giữ trong bộ nhớ, không tải tiếp qua lần khởi động lại.~~ Đổi 2026-12-22: giữ `.skpart`, mở lại app thì tự tải tiếp ([06 §5](06-file-transfer.md)), vì điện thoại hay tắt app giữa chừng file lớn.
- Người gửi đọc thẳng file gốc (Q14); snapshot khi file bị khóa ghi hoặc khi người dùng bật "luôn sao chép tạm". Hash tính một lần phía gửi (cache), incremental phía nhận.

**Hệ quả:**
- ✅ Chịu được rớt Wi-Fi, đổi mạng, lag ngắn mà không cần lưu trạng thái xuống đĩa.
- ✅ Một cơ chế cho mọi kiểu gửi.
- ❌ Thoát app giữa chừng thì phải tải lại từ đầu. Chấp nhận được.

---

## ADR-009 — Mặc định từ chối với peer chưa tin cậy

**Trạng thái:** Chấp nhận (v0.3)

**Bối cảnh:** Mạng cho phép kết nối thẳng giữa các VLAN (Q2), nên mọi máy trong công ty đều chạm được tới API của app.

**Quyết định:** Mỗi endpoint khai báo mức quyền tối thiểu. Peer Unknown chỉ được: xem presence, `GET /hello`, **xin kết nối**, **xin vào nhóm** (có giới hạn tần suất). Gửi file cần Trusted hoặc cùng nhóm. PEX chỉ cho Trusted. Tải file cần nằm trong danh sách người nhận. Bỏ chính sách "cho người lạ gửi file".

**Hệ quả:** ✅ Bề mặt tấn công nhỏ; không spam file được. ❌ Lần đầu gửi cho ai đó phải Kết nối trước (1 bước chấp nhận), hoặc vào chung nhóm.

---

## ADR-008 — Tích hợp AD qua chứng chỉ (attestation), không qua Kerberos

**Trạng thái:** Hoãn: công ty chưa có AD CS (Q13, 2026-10-23)

**Bối cảnh:** App chạy trong phiên người dùng trên nhiều máy, không có SPN, nên Kerberos ngang hàng không khả thi, còn NTLM đang bị loại bỏ.

**Quyết định:** Giữ khóa thiết bị cho mTLS. Nếu có AD CS, thêm bước attestation: ký `{deviceId, nonce}` bằng cert người dùng do AD CS cấp và xác minh chain tới Root CA công ty. Chi tiết ở [13](13-active-directory.md).

**Hệ quả:** ✅ Bỏ được bước so mã; chặn được máy ngoài domain. ❌ Cần IT cấu hình AD CS template + auto-enrollment.

---

## ADR-010 — Bridge dùng long-poll thay cho SSE

**Trạng thái:** Chấp nhận (M4a)

**Bối cảnh:** Thiết kế ban đầu đẩy thay đổi registry của Bridge qua SSE. App đã có long-poll ở hai chỗ (quyết định kết nối, checksum) và mọi request đi qua cùng một `PeerClient` (mTLS, thử nhiều địa chỉ, timeout từng lần).

**Quyết định:** `GET /bridge/peers?since=<version>&wait=<giây>`: có thay đổi sau `since` thì trả ngay (gộp lô 1 giây), không thì chờ tối đa 25 giây. Phiên bản bắt đầu từ thời điểm Bridge khởi động, nên client giữ version cũ sau khi Bridge khởi động lại sẽ nhận lại toàn bộ. Bản ghi xóa được nhớ 5 phút; tụt xa hơn cũng nhận toàn bộ.

**Hệ quả:**
- ✅ Một kiểu request, không cần parser SSE hay giữ stream; đứt kết nối thì request sau tự đồng bộ lại.
- ✅ Client dùng chính vòng long-poll để làm mới các peer học từ Bridge, nên không cần heartbeat riêng.
- ❌ Mỗi client mở lại request khoảng 25 giây một lần (300 client ≈ 12 request/giây), không đáng kể.

---

## ADR-011 — Nhóm: thành viên long-poll Host, lời mời là duyệt trước

**Trạng thái:** Chấp nhận (M5)

**Bối cảnh:** Thiết kế ban đầu: Host đẩy sự kiện qua SSE và gọi ngược tới người xin (`/joined`, `/join-declined`) hoặc người được mời (`/join`). Như vậy Host phải gọi được tới từng thành viên, phải tự thử lại khi họ offline, và thêm 4 endpoint cùng logic SSE.

**Quyết định:**
- Thành viên và người đang xin **cùng một endpoint** `GET /groups/{id}/state?since=&wait=` (long-poll như Bridge, ADR-010). Kết quả: danh sách (thành viên), `pending`, `declined`, hoặc `404` (không liên quan / bị loại / nhóm đóng).
- Lời mời = Host ghi sẵn yêu cầu `invited` (duyệt trước) rồi báo người được mời. Đồng ý = gửi yêu cầu vào nhóm như thường; Host thấy `invited` thì cho vào ngay.
- Phiên bản danh sách bắt đầu từ thời điểm Host khởi động, nên thành viên giữ version cũ sau khi Host khởi động lại sẽ nhận lại danh sách.

**Hệ quả:**
- ✅ Chỉ cần thành viên gọi được tới Host (giống mọi thứ khác: người nhận tải từ người gửi). Người xin offline lúc được duyệt vẫn biết khi mở lại app.
- ✅ 3 endpoint trên Host + 1 trên người được mời, không có SSE.
- ❌ Đổi trạng thái online của thành viên không đẩy ngay; thành viên lấy địa chỉ mới ở lần poll kế tiếp (≤ 20 giây). Online/offline trên UI lấy từ discovery của chính mình nên không bị ảnh hưởng.

---

## ADR-012 — Toast và menu Explorer không cần package identity

**Trạng thái:** Chấp nhận (M6a)

**Bối cảnh:** Kế hoạch ban đầu dùng sparse MSIX để có package identity, từ đó có toast "chuẩn" và menu cấp 1 trên Windows 11 (`IExplorerCommand`). Sparse package chỉ đăng ký được khi có chữ ký từ chứng chỉ máy tin cậy; dự án chưa ký số (11 §7). Cài cert tự ký vào máy người dùng thì đổi một lỗ hổng lấy một tính năng.

**Quyết định:**
- Toast: đăng ký app id `Shore` (tên + icon) dưới `HKCU\Software\Classes\AppUserModelId`, gửi toast bằng WinRT (`ToastNotificationManager`, TFM `net10.0-windows10.0.19041.0`). Nút bấm về qua sự kiện `Activated` khi app đang chạy; không đăng ký COM activator. Không hiện được toast (bị tắt, lỗi) → cửa sổ nhỏ như cũ.
- Explorer: verb cổ điển `HKLM\Software\Classes\{*,Directory}\shell\Shore.Send` (do MSI ghi, `MultiSelectModel=Player`) → `Shore.exe --send "<path>"`. Mỗi mục một tiến trình; tiến trình phụ chuyển đường dẫn cho bản đang chạy qua named pipe, bản đang chạy gom vào một cửa sổ Gửi nhanh.
- MSI dùng codepage 65001 để ghi được chữ tiếng Việt vào registry.

**Hệ quả:**
- ✅ Không cần chứng chỉ; chạy cả khi `dotnet run`.
- ✅ Chạy trên Windows 10 và 11 như nhau.
- ❌ Windows 11: menu nằm trong "Show more options".
- ❌ Bấm toast sau khi đã thoát app không làm gì; vì vậy app xóa toast của mình khi thoát.
- ❌ Chọn nhiều file trong Explorer → nhiều tiến trình khởi động ngắn (mỗi tiến trình vài trăm ms trước khi chuyển cho bản đang chạy).
- ❌ Bản projection WinRT làm app nặng thêm ~25 MB (trước nén).
- Khi có chữ ký số: thêm sparse MSIX cho menu mới của Windows 11, giữ verb cổ điển cho Windows 10.

---

## ADR-013 — Sao lưu danh tính: file mã hóa bằng mật khẩu, khôi phục khi khởi động lại

**Trạng thái:** Chấp nhận (M6b)

**Bối cảnh:** Cài lại Windows hoặc đổi máy thì DPAPI không giải mã được khóa cũ, DeviceId đổi, mọi người phải Kết nối lại và vào lại nhóm. Danh tính đang được Kestrel, client mTLS, presence và nhóm dùng suốt lúc app chạy.

**Quyết định:**
- File `.skbackup`: `SKBK`, phiên bản, số vòng PBKDF2-SHA256 (600.000), salt, nonce + tag AES-256-GCM (phần đầu file được xác thực cùng), rồi JSON: khóa PKCS#12, liên hệ + máy bị chặn, nhóm.
- Khôi phục không thay danh tính khi app đang chạy: bản đã mở được ghi tạm (`restore.pending`, mã hóa bằng `ISecretProtector`), app khởi động lại, engine áp dụng nó sau khi nạp kho liên hệ/nhóm và trước khi nạp danh tính. Áp dụng lỗi thì đổi tên file thành `.failed-…` để không lặp lại mỗi lần mở app.

**Hệ quả:**
- ✅ Không dịch vụ nào thấy danh tính đổi giữa chừng; không cần làm mới cert của Kestrel hay `HttpClient`.
- ✅ Dùng được trên mọi hệ điều hành (không phụ thuộc DPAPI).
- ❌ Phải khởi động lại app.
- ❌ Offer đang mở do danh tính cũ gửi đi không tải được nữa (người nhận ghim DeviceId cũ).

---

## ADR-014 — Linux/macOS: khóa thiết bị bảo vệ bằng quyền thư mục

**Trạng thái:** Chấp nhận (M6b, tạm thời)

**Bối cảnh:** Chuẩn bị port cần `ISecretProtector` ngoài Windows. libsecret (D-Bus) và Keychain mỗi cái là một tích hợp riêng, chưa thử được trên máy thật.

**Quyết định:** `OwnerOnlyFolderProtector` không mã hóa; thư mục dữ liệu được tạo với quyền `700`, giống `~/.ssh`. Thay bằng libsecret / Keychain khi làm bản Linux/macOS thật.

**Hệ quả:** ✅ Build và chạy được ngay, test được trên WSL. ❌ Root hoặc bản sao lưu toàn ổ đĩa đọc được khóa; chấp nhận cho giai đoạn chuẩn bị.

---

## ADR-015 — Server HTTPS riêng cho peer API (MiniHttpServer)

**Trạng thái:** Chấp nhận (A1)

**Bối cảnh:** Kestrel / ASP.NET Core không chạy trên Android ([14](14-android.md) R1), mà Engine phải dùng chung cho desktop và Android. API của Shore nhỏ (19 route, JSON, `Range`, long-poll) và chỉ chính app gọi.

**Quyết định:**
- Route và kiểm tra quyền chuyển từ minimal API + middleware sang `PeerApi` (không phụ thuộc server). Handler nhận `PeerRequest`, trả `PeerResponse` (JSON, problem, rỗng, file).
- `MiniHttpServer`: HTTP/1.1 tối giản trên `SslStream` (mTLS bắt buộc), đủ cho những gì `PeerClient` gửi. Là server mặc định của Engine.
- Kestrel giữ ở project riêng `Shore.Engine.Kestrel`, chỉ chuyển request sang `PeerApi`; test chạy với cả hai.

**Hệ quả:**
- ✅ Engine chạy được trên Android; một bộ route + quyền cho mọi nền tảng.
- ✅ Nhanh hơn Kestrel trên loopback, dừng nhanh (không chờ long-poll).
- ❌ Tự giữ phần phân tích HTTP: chỉ HTTP/1.1, một range, không nén. Đủ cho client của chính mình; không dùng cho trình duyệt.

---

## ADR-016 — Không chuyển hộ tin của người đã rời hay bị loại khỏi nhóm

**Trạng thái:** Chấp nhận (2026-10-22, C5; bổ sung 2026-10-31). Phần chuyển hộ hết hiệu lực từ G1 (2026-12-20), khi nhóm P2P bỏ hẳn chuyển hộ ([ADR-017](decisions.md)); phần đánh dấu tin lọt vẫn giữ.

**Bối cảnh:** Thành viên kéo tin còn thiếu từ nhau ([16 §3.6](16-group-chat.md)). Mỗi tin ký bằng khóa tác giả nên người chuyển không sửa được nội dung, nhưng giờ gửi do tác giả tự ghi. Một người đã bị loại, cùng phe với một thành viên còn lại, có thể ký tin mới, ghi lùi giờ về lúc còn trong nhóm, rồi nhờ thành viên kia đưa vào lịch sử. Chữ ký vẫn đúng, nên không ai phân biệt được với tin thật.

**Quyết định:**
- Tin chuyển hộ chỉ được nhận khi tác giả **đang là thành viên** theo danh sách của máy nhận. Tin của người đã rời hay bị loại không bao giờ được chuyển hộ, kể cả tin gửi khi họ còn trong nhóm. Máy nhận ghi log người chuyển.
- Tin người đó gửi **thẳng** lọt vào một máy chưa biết họ bị loại (Host loại người khi không ai online, rồi tắt máy) thì không xóa: khi máy biết, tin được **giữ và đánh dấu** "Gửi lúc người này không còn trong nhóm" (2026-10-31, trước đó là xóa), và cũng không bao giờ được chuyển hộ, kể cả sau khi người đó được cho vào lại.
- Nhóm cần kín hẳn thì bật "Chỉ nhắn khi Host online" ([16 §3.7](16-group-chat.md)).

**Đã cân nhắc và bỏ:**
- **Giấy thành viên có hạn** (Host ký, thành viên trình khi gửi): kín, nhưng Host tắt quá hạn là cả nhóm không nhắn được.
- **Server đứng giữa**: kín vì mọi tin đi qua một chỗ biết ai còn trong nhóm, nhưng đi ngược nguyên tắc không có server, và server tắt thì nhóm cũng tắt.
- **Không giữ lịch sử**: không vá được gì, vì chỗ hở là tin gửi thẳng, không phải lịch sử; lại làm người offline lỡ tin.

**Hệ quả:**
- ✅ Người bị loại không chen được tin giả vào lịch sử của nhóm, kể cả khi ghi lùi giờ.
- ✅ Tin lọt vào lúc danh sách chưa cập nhật vẫn đọc được nhưng có nhãn, và không lan sang máy khác.
- ❌ Người mới vào không thấy tin cũ của người đã rời.
- ❌ Máy bị lỡ tin của một người, nếu người đó rời trước khi máy kịp kéo, thì không bao giờ nhận được tin đó. Máy đã có tin từ trước thì vẫn giữ và hiện như cũ.

## ADR-017 — Máy chủ nhóm tùy chọn; nhóm P2P bỏ chuyển hộ

**Trạng thái:** Chấp nhận (2026-12-20). Phần nhóm P2P xong ở G1 (2026-12-20); máy chủ nhóm xong tới G5 (2026-12-22), còn thử thật (G6), mã hóa đầu-cuối (G7). Chi tiết ở [23](23-group-server.md).

**Bối cảnh:** Thử ba máy và đọc lại code (2026-12-20) cho thấy chat nhóm P2P không bảo đảm được tin tới đủ và đúng: file chỉ tải được từ người gửi, chuyển hộ chỉ phục vụ 30 ngày / 1.000 tin và lỡ thì không báo, máy chưa biết ai vừa bị loại vẫn nhận tin của người đó. Một số khách hàng cần chat nhóm thông suốt; số khác không có ai lo một máy luôn bật. ADR-016 từng bỏ phương án "server đứng giữa" vì đi ngược ADR-001.

**Quyết định:**
- **Máy chủ nhóm là tùy chọn.** Một bản Shore chạy không giao diện trên máy luôn bật làm Host, hòm thư (số thứ tự, giữ tin) và kho file cho các nhóm tạo trên nó. Không có máy chủ thì app chạy như nay; có máy chủ thì mỗi nhóm vẫn chọn P2P hay máy chủ. ADR-001 giữ nguyên cho mọi thứ khác: mặc định không có server, 1-1 và gửi file 1-1 vẫn P2P.
- Máy chủ không tự quyết thành viên: chủ nhóm ký lệnh, máy chủ thực thi.
- Máy chủ tắt thì nhóm trên nó chỉ đọc; **không** quay về P2P.
- **Nhóm P2P bỏ chuyển hộ**: tin chỉ đi thẳng từ tác giả, tác giả giữ hàng đợi tới khi người nhận online. Mọi tính năng khác của nhóm P2P giữ nguyên, kể cả "Chỉ nhắn khi Host online".

**Đã cân nhắc và bỏ:**
- **Buộc Host online 24/24**: không ép được với PC hay điện thoại; thực chất là bắt mọi nhóm bật "Chỉ nhắn khi Host online", làm nhóm do điện thoại làm Host gần như không dùng được.
- **Nhóm P2P chỉ ai đang online mới nhận**: laptop ngủ hay điện thoại rớt Wi-Fi một nhịp là lỡ tin; không vá được lỗ nào mà hàng đợi của tác giả mở ra.
- **Máy chủ tắt thì quay về P2P**: mở lại đúng các lỗ máy chủ vừa đóng.

**Hệ quả:**
- ✅ Nhóm có máy chủ: không lỡ tin, một thứ tự, "Đã nhận" chính xác, người bị loại mất quyền ngay, file còn tải được khi người gửi đã tắt máy.
- ✅ Nhóm P2P đơn giản hơn: mỗi tin nhận được là do chính tác giả gửi tới; bỏ được index / fetch và cửa sổ lịch sử.
- ❌ Nhóm P2P: tác giả và người nhận không cùng online thì lỡ tin; người mới vào không thấy tin cũ.
- ❌ Nhóm có máy chủ: cần một máy bật 24/24 có người quản trị; máy chủ đọc được tin và file của các nhóm trên nó cho tới khi có mã hóa đầu-cuối (G7, sau các tính năng cơ bản); máy chủ tắt thì nhóm đứng.

