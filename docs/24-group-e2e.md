# 24 — Mã hóa đầu-cuối cho nhóm có máy chủ (G7)

> Trạng thái: **đã chốt thiết kế** (2026-12-22, §10), **G7a xong** (§4.5); G7b–G7d là kế hoạch. Nối tiếp [23](23-group-server.md) (§9 Q4: có làm, sau các tính năng cơ bản). Chỉ nói về nhóm có máy chủ: chat 1-1, nhóm P2P và file gửi thẳng đã đi thẳng giữa hai máy qua mTLS, không ai ở giữa để đọc.

## 1. Vấn đề, và khi nào cần

Từ G2 tới G6, máy chủ nhóm giữ tin và file ở dạng đọc được. Ai mở được ổ đĩa, bản sao lưu hay tài khoản quản trị của máy chủ là đọc được mọi nhóm trên đó.

| Lo ngại | Cách rẻ nhất |
|---|---|
| Mất ổ đĩa, mất máy chủ, vứt ổ cũ | **BitLocker** là đủ, không cần G7 |
| Bản sao lưu bị lộ | Mã hóa bản sao lưu; G7 cũng giải quyết |
| Người quản trị máy chủ đọc tin của nhóm | **Cần G7** |
| Máy chủ bị chiếm quyền | **Cần G7** |

Đổi lại, với nhóm đã mã hóa thì công ty **không** xem lại được nội dung từ máy chủ, kể cả khi có lý do chính đáng (kiểm toán, tranh chấp, nhân viên nghỉ việc). Đây là điều đã chốt ở K2.

## 2. Bảo vệ được gì, không bảo vệ được gì

**Máy chủ không đọc được:** chữ của tin, tin thoại, dạng sóng, ai được nhắc tên, tin nào được trả lời, cảm xúc nào, lời mới khi sửa tin, nội dung file, tên file và thư mục, ảnh nhỏ, lời nhắn kèm file.

**Máy chủ vẫn biết:** nhóm có những ai, tên nhóm, ai gửi lúc nào, cỡ của tin và file, ai đã nhận hay đã xem, tin nào bị sửa, thu hồi hay thả cảm xúc. Máy chủ cần những thứ này để giao tin, tính hạn mức và dọn theo hạn.

**Không chống được:**

- Thành viên tự chụp màn hình hay chuyển tiếp. Người bị loại vẫn giữ những gì đã nhận.
- Máy của thành viên bị chiếm: tin đã giải mã nằm trong máy đó như bây giờ.
- Máy chủ xóa hay không giao tin. Số đếm của tác giả ([23 §5.3](23-group-server.md)) vẫn báo "thiếu tin" như nay.

## 3. Chỗ dễ sai nhất: ai là thành viên

Mã hóa vô ích nếu máy chủ tự thêm được một "thành viên" và các máy ngoan ngoãn đưa khóa cho nó. Hiện danh sách thành viên do **máy chủ ký**, nên không dùng để quyết định đưa khóa được.

Mỗi máy tự dựng danh sách từ **lệnh có chữ ký của chủ nhóm**, vốn đã có và đã lưu trên máy chủ (`GroupCommands`):

- Gốc là lệnh `create`. Id của nhóm mã hóa là mã băm của chính lệnh đó (cắt còn 128 bit, vẫn 32 ký tự như nay), nên không ai đổi được chủ nhóm mà giữ id.
- `approve`, `invite`, `remove`, `add-owner`, `remove-owner` chỉ tính khi người ký có quyền tại thời điểm đó trong chuỗi.
- Thêm lệnh `leave` do chính người rời ký. Nay rời nhóm chỉ là một lần gọi, không có chữ ký.
- Mỗi lệnh chứa mã băm của lệnh trước, thành một chuỗi. Hai chủ nhóm ra lệnh cùng lúc thì lệnh sau nhận `409`, lấy đầu chuỗi mới rồi ký lại.
- Mỗi tin mang mã băm của lệnh mới nhất mà tác giả biết. Máy nhận thấy một mã lạ thì hỏi máy chủ phần thiếu; máy chủ không đưa được thì app báo "Máy chủ giấu thay đổi thành viên". Nhờ vậy, giấu một lệnh loại người chỉ được tới khi có thành viên biết lệnh đó nhắn tin.

