# 23 — Máy chủ nhóm, và nhóm P2P không chuyển hộ (G1–G7)

> Trạng thái: **G1–G3 xong** (2026-12-20), **G4, G5 xong** (2026-12-22): nhóm P2P bỏ chuyển hộ; máy chủ chạy được và được tìm thấy; tạo và quản trị nhóm trên máy chủ; tin nhắn và file của nhóm đi qua máy chủ. **G6 làm được một phần** (2026-12-22, §10); G7 là **kế hoạch**. Hướng đã chốt với người dùng: nhóm P2P giữ nguyên mọi tính năng trừ chuyển hộ; **máy chủ nhóm là tùy chọn** cho khách hàng cần chat nhóm thông suốt. Các câu hỏi đã chốt ở §9. Quyết định ghi ở [ADR-017](decisions.md).

## Có nên dựng máy chủ nhóm?

**Máy chủ không bắt buộc.** Không có máy chủ, Shore vẫn đủ mọi tính năng như bây giờ: gửi file, chat 1-1, nhóm P2P, Phát âm thanh. Công ty, phòng ban hay một nhóm người dùng tự quyết có dựng hay không. Đã có máy chủ thì mỗi lần tạo nhóm vẫn chọn được: nhóm P2P hay nhóm trên máy chủ.

**Dựng máy chủ thì được thêm gì** (cho các nhóm tạo trên máy chủ):

| Với nhóm P2P | Với nhóm có máy chủ |
|---|---|
| Người gửi và người nhận phải cùng online một lúc thì tin mới tới | Tin không mất, dù người nhận vắng cả tuần |
| Người mới vào không thấy tin cũ | Người mới thấy lại tin cũ (theo chính sách giữ của máy chủ) |
| File chỉ tải được khi người gửi còn mở máy, tối đa 24 giờ | File vẫn tải được khi người gửi đã tắt máy, trong thời hạn máy chủ giữ |
| Người bị loại có thể còn lọt tin tới máy chưa biết tin loại | Bị loại là mất quyền ngay, ở mọi máy |
| Máy ở mạng khác phải thấy được nhau | Chỉ cần mỗi máy gọi được máy chủ |
| Tin thoại gửi riêng cho từng người, tốn mạng của người gửi | Gửi lên một lần, máy chủ phát |
| "Đã nhận" đúng với những gì đi thẳng; thứ tự theo đồng hồ từng máy | "Đã nhận" chính xác, mọi máy cùng một thứ tự |

**Phải trả gì:**

- Một máy **bật 24/24** trong LAN và có người quản trị: cài, cập nhật, sao lưu, lo ổ đĩa.
- Máy chủ tắt thì các nhóm trên nó **chỉ đọc** cho tới khi máy chủ bật lại (không mất tin). Nhóm P2P không bị ảnh hưởng.
- Máy chủ **đọc được** tin và file của các nhóm trên nó; ai vào được ổ đĩa máy chủ là đọc được. Mã hóa đầu-cuối sẽ thêm sau (G7), khi đó máy chủ chỉ giữ bản mã.
- Máy nào không gọi được máy chủ (Wi-Fi khách, VLAN chặn) thì không nhắn được trong các nhóm đó.

**Nên dựng khi:** nhóm làm việc lâu dài, có người hay vắng (điện thoại, laptop đi công tác), cần chắc chắn không lỡ tin hay file, hoặc cần loại người là mất quyền ngay. **Không cần** cho nhóm tạm, nhóm trong một phòng, hay nơi không có ai lo một máy bật suốt.

## 1. Mục tiêu

| Làm | Không làm |
|---|---|
| Nhóm P2P: bỏ chuyển hộ (thành viên kéo tin thiếu từ nhau, [16 §3.6](16-group-chat.md)); mọi tính năng khác giữ nguyên, kể cả "Chỉ nhắn khi Host online" | Bắt mọi công ty dựng máy chủ: không có máy chủ thì app vẫn chạy như bây giờ |
| Máy chủ nhóm: một máy luôn bật trong LAN làm Host, hòm thư và (tùy chọn) kho file cho các **nhóm có máy chủ** | Quay về P2P khi máy chủ tắt: làm vậy là mở lại các lỗ máy chủ vừa đóng |
| Nhóm có máy chủ: không lỡ tin, một thứ tự cho mọi máy, biết chính xác ai đã nhận, người bị loại mất quyền ngay | Mã hóa đầu-cuối trong G2–G6: làm sau, ở G7 (§9 Q4) |
| Chạy máy chủ không cần giao diện (Windows Service), cấu hình bằng GPO như Bridge | Chat 1-1, gửi file 1-1, Phát âm thanh: vẫn P2P, không đi qua máy chủ |

## 2. Hiện nay

Chat nhóm gửi thẳng từ tác giả tới từng thành viên, ai lỡ thì kéo từ thành viên khác ([16 §3](16-group-chat.md)); file nhóm là offer do người gửi phục vụ ([16 §6.3](16-group-chat.md)). Đọc lại code và thử ba máy (2026-12-20, [20 §7](20-phone-host.md)) cho thấy các chỗ yếu:

