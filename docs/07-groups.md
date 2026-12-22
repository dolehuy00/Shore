# 07 — Nhóm

> Yêu cầu liên quan: FR-30 → FR-34.

## 1. Nhóm để làm gì

Nhóm **chỉ là một danh sách thành viên** do một máy (Host) quản lý. Nhóm **không chứa file**. Nhóm giúp:

1. **Chọn người nhận nhanh:** gửi file → chọn "Build QA (cả nhóm)" hoặc tick vài thành viên.
2. **Cho phép gửi file cho nhau** mà không cần Kết nối từng cặp. Host duyệt người vào, tức là đã xác nhận người đó ([04 §4.1](04-identity-security.md)).
3. **Thấy nhau khác subnet:** Host cho thành viên biết địa chỉ của nhau.

Gửi file trong nhóm dùng **đúng cơ chế Offer** ở [06](06-file-transfer.md): người gửi chọn người nhận, người nhận tự quyết tải hay không.

## 2. Tạo nhóm

- Ai cũng tạo được, chỉ cần đặt tên. Máy người tạo là **Host**.
- Có máy chủ nhóm (G3, [23 §5.2](23-group-server.md)) thì hộp Tạo nhóm hỏi tạo trên máy chủ hay trên máy này. Nhóm trên máy chủ: máy chủ là Host, người tạo là **chủ nhóm** (thêm được 2 chủ nhóm phụ) và quản trị bằng lệnh ký gửi máy chủ, nên nhóm vẫn nhận người, loại người khi chủ nhóm tắt máy.
- Nhóm hiện với mọi người trong LAN (qua presence của Host) trong mục **"Nhóm trong mạng"**.
- Nhóm lưu trên máy Host. Host tắt/mở app thì nhóm vẫn còn.

## 3. Vào nhóm

```mermaid
sequenceDiagram
    participant X as Người muốn vào
    participant H as Host
    X->>X: Thấy "Build QA" trong "Nhóm trong mạng" → [Xin vào]
    X->>H: POST /groups/{id}/join-requests {name, host, note}
    H-->>X: 202 {status: pending}
    H-->>H: Popup "Minh (PC-ACC-02) xin vào Build QA" [Duyệt] [Từ chối] [Để sau]
    loop long-poll
        X->>H: GET /groups/{id}/state?since=…&wait=20
    end
    H-->>X: {status: member, members…} (hoặc declined)
```

- **Chỉ có một cách: xin vào → Host duyệt.** Người xin chờ bằng long-poll, nên Host không cần gọi ngược được tới người xin, và người xin offline lúc Host duyệt vẫn biết khi mở lại app (yêu cầu đang chờ được lưu ở cả hai phía).
- Host muốn thêm người thì bấm **"Mời…"** trên nhóm và tick người đang online. Người kia nhận popup và đồng ý là vào. Trên PC còn mời được từ thẻ người ở trang Xóm: mục **"Mời vào nhóm…"** chỉ hiện khi người đó online và còn nhóm mình làm Host mà họ chưa vào; bấm vào thì chọn nhóm (2026-11-01). Lời mời là một **duyệt trước**: khi người được mời đồng ý, app của họ gửi yêu cầu vào nhóm như thường và Host cho vào ngay.
- Người từng bị từ chối 3 lần thì yêu cầu bị khóa 24 giờ với nhóm đó (`429`). Mỗi DeviceId gửi tối đa 5 yêu cầu (hoặc lời mời) / 10 phút; mỗi nhóm tối đa 50 yêu cầu đang chờ.

## 4. Thành viên ↔ Host