Người **xin vào** một nhóm tìm thấy trên mạng chỉ biết nhóm qua máy chủ, nên hộp xin vào hiện chủ nhóm kèm mã máy, và ghi rõ nếu đó là liên hệ. Người **được mời** nhận id nhóm thẳng từ máy của người mời, không qua máy chủ.

## 4. Khóa

### 4.1 Khóa mã hóa của từng máy

Mỗi máy có thêm một cặp khóa P-256 chỉ để trao khóa (ECDH), kèm **thẻ khóa**: `DeviceId`, khóa công khai, giờ tạo, chữ ký bằng khóa thiết bị. Máy chủ không tráo được thẻ vì không ký thay được.

Không dùng luôn khóa thiết bị: chứng chỉ hiện chỉ cho ký (`DigitalSignature`), nên .NET trả `null` khi xin khóa ECDH từ chứng chỉ (đã thử, 2026-12-22), và một khóa làm hai việc là điều nên tránh.

Khóa này nằm cạnh danh tính, bảo vệ như danh tính (DPAPI, Android Keystore), và vào bản sao lưu danh tính ([ADR-013](decisions.md)). Phục hồi từ bản sao lưu cũ chưa có khóa này thì máy tạo khóa mới; thành viên khác thấy thẻ khóa mới hơn thì bọc lại khóa nhóm cho máy đó.

### 4.2 Khóa nhóm, theo đợt

- **Khóa nhóm** là 256 bit ngẫu nhiên, đánh số đợt 1, 2, 3…
- **Bản ghi đợt khóa**: số đợt, đầu chuỗi lệnh lúc tạo, dấu cam kết của khóa (HMAC, không lộ khóa), chữ ký của người tạo; kèm khóa nhóm đã bọc riêng cho từng người (ECDH với một khóa tạm, HKDF-SHA256, AES-256-GCM). Máy nhận mở khóa ra rồi so với dấu cam kết, nên bất kỳ thành viên nào bọc hộ cũng được mà không giả được khóa. Máy chủ giữ các bản ghi ở bảng riêng, không ở nhật ký nhóm: chúng phải còn khi tin đã hết hạn.
- Bản ghi còn chứa **khóa của đợt trước, mã hóa bằng khóa đợt này**. Có khóa mới nhất là lần ngược được các đợt cũ, nên người mới vào hay máy vừa phục hồi đọc được lịch sử mà không ai phải bọc lại từng đợt.

Bọc khóa cho nhóm 100 người mất khoảng 0,45 giây trên laptop thử, 0,2 giây trên OPPO, 0,4 giây trên Nubia. Việc này chỉ xảy ra khi thành viên thay đổi, nên chấp nhận được.

### 4.3 Khi nào đổi khóa

**Quy tắc duy nhất:** một đợt khóa hết dùng để gửi khi, sau lệnh mà nó dựa vào, chuỗi lệnh có người rời, bị loại, hoặc có người vào mà không được đọc tin cũ. Máy sắp gửi thấy vậy thì tự tạo đợt mới trước. Xét theo chuỗi lệnh chứ không so hai danh sách, nên người bị loại rồi được cho vào lại vẫn làm đổi khóa.

| Việc | Khóa |
|---|---|
| Loại người | Máy của chủ nhóm gửi đợt mới ngay sau lệnh loại |
| Tự rời | Người nhắn tiếp theo tạo đợt mới; không cần chủ nhóm online |
| Duyệt, mời, nhóm cho xem tin cũ | Chủ nhóm bọc khóa hiện tại cho người mới; không đổi đợt |
| Duyệt, mời, nhóm "chỉ thấy tin từ lúc vào" | Đợt mới, **không** kèm khóa đợt trước |
| Hai máy cùng tạo một đợt | Máy chủ nhận bản đầu tiên, bản sau nhận `409` rồi dùng đợt vừa có |