1. File chỉ tải được từ người gửi: người gửi tắt máy thì không ai tải được, hết hạn sau 24 giờ, người vào sau không thấy.
2. Lỡ tin không báo: chuyển hộ chỉ phục vụ 30 ngày / 1.000 tin gần nhất (`HistoryWindow`).
3. Chỉ gửi tới máy discovery đang thấy Online (`SendAllPendingAsync`).
4. Máy chưa biết ai vừa bị loại vẫn nhận tin của người đó ([16 §3.6](16-group-chat.md) "Còn hở").
5. Tin thoại nhân theo số người; "Đã nhận" của tin chuyển hộ là điều tác giả biết muộn; thứ tự dựa vào đồng hồ từng máy.
6. Người bị loại mà vẫn là liên hệ thì vẫn tải được file nhóm cũ (`CanExchangeFiles` = `Trusted || IsMember`).
7. 📎 trong hội thoại nhóm gửi ngay cho cả nhóm, không hỏi lại (sự cố khi thử, 2026-12-20).

Mục 6 và 7 sửa riêng, không cần máy chủ: xong ở G1 (2026-12-20).

## 3. Hai loại nhóm

| | Nhóm P2P (sau G1) | Nhóm có máy chủ |
|---|---|---|
| Ai giữ danh sách thành viên | Host (một máy người dùng) | Máy chủ, theo lệnh chủ nhóm ký (§5.2) |
| Tin đi đường nào | Tác giả gửi thẳng từng thành viên | Tác giả gửi một lần lên máy chủ, máy chủ phát |
| Người nhận offline | Tác giả giữ tin, gửi khi hai bên cùng online | Máy chủ giữ; về online thì lấy phần thiếu theo số thứ tự |
| Tác giả tắt máy trước khi người nhận online | **Lỡ** (không chuyển hộ) | Không lỡ |
| Người mới vào | Không thấy tin cũ | Thấy tin cũ theo chính sách máy chủ (§9 Q3) |
| Thứ tự | Giờ gửi của tác giả, luôn sau tin mới nhất đã thấy (như nay) | Số thứ tự máy chủ cấp, giống nhau ở mọi máy |
| "Đã nhận" | Chính xác (chỉ có gửi thẳng) | Chính xác (máy chủ biết từng người đã lấy tới đâu) |
| File | Offer từ người gửi | Lên máy chủ một lần, tải từ máy chủ (§9 Q1) |
| Host / máy chủ tắt | Vẫn nhắn (trừ "Chỉ nhắn khi Host online") | Nhóm chỉ đọc |
| Người bị loại | Mất quyền khi danh sách tới từng máy | Mất quyền ngay: một chỗ kiểm |
| Cần gì | Không cần gì thêm | Một máy luôn bật mà mọi thành viên gọi được |

## 4. Nhóm P2P: bỏ chuyển hộ (G1)

- **Bỏ** `GET /chat/groups/{id}/index`, `POST /chat/groups/{id}/fetch` (trả `403 not_trusted` như mọi route lạ) và `PullAllAsync` / `PullFromAsync`, con trỏ kéo, `HistoryBefore` (`GroupChatService.PassingOn.cs`).
- **Giữ** hàng đợi theo từng người nhận phía tác giả ([16 §3.1](16-group-chat.md)): tin chờ tới khi người đó online, không giới hạn thời gian, như nay. Đây là đường đi thẳng, máy nhận tự kiểm thành viên, nên không mở thêm lỗ nào.
- **Giữ** chữ ký tác giả trên tin: tốn ít, bản cũ vẫn kiểm được, và máy chủ cần đúng cơ chế đó (§5.3). Lệnh thu hồi chỉ còn đi thẳng.
- **Giữ** đánh dấu "Gửi lúc người này không còn trong nhóm" cho tin gửi thẳng lọt vào lúc danh sách chưa cập nhật ([ADR-016](decisions.md)): lỗ này nằm ở đường gửi thẳng, bỏ chuyển hộ không vá được. Nhóm cần kín hẳn thì "Chỉ nhắn khi Host online" hoặc nhóm có máy chủ.
- Giao diện: dòng trong ⋮ › Thành viên của nhóm P2P: "Tin tới khi bạn và người gửi cùng online. Cần không lỡ tin: dùng nhóm trên máy chủ nhóm." (vế sau thêm ở G4).
- Bản cũ: bản cũ kéo từ bản mới thì nhận `403`, bỏ qua như không gọi được ("thôi người đó tới lần sau"); bản mới không kéo từ bản cũ. Không cần cap mới.
- Kèm theo, không cần máy chủ:
  - Quyền tải file của offer có `groupId`: chỉ thành viên của nhóm đó, bỏ nhánh `Trusted` (mục 6 ở §2). Offer không có `groupId` giữ như cũ.
  - 📎 / kéo thả / Ctrl+V trong hội thoại nhóm hỏi lại trước khi gửi: "Gửi *tên file* cho *n* người trong *nhóm*?" (mục 7 ở §2).

## 5. Máy chủ nhóm

### 5.1 Vai trò