- Mỗi nhóm, thành viên **long-poll** `GET /groups/{id}/state?since=<version>&wait=20` tới Host (thay cho SSE, ADR-011). Có thay đổi (vào, rời, bị loại, đổi tên, đóng) thì Host trả ngay; không thì trả sau tối đa 20 giây. Mỗi câu trả lời có **danh sách thành viên kèm địa chỉ** mà Host đang thấy (trống khi offline).
- Thành viên **cache danh sách thành viên** gần nhất (SQLite).
- Địa chỉ thành viên mà mình chưa nghe trực tiếp được đưa vào **probe** ([03 §4](03-discovery-presence.md)): trả lời thì hiện trong "Xóm" với nhãn *"Cùng nhóm Build QA"*, kể cả khác subnet.
- **Host offline:** nhóm hiện *"Host offline"*. Thành viên **vẫn gửi file cho nhau được** dựa trên danh sách đã cache. Chỉ là không vào/ra thành viên mới được cho đến khi Host online lại. Không gọi được Host thì thử lại sau 15 giây.

### 4.1 Danh sách có chữ ký của Host (2026-10-22)

Để người bị loại không lọt qua máy chưa biết tin loại (chat nhóm, [16 §3.6](16-group-chat.md)):

- Mỗi lần danh sách hay tên nhóm đổi, Host ký lại danh sách (`GroupRoster`, khóa thiết bị của Host, như chữ ký tin nhóm [16 §3.5](16-group-chat.md)): tên, thành viên, **khoảng thời gian ai đó rời hay bị loại** (giờ của Host: lúc rời, và lúc được cho vào lại nếu có; mỗi lần một khoảng, giữ 31 ngày sau khi khoảng đó kết thúc hay bắt đầu nếu chưa kết thúc), cờ **Chỉ nhắn khi Host online** ([16 §3.7](16-group-chat.md)), và `version`. `version` là giờ ký (ms), luôn lớn hơn bản trước, nên Host khởi động lại hay khôi phục danh tính sang máy khác cũng không lùi.
- Câu trả lời long-poll mang kèm danh sách đã ký (`roster`) và giờ của Host lúc trả lời (`now`). Thành viên kiểm: khóa khớp `HostId` của nhóm, chữ ký đúng, `version` lớn hơn bản đang giữ; rồi lưu (`GroupRosters`) và lấy danh sách thành viên theo đó. Danh sách không có mình thì bỏ qua: câu trả lời của Host sẽ cho mình ra khỏi nhóm.
- **Lần xác nhận cuối**: mỗi câu trả lời của Host (long-poll, hay Host báo) xác nhận danh sách tới lúc đó (`Groups.SyncedAt`, giờ máy mình, ghi xuống khoảng 1 phút một lần). Ai biến khỏi danh sách thì được nhớ cùng lần xác nhận cuối còn có họ (`GroupDepartures`, 31 ngày), cho trường hợp danh sách mới không còn giờ rời của họ ([16 §3.6](16-group-chat.md)).
- **Đồng hồ của Host**: mỗi câu trả lời, thành viên lấy `now` trừ giờ máy mình lúc nhận được, lưu làm độ lệch (`Groups.HostOffsetMs`, chỉ ghi khi đổi quá 100 ms). Lấy lúc nhận chứ không lấy giữa lượt đi về, vì long-poll chờ ở Host; sai số là thời gian truyền một chiều, vài ms trong LAN. Giờ trong danh sách đã ký là giờ Host; đổi sang giờ máy mình bằng cách trừ độ lệch. Máy chưa từng gọi được Host thì độ lệch là 0.
- **Host báo ngay**: mỗi lần ký bản mới, Host gửi `POST /groups/{id}/roster` tới mọi thành viên đang online, không chờ họ hỏi. Máy thành viên chỉ nhận bản gửi từ chính Host. Host nhớ ai đã có bản mới nhất (gửi được, hoặc đã trả lời long-poll của họ kèm bản đó).
- **Việc còn dở**: bản có người bị loại mà một thành viên chưa có thì Host gửi ngay khi thấy người đó online, ví dụ sau khi Host khởi động lại. Long-poll của thành viên cũng lấy được nó trong vòng 15 giây khi Host mở lại.
- **Trước khi thoát**: bản có người bị loại mà chưa thành viên nào có thì Host gửi cho ai đang online và chờ tối đa 3 giây. Test chạy trong cùng một tiến trình, nơi lần gửi đang dở vẫn kịp tới dù không chờ, nên không đo được bước chờ này; nó dành cho app thật, tiến trình thoát hẳn sau khi dừng.
- **Không gọi được Host**: mỗi lần thử lại (15 giây), hỏi **một** thành viên đang online, chọn ngẫu nhiên, `GET /groups/{id}/roster?since={version}`; họ có bản mới hơn thì đưa. Như vậy chỉ cần một người biết là tin loại tới được những máy không gọi được Host, kể cả khi Host đã tắt. Một người một lượt để nhóm không có Host không ồn.
- Người bị loại không chặn được việc này: người khác vẫn đưa, và không ai sửa được danh sách mà không làm hỏng chữ ký.
- Còn hở: Host loại người khi không thành viên nào online, rồi tắt trước khi có ai online. Không có cách nào kín hẳn mà vẫn giữ chat khi Host offline: lúc đó chỉ Host biết, và Host không có mặt. Giấy thành viên có hạn do Host gia hạn đã được cân nhắc và không chọn (2026-10-22); thay vào đó, nhóm cần kín hẳn bật **Chỉ nhắn khi Host online** ([16 §3.7](16-group-chat.md)).
- Host bản cũ không ký: thành viên dùng danh sách như trước.