Máy chủ cũng từ chối tin dùng đợt cũ, nhưng đó chỉ là lớp phụ: mỗi máy tự áp dụng quy tắc này, không dựa vào máy chủ.

### 4.4 Lấy thẻ khóa của người mới

- **Xin vào:** thẻ khóa đi kèm yêu cầu, chủ nhóm thấy khi duyệt.
- **Mời:** máy của chủ nhóm vốn gọi thẳng máy được mời. Đổi thứ tự: gọi trước, lấy thẻ khóa trong câu trả lời, rồi mới gửi lệnh `invite` kèm khóa đã bọc. Người được mời vào lúc nào cũng đọc được ngay, chủ nhóm không cần online.
- Vì lý do nào đó mà một thành viên chưa có khóa thì app ghi "Chưa có khóa để đọc, sẽ hiện khi một thành viên khác online", và máy thành viên nào có khóa sẽ tự bọc thêm cho họ.

### 4.5 Đã làm ở G7a (2026-12-22)

Phần nền, **chưa có trên giao diện**: người dùng chưa tạo được nhóm mã hóa. Nhóm mã hóa tạo trong test cũng bị khóa nhắn tin, và máy chủ từ chối file của nhóm đó cho tới G7b, G7c.

- **Khóa của máy** (`EncryptionKeyStore`, `encryption.key.dpapi`): tạo lúc mở app lần đầu sau khi cập nhật, vào bản sao lưu danh tính. Khôi phục bản sao lưu cũ không có khóa này thì tạo khóa mới.
- **Chuỗi lệnh** (`GroupChain`, chữ ký `shore-group-command/2`): máy thành viên lưu lại các lệnh đã nhận, nên máy chủ không rút lại được lệnh nào, kể cả sau khi app mở lại. Lệnh từ chối người xin vào không nằm trong chuỗi, vì không liên quan tới thành viên. Người được mời mà chưa vào cũng tính là thành viên khi trao khóa.
- **Đợt khóa** (`GroupKeys` ở máy thành viên, `GroupServerKeys` ở máy chủ): khóa nhóm chỉ nằm trong bộ nhớ; mở app thì lấy lại bản đã bọc từ máy chủ. Thành viên nào đồng bộ mà thấy người khác thiếu khóa thì bọc cho họ, nếu theo chuỗi lệnh họ được có.
- **Danh sách thành viên của nhóm mã hóa** chỉ gồm người có trong chuỗi lệnh. Máy chủ kể thêm ai thì người đó bị bỏ qua, và trạng thái nhóm thành `Tampered`; khi đó máy không gửi gì.
- **Mời**: máy được mời trả thẻ khóa ngay trong câu trả lời lời mời. Bản cũ không trả thì chủ nhóm thấy "Máy này cần cập nhật Shore để vào nhóm mã hóa."
- **Đã thử trên OPPO và Nubia** (2026-12-22, app thử riêng): tạo khóa, ký thẻ, bọc và mở khóa nhóm, mở khóa do PC bọc đều đúng. Chưa thử cả nhóm mã hóa giữa các máy thật: chưa có giao diện để tạo.

Hạn chế:

- Máy **mới vào** nhóm chưa có gì để so. Máy chủ giấu với máy đó cả lệnh mới nhất lẫn các đợt khóa sau lệnh ấy thì chưa bị phát hiện; tới khi tin mang đầu chuỗi lệnh (G7b) mới lộ.
- Khôi phục máy chủ từ **bản sao lưu cũ** làm mất các lệnh sau bản đó. Thành viên thấy máy chủ rút lại lệnh nên báo `Tampered`, và nhóm đứng. Cần cách để chủ nhóm đưa lại các lệnh còn thiếu: làm ở G7d.
- Chủ nhóm bật "chỉ thấy tin từ lúc vào" rồi tắt đi: người vào sau chỉ đọc ngược được tới lần cắt gần nhất.