- Một bản Shore chạy **không giao diện** (Windows Service; Linux sau, [ADR-014](decisions.md)), cùng Engine, có `DeviceId` riêng như mọi máy. Cần một host project mới (`Shore.Server`): hiện Engine chỉ chạy trong app có giao diện và trong test.
- Máy biết máy chủ qua GPO `GroupServerAddresses` (như `BridgeAddresses`), multicast `caps: ["group-server"]`, hoặc nhập tay. Máy chủ có thể kiêm Bridge.
- Đã làm ở G2 (2026-12-20):
  - Project `Shore.Server` (`Shore.Server.exe`): Engine như app, `EngineOptions.IsGroupServer`, Kestrel; chạy console hay Windows Service "ShoreServer" (MSI `SERVER_MODE=1`, LocalService, [11 §2.2](11-windows-deployment.md)). Dữ liệu `%ProgramData%\Shore\Server`, tạo riêng tư cho service.
  - Cổng HTTPS **47472** (`EffectiveSettings.DefaultGroupServerPort`), bỏ qua GPO `ApiPort` vốn dành cho app, nên app và máy chủ chạy chung một máy được; discovery chung UDP 47470.
  - Presence và `GET /hello` (thêm `caps`) chỉ báo `group-server`, kèm `bridge` nếu kiêm. Máy chủ không hiện trong Hàng xóm, nên không ai Kết nối, gửi file, nhắn hay nghe nó.
  - GPO `GroupServerAddresses`: chỉ IT đặt, chưa có ô nhập tay (để G3, ở hộp Tạo nhóm). `GroupServers.CheckAsync` hỏi từng địa chỉ bằng `hello` và thêm máy chủ nghe được trên mạng; **Cài đặt → Mạng → Kiểm tra lại** hiện "Máy chủ nhóm" (tên, địa chỉ, phiên bản, hay vì sao không dùng được). Điện thoại chỉ có máy chủ nghe được (không có GPO).
  - Đã thử trên máy cài MSI ở G6 (§10).
- Máy chủ là Host của mọi nhóm có máy chủ, hòm thư của các nhóm đó, và (tùy §9 Q1) kho file của chúng. Nó **không quyết định** ai vào, ai bị loại (§5.2).

### 5.2 Quản trị nhóm

- Người dùng tạo nhóm "trên máy chủ" (chọn ở hộp Tạo nhóm khi biết có máy chủ). Máy chủ cho tạo theo chính sách (§9 Q2).
- Người tạo là **chủ nhóm**: duyệt, từ chối, mời, loại, đổi tên, đóng. Mỗi lệnh ký bằng khóa thiết bị của chủ nhóm; máy chủ kiểm chữ ký rồi thực thi, và giữ nhật ký lệnh đã ký. Chủ nhóm không cần online để nhóm chạy, chỉ cần online khi duyệt.
- Danh sách thành viên vẫn là danh sách ký ([07 §4.1](07-groups.md)), nay do máy chủ ký và phục vụ; thành viên long-poll máy chủ như long-poll Host ([ADR-011](decisions.md)).
- Đã làm ở G3 (2026-12-20):
  - Máy chủ là **Host** của nhóm (trong `Groups` của máy chủ, `IsHostedByMe`); chủ nhóm là **thành viên** trên máy mình. `Group.Owners` (cột `Owners`, migration 0021): chủ nhóm trước, rồi tối đa **2 chủ nhóm phụ**. `Group.People` là thành viên trừ máy chủ: máy chủ không hiện trong danh sách, không tính vào số người, không nhận file hay tin.
  - Lệnh: `POST /api/v1/groups/{groupId}/commands`, thân `GroupCommandBody(Kind, Target, Text, IssuedAt, Key, Sig, AuthorName)`, ký bằng khóa thiết bị (`shore-group-command/1`, phủ groupId, tác giả, kind, target, text, issuedAt). Máy chủ kiểm khóa khớp `DeviceId` của bên gọi mTLS, kiểm quyền, ghi vào bảng `GroupCommands` (giữ cả khi nhóm đã đóng, nên id nhóm không bị dùng lại), rồi thực thi. `IssuedAt` chỉ tăng theo từng chủ nhóm của từng nhóm, nên phát lại một lệnh cũ bị từ chối (400). Hạn chế: chủ nhóm chỉnh đồng hồ lùi thì lệnh bị từ chối tới khi đồng hồ vượt lệnh cuối.
  - Loại lệnh: `create`, `approve`, `decline`, `invite`, `remove`, `rename`, `close`, `add-owner`, `remove-owner`. Chủ nhóm phụ duyệt, từ chối, mời, loại thành viên thường, đổi tên. Chỉ chủ nhóm đóng nhóm, chọn hay bỏ chủ nhóm phụ, loại chủ nhóm phụ. Không ai loại được chủ nhóm; chủ nhóm không rời nhóm được (đóng nhóm thay). Chủ nhóm phụ rời nhóm thì thôi là chủ nhóm phụ. Trả lời: 204 xong, 403 `not_owner`, 404 không có nhóm (hay máy không phải máy chủ), 409 id đã có, 503 hết giới hạn.
  - Giới hạn: 500 nhóm mỗi máy chủ (`MaxServerGroups`), 10 nhóm mỗi người tạo, 100 người mỗi nhóm. **Mọi máy** tạo được (§9 Q2); GPO giới hạn để sau.
  - Danh sách ký có thêm `Owners`; danh sách có chủ nhóm ký với mục đích `shore-group-roster/2`, không lẫn với danh sách nhóm P2P. Câu trả lời long-poll có `Owners`, và **với chủ nhóm** thì kèm yêu cầu xin vào đang chờ (`Requests`): popup và thông báo hiện trên máy chủ nhóm như với Host. Có yêu cầu mới thì máy chủ trả lời ngay các long-poll đang chờ. Không chủ nhóm nào online thì yêu cầu chờ trên máy chủ.
  - Mời: lệnh `invite` (máy chủ ghi là duyệt trước), rồi máy chủ nhóm báo người được mời, kèm `HostId` là máy chủ; người được mời gửi yêu cầu xin vào tới máy chủ và vào ngay.
  - Tạo nhóm: hộp **Tạo nhóm** hỏi "Trên máy chủ nhóm *tên*" hay "Trên máy này" (điện thoại: "Trên điện thoại này") khi `GroupServers.CheckAsync` thấy máy chủ trả lời (chờ tối đa 3 giây). Nhóm trên máy chủ không có "Chỉ nhắn khi Host online". Địa chỉ máy chủ được nhớ sau lần gọi đầu, nên long-poll tới được máy chủ ở subnet khác.
  - Giao diện PC và điện thoại: "Máy chủ nhóm: *tên* · N thành viên · M online", nhãn "Chủ nhóm" / "Chủ nhóm phụ", nút Mời / Sửa / Duyệt cho chủ nhóm và chủ nhóm phụ, Đóng nhóm chỉ cho chủ nhóm, ⋮ trên thành viên có "Đặt làm chủ nhóm phụ…" / "Bỏ chủ nhóm phụ". Mời từ thẻ trong Hàng xóm vào được nhóm mình quản trị trên máy chủ.
  - Nhắn tin khóa tới G4 (§5.3). Gửi file cho nhóm vẫn đi P2P giữa thành viên như nhóm P2P, tới G5.
  - Hạn chế: presence chỉ chở 5 nhóm, nên "Nhóm trong mạng" chỉ thấy 5 nhóm đầu của máy chủ; còn lại vào bằng lời mời. Liệt kê nhóm qua API để sau.