## 5. Quyền trong nhóm

| Hành động | Host | Thành viên |
|---|:---:|:---:|
| Gửi file cho thành viên khác (chọn cả nhóm hoặc từng người) | ✅ | ✅ |
| Duyệt / mời / loại thành viên | ✅ | ❌ |
| Đổi tên, đóng nhóm | ✅ | ❌ |
| Rời nhóm | — | ✅ |

## 6. Rời / bị loại / đóng nhóm

- **Rời:** `POST /groups/{id}/leave` → Host bỏ khỏi danh sách, các thành viên khác thấy ở lần poll sau. Host offline thì vẫn rời ở phía mình.
- **Bị loại:** Host bỏ khỏi danh sách. Lần poll sau người bị loại nhận `404` và xóa nhóm (có thông báo). Từ đó thành viên khác (sau khi cập nhật danh sách) và chính Host từ chối offer từ người này, cũng như không cho tải file đã gửi qua nhóm, kể cả khi vẫn là liên hệ; lần tải đang chạy dở bị cắt ngay (từ 2026-12-22).
- **Đóng nhóm:** Host xóa nhóm. Thành viên biết qua `404` ở lần poll sau, kể cả khi đang offline lúc đóng.
- File đã gửi/nhận trước đó **không bị ảnh hưởng**: của ai vẫn là của người đó.

## 7. Gửi file trong nhóm

- Offer gửi cho thành viên mang `groupId`. Người nhận chấp nhận khi người gửi là Trusted, **hoặc** cả hai cùng trong nhóm `groupId` theo danh sách mình đang giữ ([04 §4.2](04-identity-security.md)). Người gửi kiểm tra tương tự khi người nhận tải.
- Gửi từ trang Nhóm: kéo file vào nhóm (hoặc [Gửi file cho nhóm]) → hộp chọn người nhận, mặc định tick cả nhóm trừ mình.
- Gửi từ "Xóm": thẻ của người cùng nhóm (chưa Kết nối) cũng nhận file khi kéo thả / menu chuột phải, offer gắn với nhóm chung.
- Tự nhận file chỉ áp dụng cho liên hệ Trusted, không áp dụng cho thành viên nhóm.

## 8. Giới hạn

| Tham số | Giá trị |
|---|---|
| Thành viên / nhóm | 100 |
| Nhóm Host / máy | 10 |
| Nhóm tham gia / máy | 50 |
| Tên nhóm | 1–40 ký tự |
| Nhóm hiện trong presence | 5 (bớt nhóm cuối nếu gói UDP quá 1.200 byte) |

GPO `DisableGroups = 1` tắt toàn bộ: không tạo/vào/mời, không quảng bá nhóm, endpoint nhóm trả `404`, và chỉ nhận file từ liên hệ Trusted.