## 5. Tin nhắn

- Nội dung gộp thành một khối, mã hóa AES-256-GCM. Khóa của từng tin sinh bằng HKDF từ khóa nhóm và id tin, nên không bao giờ dùng lại một cặp khóa và nonce cho hai tin.
- Phần để ngoài: id nhóm, id tin, tác giả, giờ gửi, số đếm, số đợt khóa, đầu chuỗi lệnh. GCM gắn chặt phần này với nội dung, nên không ghép được nội dung của tin này sang tin khác.
- Tác giả ký **bản mã** cùng phần để ngoài (`shore-group-chat/4`). Máy chủ vẫn kiểm được chữ ký và thành viên như nay mà không cần đọc.
- Sửa tin và cảm xúc làm cùng cách. Thu hồi không có nội dung nên giữ nguyên.
- Mã hóa lúc **gửi**, không phải lúc soạn: tin chờ gửi luôn dùng đợt khóa đúng tại lúc đi.
- Máy nhận giải mã rồi lưu như nay, nên tìm kiếm, trả lời, thông báo không đổi gì.

## 6. File

Yêu cầu: vẫn tải lên theo khúc, đi tiếp khi đứt, và tải tiếp sau khi mở lại app ([06 §5](06-file-transfer.md)).

- Mỗi lượt gửi có một khóa ngẫu nhiên, nằm trong danh sách file; danh sách này mã hóa bằng khóa nhóm.
- File chia khúc 2 MiB như nay, mỗi khúc mã hóa riêng và gắn với số thứ tự khúc, id file và cỡ file, nên không đảo, cắt hay ghép khúc được. Mỗi khúc dài thêm 28 byte.
- Nonce của khúc tính từ chính nội dung khúc (HMAC với khóa riêng), không dùng số thứ tự. Tải lại từ đầu thì ra đúng bản mã cũ; còn nếu file gốc lỡ bị sửa mà app không nhận ra thì vẫn không dùng lại nonce cho nội dung khác.
- Danh sách có chữ ký chứa hai mã băm: của **bản mã** để ngoài (máy chủ so với thứ nó nhận, như nay) và của **bản gốc** ở trong (máy nhận kiểm lần cuối, như nay).
- Máy nhận ghi thẳng bản gốc xuống `.skpart`. Tải tiếp thì lùi về đầu khúc gần nhất, đổi sang vị trí tương ứng trong bản mã.
- Để ngoài: id file, cỡ, số file. Tên, đường dẫn, giờ sửa, ảnh nhỏ nằm trong phần mã hóa.

Tốc độ: AES-256-GCM đo được khoảng 1,5 GB/s mỗi nhân trên laptop thử, gấp hơn 10 lần dây 1 Gbps. Trên điện thoại (bản Debug, 2026-12-22): OPPO 370–480 MB/s, Nubia khoảng 235 MB/s, vẫn gấp đôi dây 1 Gbps.

## 7. Nhóm đang có, và bản cũ

- Máy chủ và app báo cap `group-e2e`. Tạo nhóm mã hóa cần máy chủ có cap. App chưa có cap mà xin vào thì chủ nhóm thấy "Máy này cần cập nhật Shore" và chưa duyệt được.
- Id của nhóm đang có không phải mã băm của lệnh `create`, và các lệnh cũ không nối chuỗi. Muốn chuyển thì chủ nhóm ký một lệnh `encrypt` chốt danh sách hiện tại làm gốc mới. Mỗi thành viên phải tin danh sách do máy chủ đưa đúng một lần đó, nên máy chủ nhóm hiện danh sách cho chủ nhóm xem lại trước khi ký.
- Tin và file có trước lúc chuyển vẫn đọc được trên máy chủ cho tới khi hết hạn. App phải nói rõ điều này.