### 5.3 Tin nhắn

- Tác giả ký tin như nay rồi `POST` lên máy chủ. Máy chủ kiểm: người gửi đang là thành viên, chữ ký đúng. Đạt thì cấp **số thứ tự trong nhóm** (`seq`) và giờ máy chủ, lưu, trả `seq` cho tác giả.
- Phát: thành viên đang long-poll nhận ngay tin mới cùng danh sách (một kết nối, không thêm vòng 30 giây). Thành viên về online thì hỏi `after={seq cuối đã có}`; thấy hở số thì hỏi lại đúng đoạn đó. Không có cửa sổ 30 ngày: máy chủ giữ theo chính sách (§9 Q3).
- Máy chủ không giả được tin (chữ ký tác giả), nhưng có thể giấu tin. Mỗi tác giả đánh **số đếm riêng** vào tin (trong phần được ký); máy nhận thấy số đếm của một người nhảy cóc thì báo "thiếu tin của *tên*".
- "Đã nhận": máy chủ biết mỗi thành viên đã lấy tới `seq` nào; "Đã xem": receipt gửi lên máy chủ, máy chủ chỉ chuyển cho tác giả ([16 §3.3](16-group-chat.md), D2). Thu hồi, sửa, cảm xúc đi cùng đường, có `seq` riêng.
- Tin thoại lên máy chủ một lần.
- Đã làm ở G4 (2026-12-22):
  - **Nhật ký** (`GroupServerLog`, bảng `ServerChatLog`): mỗi thứ thành viên cần nhận là một mục có `seq` trong nhóm: `message`, `edit`, `recall`, `reaction` (cho mọi người), `delivered`, `read` (chỉ cho tác giả). Mục bị thay (cảm xúc mới, đọc xa hơn) thì xóa mục cũ, nên `seq` có chỗ trống là bình thường; không mất gì vì thành viên luôn hỏi "sau mốc tôi đang có".
  - **Phát**: long-poll `state` có thêm `chat={mốc}`. Có mục mới thì máy chủ trả lời ngay với `chat: true` (không kèm danh sách thành viên), máy thành viên gọi `GET /chat/groups/{id}/feed?after=` rồi poll tiếp. Mốc gửi lên cũng là "Đã nhận": máy chủ báo tác giả của các tin trong khoảng đó.
  - **Gửi**: máy gửi chỉ POST lên máy chủ. Trạng thái: "Chờ gửi" → "Đã lên máy chủ" → "Đã nhận 2/5" → "Đã xem 1/5". Tin của chính mình trong nhật ký cũng là xác nhận, nên mất câu trả lời giữa chừng không sao.
  - **Số đếm của tác giả** (`number`, chữ ký `shore-group-chat/3`): cấp lúc gửi lần đầu, nên tin bị hủy trước khi gửi không để lại lỗ. Máy nhận thấy số nhảy cóc quá 1 phút thì hiện "Thiếu 1 tin của *tên*: máy chủ nhóm không giao đủ." Tin thu hồi vẫn để lại lệnh thu hồi có số, nên không bị báo thiếu.
  - **Thu hồi / sửa**: máy chủ xóa hẳn nội dung đã thu hồi và lời trước khi sửa. Cảm xúc có chữ ký (`shore-group-reaction/1`) vì máy chủ chuyển hộ.
  - **Không đi vòng**: trong nhóm trên máy chủ, thành viên không nhận tin gửi thẳng từ thành viên khác, nên người bị loại không chen được tin.
  - **Người vào sau** thấy mọi tin còn giữ (hiện là đã đọc, không báo). Sửa nhóm › "Người mới chỉ thấy tin từ lúc vào nhóm" đổi lại (lệnh `history`; chủ nhóm và chủ nhóm phụ).
  - **Thời hạn**: GPO `GroupServerMessageDays` trên máy chủ; không đặt thì giữ vĩnh viễn. Dọn mỗi giờ. Thành viên vẫn giữ tin đã nhận.
  - Hạn chế: "Đã nhận" / "Đã xem" không có chữ ký của người đọc, nên máy chủ có thể báo sai. Máy chủ giấu tin **mới nhất** của một người thì chỉ lộ khi người đó nhắn tin tiếp theo. Thành viên cài lại máy và phục hồi danh tính lấy lại được tin chữ của mình, không lấy lại được tin thoại của mình.

### 5.4 File

- Đề xuất (§9 Q1): gửi file trong nhóm có máy chủ = tải lên máy chủ một lần; thành viên tải từ máy chủ, dùng lại Range / ETag / nối lại 60 giây ([06](06-file-transfer.md)). Máy chủ kiểm thành viên ở mỗi lần tải, nên người bị loại mất quyền ngay.
- Máy chủ giữ file theo thời hạn và hạn mức của nhóm (GPO); hết hạn thì thẻ thành "File đã hết hạn trên máy chủ". Người vào sau thấy và tải được file còn hạn.
- File đã tải về máy người nhận vẫn là của họ, vĩnh viễn ([Q6/Q8](open-questions.md)).
- Đã làm ở G5 (2026-12-22):
  - **Tải lên**: máy gửi **đẩy** file lên theo khúc 2 MiB, không phải máy chủ kéo về, nên máy gửi chỉ cần gọi được máy chủ. Mỗi khúc nói bắt đầu từ byte nào; máy chủ trả lời đang có tới đâu, nên đứt ở đâu thì đi tiếp từ đó. Máy chủ khởi động lại thì file đang dở cũng đi tiếp từ phần đã có trên đĩa (sửa ở G6; trước đó phải tải lại từ đầu); mã băm cuối không khớp vì đĩa mất dữ liệu lúc sập nguồn thì file tự tải lại từ đầu một lần. Máy chủ offline thì offer nằm "chờ máy chủ nhóm" và tự đi khi máy chủ online lại.
  - **Danh sách có chữ ký** (`GroupOfferBody`, mục đích `shore-group-offer/1`): tải xong, tác giả ký tên file, cỡ, SHA-256 của từng file cùng lời nhắn. Máy chủ so với thứ đã nhận rồi mới báo cho nhóm; thành viên kiểm chữ ký và kiểm file tải về theo mã băm **tác giả ký**, không theo lời máy chủ. Máy chủ không giả hay sửa được file mà không lộ.
  - **Tới thành viên**: mục `offer` trong nhật ký nhóm (§5.3), nên người vắng hay vào sau đều thấy thẻ file. Tải bằng luồng có sẵn (Range, ETag, nối lại 60 giây) nhưng từ máy chủ; người gửi tắt máy vẫn tải được. File có trước lúc vào nhóm thì không báo và không tự tải. Bản nhỏ của ảnh do máy gửi làm, máy chủ không giải mã gì.
  - **Kiểm thành viên ở mỗi lần gọi** (tải, bản nhỏ, từng khúc tải lên). Người bị loại nhận `403` từ lần gọi tiếp theo; lần tải đang chạy dở bị cắt ngay (sửa sau G6; trước đó chạy hết).
  - **Tác giả thấy**: "đang tải lên máy chủ 45%" → "đã lên máy chủ" → "2/5 đã nhận". Bị từ chối thì thẻ nói lý do (đủ hạn mức, ổ đĩa đầy, file gốc đã đổi) và không tự thử lại.
  - **Ngừng chia sẻ** và **Thu hồi** xóa file trên máy chủ. Thu hồi có chữ ký của tác giả. "Xóa khỏi lịch sử" ở máy gửi không xóa file đã lên máy chủ.
  - **Thời hạn, hạn mức**: GPO `GroupServerFileDays` (mặc định 7 ngày, tính từ lúc lên xong) và `GroupServerFileQuotaGB` (mặc định 20 GB **mỗi nhóm**). Không vừa hạn mức thì từ chối file mới, không xóa file cũ. Máy chủ luôn chừa 1 GB ổ đĩa. Hết hạn là không tải được nữa ngay lúc đó; dọn ổ đĩa mỗi giờ.
  - **Gửi cho vài người** trong nhóm (trang Nhóm, bỏ chọn bớt người) vẫn đi thẳng tới từng người như nhóm P2P: máy chủ chỉ nhận file cho cả nhóm.
  - Nơi lưu: `group-files\{nhóm}\{offer}\` trong thư mục dữ liệu máy chủ, tên file là số thứ tự. Đóng nhóm thì xóa cả thư mục nhóm.
  - Hạn chế: máy chủ có thể **giấu** một thẻ file mà không ai biết (file không có số đếm như tin). "Đã nhận" không có chữ ký. Báo ngừng chia sẻ (khác với thu hồi) cũng không có chữ ký. `GroupServerMessageDays` ngắn hơn `GroupServerFileDays` thì thẻ file mất theo tin với người chưa nhận.
  - Tốc độ tải lên đo trong một tiến trình, bản Debug: 82–97 MB/s mỗi file qua Kestrel (máy chủ và PC dùng), 145 MB/s qua MiniHttpServer; đo cả luồng qua Kestrel khi máy gửi đồng thời băm file chỉ được 53 MB/s. Kết quả thử thật ở §10.

### 5.5 Máy chủ tắt

- Nhóm có máy chủ **chỉ đọc**: ô soạn khóa ("Không kết nối được máy chủ nhóm…", kèm gợi ý xem mạng trên máy chủ có đang là Public không), như "Chỉ nhắn khi Host online" bây giờ. Không quay về P2P.
- Về online thì mọi máy lấy phần thiếu theo `seq`, không mất gì. Tin đã soạn trước lúc máy chủ tắt nằm "Chờ gửi" rồi tự đi.

### 5.6 Bảo mật

- Kênh: mTLS như mọi lần gọi máy khác ([04](04-identity-security.md)). Máy chủ chỉ trả lời thành viên của đúng nhóm.
- Tới G6, máy chủ **đọc được** tin và file của các nhóm có máy chủ; ai có quyền vào ổ đĩa máy chủ là đọc được. Phải nói rõ với khách hàng; dữ liệu trên máy chủ nên nằm trên ổ mã hóa (BitLocker). G7 thêm mã hóa đầu-cuối để máy chủ chỉ giữ bản mã (§9 Q4).
- Máy chủ là đích tấn công duy nhất cho các nhóm đó: giới hạn tốc độ, hạn mức theo nhóm, nhật ký kiểm tra ([11 §9](11-windows-deployment.md)) ghi tạo / vào / rời / loại / đóng nhóm và file, không ghi nội dung tin.

### 5.7 Triển khai

- MSI có tùy chọn cài máy chủ (Windows Service, rule firewall Domain + Private), hoặc MSI riêng (§9 Q6). Sao lưu: thư mục dữ liệu máy chủ (SQLite + file) và danh tính ([ADR-013](decisions.md)).
- Giới hạn giữ như nhóm P2P: 100 người mỗi nhóm; số nhóm mỗi máy chủ theo cấu hình.

### 5.8 Nhóm đang có

Nhóm P2P giữ là P2P. Muốn lên máy chủ thì tạo nhóm mới trên máy chủ và mời lại; lịch sử không chuyển sang (§9 Q5).

## 6. Các bước

| Bước | Nội dung | Phụ thuộc |
|---|---|---|
| **G1** ✅ (2026-12-20) | Nhóm P2P: bỏ chuyển hộ (§4), quyền tải file nhóm chỉ theo thành viên, hỏi lại trước khi gửi file vào nhóm. Sửa [16](16-group-chat.md) và [ADR-016](decisions.md) | Không |
| **G2** ✅ (2026-12-20) | `Shore.Server`: chạy Engine không giao diện, Windows Service; GPO `GroupServerAddresses`, cap `group-server`; Chẩn đoán hiện trạng thái máy chủ | Không |
| **G3** ✅ (2026-12-20) | Nhóm có máy chủ: tạo, lệnh chủ nhóm ký, chủ nhóm phụ, danh sách do máy chủ ký, long-poll; giao diện PC và điện thoại; ô soạn khóa tới G4 | G2 |
| **G4** ✅ (2026-12-22) | Tin nhắn qua máy chủ: `seq`, phát qua long-poll, lấy phần thiếu, số đếm theo tác giả, "Đã nhận" / "Đã xem", thu hồi / sửa / cảm xúc; máy chủ tắt thì chỉ đọc | G3 |
| **G5** ✅ (2026-12-22) | File qua máy chủ: tải lên, tải về, hạn và hạn mức, người vào sau thấy file còn hạn; danh sách file có chữ ký | G3; §9 Q1 |
| **G6** (một phần, 2026-12-22, §10) | Thử thật: máy chủ là laptop (cài MSI), PC + OPPO + Nubia; tắt máy chủ giữa chừng; một điện thoại offline qua đêm; loại người khi chủ nhóm offline; file lớn khi người gửi đã tắt máy; đo tốc độ tải lên qua dây 1 Gbps | G4, G5 |
| **G7** | Mã hóa đầu-cuối cho nhóm có máy chủ: khóa nhóm, xoay khóa khi có người rời hay bị loại, người mới nhận khóa cho phần lịch sử được thấy; máy chủ chỉ giữ bản mã. Thiết kế: [24](24-group-e2e.md); G7a xong (2026-12-22) | G6 |

G1 độc lập, làm trước được.

## 7. Lỗ nào đóng

| Chỗ yếu (§2) | Nhóm P2P sau G1 | Nhóm có máy chủ |
|---|---|---|
| 1 File chỉ từ người gửi | Còn (thiết kế) | Đóng (G5) |
| 2 Lỡ tin không báo | Không còn "cửa sổ 30 ngày", nhưng lỡ khi tác giả và người nhận không cùng online; nói rõ ở giao diện | Đóng: hở `seq` thì lấy lại |
| 3 Phụ thuộc discovery | Còn | Đóng: chỉ cần gọi được máy chủ |
| 4 Người bị loại lọt tin | Còn (đánh dấu); kín hẳn thì "Chỉ nhắn khi Host online" | Đóng |
| 5 Thoại nhân N, "Đã nhận" muộn, đồng hồ | Thoại còn; "Đã nhận" đúng (chỉ gửi thẳng); đồng hồ như nay | Đóng |
| 6 Liên hệ bị loại tải file cũ | Đóng (G1) | Đóng |
| 7 📎 không hỏi lại | Đóng (G1) | Đóng |

## 8. Rủi ro

| Rủi ro | Cách xử lý |
|---|---|
| Máy chủ là điểm chết của các nhóm trên nó | Nhóm chỉ đọc khi máy chủ tắt, không mất tin; khách hàng chọn máy luôn bật; Chẩn đoán báo rõ. Nhóm P2P không bị ảnh hưởng |
| Máy không gọi được máy chủ (Wi-Fi khách, VLAN chặn) | Chẩn đoán chỉ ra; tài liệu triển khai liệt kê cổng cần mở |
| Bản cũ xin vào nhóm có máy chủ rồi chat P2P | Máy chủ chỉ nhận người có cap `group-server`; bản cũ thấy "Cần bản mới" |
| Ổ đĩa máy chủ đầy vì file | Hạn mức theo nhóm, thời hạn giữ, cảnh báo cho quản trị |
| Mất chủ nhóm (đổi máy không sao lưu) | Sao lưu danh tính; §9 Q2 có thêm chủ nhóm phụ |
| Bỏ chuyển hộ làm người dùng nhóm P2P lỡ tin mà trước đây nhận được | Dòng giải thích ở nhóm P2P; khách hàng cần thì dùng máy chủ |
| Khối lượng việc lớn (G2–G5) | G1 tách riêng; G2–G6 chỉ làm khi có khách hàng cần |

## 9. Đã chốt (2026-12-20)

| # | Câu hỏi | Kết luận |
|---|---|---|
| Q1 | Máy chủ có giữ file không? | **Có**, theo đề xuất: hạn mặc định 7 ngày và hạn mức mỗi nhóm (GPO). Không giữ thì chỗ yếu số 1 còn nguyên, mất nửa lý do có máy chủ |
| Q2 | Ai được tạo nhóm trên máy chủ, có chủ nhóm phụ không? | Theo đề xuất: mặc định **mọi máy gọi được máy chủ**; GPO giới hạn theo danh sách. Chủ nhóm mời thêm **tối đa 2 chủ nhóm phụ** để mất máy không mất quyền quản trị |
| Q3 | Máy chủ giữ tin bao lâu, người mới thấy từ đâu? | **Cấu hình được (GPO), mặc định giữ vĩnh viễn.** Người mới thấy toàn bộ tin còn giữ; tùy chọn nhóm "người mới chỉ thấy từ lúc vào" |
| Q4 | Có cần máy chủ không đọc được tin (mã hóa đầu-cuối)? | **Có, nhưng sau các tính năng cơ bản** (G7, sau G6). Từ G2 tới G6 máy chủ đọc được tin; khóa nhóm và xoay khóa khi loại người thiết kế ở [24](24-group-e2e.md) |
| Q5 | Chuyển nhóm P2P đang có lên máy chủ? | Theo đề xuất: **không chuyển**; tạo nhóm mới và mời lại |
| Q6 | Máy chủ cài thế nào? | Theo đề xuất: **tùy chọn trong MSI hiện có** (`SERVER_MODE=1`), cùng phiên bản với app, cập nhật cùng lúc |
| Q7 | Máy chủ có nhận cả chat 1-1 (hòm thư khi người kia offline)? | Theo đề xuất: **không**; 1-1 vẫn P2P như [15](15-chat.md). Cân nhắc lại sau G6 |

## 10. Thử thật (G6, 2026-12-22)

Laptop MSI chạy cả máy chủ và app PC; OPPO Reno10 (Android 13) và Nubia Z2577 (Android 16) qua Wi-Fi 5 GHz. Máy chủ chạy tay ở các bài đầu, rồi cài bằng MSI (`SERVER_MODE=1`) ở ba bài cuối.

| Bài thử | Kết quả |
|---|---|
| Tạo nhóm trên máy chủ, hai điện thoại xin vào, duyệt; nhắn tin, "Đã nhận", "Đã xem" | Đạt |
| File 60 MB và 2 GB, tải khi người gửi **đã tắt app** | Đạt; SHA-256 trên điện thoại trùng bản gốc (60 MB cả hai máy, 2 GB trên Nubia) |
| Giết máy chủ khi Nubia đang tải 2 GB, bật lại sau khoảng 10 giây | Đạt: tự tải tiếp |
| Giết máy chủ khi PC đang tải lên 2 GB | Ban đầu tải lại từ 0; đã sửa: đi tiếp từ 1048 MB |
| Máy chủ offline | Phòng chỉ đọc trên cả ba máy, file ghi "chờ máy chủ nhóm" |
| Chủ nhóm tắt app, chủ nhóm phụ (OPPO) loại Nubia | Đạt: Nubia bị khóa ngay, không nhận tin gửi sau đó. Lần tải đang dở vẫn chạy hết, hơn 1 GB sau khi bị loại: đã sửa, máy chủ cắt ngay (có test, chưa thử lại trên máy thật) |
| Người bị loại xin vào lại, chủ nhóm phụ duyệt | Đạt; thấy cả tin trong lúc vắng |
| Điện thoại tắt app, mở lại sau | Đạt trong 1 phút (3 tin, 1 ảnh) |
| Đổi cả ba máy sang mạng khác (Nubia phát Wi-Fi) | Các máy tự nhận ra nhau với IP mới. Điện thoại báo máy chủ (chạy tay) offline vì rule firewall của nó chỉ mở cho mạng Public, còn mạng này là Private |
| Cài MSI `SERVER_MODE=1` | Đạt: service `ShoreServer` tự chạy bằng LocalService, thư mục dữ liệu tài khoản thường không đọc được, điện thoại gọi được cổng 47472 trên mạng Private |
| Nhóm mới trên máy chủ đã cài: xin vào, duyệt, nhắn tin, file 500 MB | Đạt; SHA-256 trùng trên cả hai điện thoại. Hai máy chủ trùng tên được phân biệt bằng mã |
| OPPO gửi file 300 MB cho nhóm, PC tải về | Đạt; SHA-256 trùng. Hộp xác nhận hiện đường dẫn `content://` thay cho tên file: đã sửa |
| Buộc dừng app trên Nubia khi đang tải 300 MB từ máy chủ, mở lại (bản có tải tiếp) | Đạt: khoảng 6 giây sau khi mở, tự tải tiếp từ 120 MB; SHA-256 trùng |
| Nubia mất mạng quá 60 giây khi tải từ máy chủ được 111 MB | Báo lỗi, phần đã tải được giữ lại (chưa thử tải tiếp từ máy chủ sau đó) |
| PC gửi thẳng 400 MB cho Nubia, tắt app PC quá 60 giây khi được 146 MB, bật lại, bấm [Tải lại] | Đạt: tải tiếp từ 146 MB; SHA-256 trùng. Ban đầu nút không hiện khi PC online lại: đã sửa |
| Windows xếp mạng của máy chủ là Public (tự xảy ra khi laptop nối lại Wi-Fi) | Hai điện thoại không gọi được máy chủ; phòng chat và Cài đặt nhắc kiểm tra mạng Public |