## 8. Giao diện

- Hộp Tạo nhóm và trang Nhóm: "Mã hóa đầu-cuối: máy chủ không đọc được tin và file".
- Nhóm chưa mã hóa ghi rõ: "Người quản trị máy chủ đọc được tin và file của nhóm này".
- Cảnh báo chỉ có ba loại: chưa có khóa để đọc (§4.4), máy chủ giấu thay đổi thành viên (§3), và tin không giải mã được dù có khóa.

## 9. Đã cân nhắc

- **MLS (RFC 9420):** chuẩn cho nhóm rất lớn, đổi khóa liên tục. .NET không có sẵn thư viện, giao thức phức tạp, và người mới vào không đọc được tin cũ theo thiết kế. Quá sức cần cho nhóm tối đa 100 người.
- **Khóa riêng cho từng người gửi (kiểu Signal):** mỗi thành viên phải phát khóa của mình cho mọi người, và phát lại khi có người bị loại. Được thêm việc lộ khóa cũ không lộ tin cũ, nhưng lịch sử cho người mới lại cần chính các khóa đó.
- **Chỉ mã hóa ổ đĩa máy chủ:** rẻ, nên làm trong mọi trường hợp, nhưng không chặn người quản trị.
- **Chọn: khóa nhóm theo đợt.** Hạn chế phải chấp nhận: lộ khóa mới nhất thì đọc được cả lịch sử còn trên máy chủ. Với nhóm cho người mới xem tin cũ thì điều này vốn không tránh được.

## 10. Quyết định

Người dùng chốt cả bốn theo đề xuất (2026-12-22).

| # | Câu hỏi | Quyết định |
|---|---|---|
| K1 | Nhóm mới trên máy chủ có mã hóa sẵn không? | **Có, bật sẵn**; người tạo tắt được trong hộp Tạo nhóm |
| K2 | IT có được cấm hay ép mã hóa, hoặc giữ khóa khôi phục? | GPO trên máy chủ: **cho phép** (mặc định) / **bắt buộc** / **tắt**. **Không** có khóa khôi phục: công ty cần xem lại nội dung thì đặt "tắt", và mọi người thấy rõ nhóm không mã hóa |
| K3 | Nhóm đang có thì sao? | Chủ nhóm bật bằng một nút, **không tắt lại được** (§7) |
| K4 | Người mới vào có đọc được tin cũ không? | **Có như nay**; chủ nhóm đã có tùy chọn "chỉ thấy tin từ lúc vào" |

## 11. Các bước

| Bước | Nội dung | Xong khi |
|---|---|---|
| **G7a** ✅ (2026-12-22, §4.5) | Khóa mã hóa của máy, thẻ khóa, sao lưu; chuỗi lệnh và danh sách tự kiểm; bản ghi đợt khóa | Test: máy chủ giả thêm thành viên, giấu lệnh, tráo thẻ khóa đều bị phát hiện. ECDH và AES-GCM chạy trên hai điện thoại thử |
| **G7b** | Tin, sửa, cảm xúc, tin thoại | Test tìm không thấy chữ đã nhắn trong DB và log của máy chủ; người bị loại không đọc được tin sau đó, kể cả khi có bản sao DB máy chủ |
| **G7c** | File và ảnh nhỏ | Test tìm không thấy tên và nội dung file trên ổ máy chủ; tải lên và tải về đi tiếp được sau khi giết app hay máy chủ; tốc độ giảm không quá 10% |
| **G7d** | Giao diện, chuyển nhóm đang có, GPO, bản cũ, máy chủ khôi phục từ bản sao lưu cũ (§4.5); thử PC + OPPO + Nubia | Loại một điện thoại lúc điện thoại kia đang tắt; mở lại thì đọc được mọi tin và khóa đã đổi |

Bật cho người dùng sau G7c: nhóm mã hóa tin mà không mã hóa file dễ làm người dùng hiểu nhầm.