Sửa ở G6: tải lên đi tiếp sau khi máy chủ khởi động lại (§5.4); thẻ file ghi "Lỗi:" không có lý do sau khi app bị tắt lúc đang tải; người đã ra khỏi nhóm thấy mã máy thay cho tên người gửi file; hộp xác nhận gửi file cho nhóm trên điện thoại ghi đường dẫn thay cho tên.

Tốc độ với file 500 MiB (trừ chỗ ghi khác), máy chủ bản Release, app trên điện thoại bản Debug; 1 MB = 10⁶ byte:

| Chiều | Shore | TCP thô một luồng, cùng đường truyền |
|---|---|---|
| PC lên máy chủ, cùng laptop (không qua mạng, gồm cả băm và ký) | 144–170 MB/s | |
| OPPO lên máy chủ (qua Wi-Fi Nubia phát), file 300 MiB | 12 MB/s | chưa đo |
| Máy chủ về Nubia (Nubia phát Wi-Fi) | 18,7 MB/s | 25 MB/s |
| Máy chủ về OPPO (qua Wi-Fi Nubia phát) | 18 MB/s | 7–15 MB/s |
| Nubia lên laptop, cáp USB 2.0 (chia sẻ kết nối USB), gửi thẳng P2P | 28,6 MB/s | 34–36 MB/s |
| Laptop xuống Nubia, cùng cáp, gửi thẳng P2P | 14,1 MB/s | 30–31 MB/s |
| OPPO lên laptop, cáp USB 2.0, gửi thẳng P2P | 38,6 MB/s | 41 MB/s |
| Laptop xuống OPPO, cùng cáp, gửi thẳng P2P | 17,7 MB/s (21 MB/s sau khoảng 3,5 giây đầu chưa có dữ liệu) | 20–22 MB/s |

Trên Wi-Fi nhà lúc nghẽn, TCP thô chỉ 0,7–4,7 MB/s và Shore tải tới 5,5 MB/s. OPPO dùng gần hết đường cáp ở cả hai chiều. Chiều xuống Nubia chậm hơn đường truyền ở cả cáp lẫn Wi-Fi: có vẻ do riêng máy này (giải mã, băm, ghi; bản Debug), chưa đo với bản Release.

Lưu ý khi triển khai: MSI chỉ mở firewall cho mạng Domain và Private. Windows xếp mạng là Public thì các máy khác không gọi được máy chủ, dù service vẫn chạy. Từ 2026-12-22 app nhắc chuyện này: ở phòng chat của nhóm, trong Chẩn đoán mạng trên PC (gọi thử cả máy chủ chỉ mới nghe thấy, trước đó ghi là ổn) và ở phần mạng trong Cài đặt trên điện thoại.

**Chưa thử**: điện thoại offline qua đêm; dây 1 Gbps; service tự chạy lại khi lỗi và sau khi khởi động lại Windows.
