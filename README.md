# NDV Remote

Điều khiển máy Windows từ xa, dùng cá nhân, không tốn phí. Hai máy nối với nhau qua mạng riêng Tailscale.

## Cài đặt (làm trên cả hai máy)

1. Cài Tailscale từ https://tailscale.com/download/windows và đăng nhập **cùng một tài khoản** trên cả hai máy.
2. Tải `NdvRemote.exe` ở mục [Releases](https://github.com/Viet1006/NDV-Remote/releases/latest) (không cần tải source code) rồi mở lên. Không cần cài .NET.
3. Lần đầu, Windows có thể hỏi về tường lửa: bấm **Allow / Cho phép**.
   Nếu SmartScreen cảnh báo vì file chưa có chữ ký số, chọn **More info > Run anyway**.

## Sử dụng

- Trên máy cần điều khiển: để app mở, máy kia sẽ thấy nó trong danh sách.
- Trên máy của bạn: chọn máy ở cột phải (hoặc gõ địa chỉ), bấm **Kết nối**. Không cần mật khẩu.
- Máy điều khiển còn chạy bản 0.4.0 trở về trước: gõ `ndvremote` vào ô mật khẩu.

| Việc | Cách làm |
|---|---|
| Vào/ra toàn màn hình | `Ctrl+Alt+Enter` |
| Hiện thanh công cụ khi toàn màn hình | Đưa chuột lên sát mép trên |
| Giữ `Alt+Tab`, phím Windows ở lại máy mình | Bỏ chọn "Gửi phím Windows, Alt+Tab" |
| Copy/paste chữ | Copy ở máy này, paste ở máy kia như bình thường |
| Hình giật vì mạng chậm | Chọn "Mượt, nhẹ mạng (720p, 60 hình/giây)", vẫn giật thì chọn "Tiết kiệm mạng (720p)" |

Bấm X thì app thu xuống khay hệ thống và vẫn nhận kết nối. Muốn thoát hẳn: chuột phải vào biểu tượng ở khay, chọn **Thoát**.

## Chat và chuyển file

Cả hai máy phải dùng bản 0.4.0 trở lên. Khi đang điều khiển, bấm **Chat và file** trên thanh công cụ.

- **Gửi sang máy kia:** kéo thả file hoặc thư mục vào hình màn hình máy kia (hoặc cửa sổ chat), hay bấm **Gửi file**.
- **Lấy từ máy kia về:** bấm **Lấy file từ máy kia**. Hộp chọn file mở trên màn hình máy kia, chọn xong là file tự gửi về.
- File nhận được nằm trong **Downloads**, trùng tên thì thêm số (1), (2). Muốn đổi chỗ lưu thì sửa `ReceiveFolder` trong `%APPDATA%\NDV Remote\settings.json` lúc app đã thoát.
- Người ngồi ở máy kia tự gửi file sang thì máy bạn hỏi trước khi nhận.
- File tự nhường đường truyền cho hình. Rớt mạng giữa chừng thì phải gửi lại từ đầu.
- Tin nhắn không được lưu lại sau khi đóng app.

## Điều khiển UAC và màn hình khóa (chế độ hệ thống)

Mở NDV Remote là app tự xin bật chế độ này: bấm **Yes** một lần ở hộp thoại Windows là xong. Lần đầu phải ngồi trước máy đó, vì lúc này chưa bấm được UAC từ xa. Bấm **No** thì lần mở app sau sẽ hỏi lại.

App được chép vào `C:\Program Files\NDV Remote` và tự chạy cùng Windows với quyền hệ thống. Biểu tượng ở khay luôn hiện để người ngồi trước máy biết khi nào đang bị điều khiển.

- Muốn kết nối được cả khi chưa ai đăng nhập Windows (ví dụ sau khi khởi động lại): bật **Preferences > Run unattended** trong Tailscale trên máy đó.
- Cập nhật bản mới: mở file exe mới, đồng ý thay bản đang chạy rồi bấm **Yes**.
- Đổi Tailscale sang tài khoản khác: phải gỡ chế độ hệ thống rồi bật lại, vì nó chỉ nhận tài khoản lúc cài.
- Chat và chuyển file cần có người đã đăng nhập Windows và biểu tượng NDV Remote ở khay. File do app của người đó đọc/ghi, không phải tiến trình quyền hệ thống.
- Gỡ: bấm **Gỡ chế độ hệ thống** trong app, hoặc gỡ "NDV Remote" trong Settings > Apps. Gỡ trong app thì lần sau không tự bật lại nữa.
- Gặp lỗi: xem `C:\Program Files\NDV Remote\service.log`.
- Máy do công ty/trường học quản lý: app không tự bật. Hỏi IT trước, rồi bấm **Điều khiển cả UAC và màn hình khóa**.

## Giới hạn hiện tại

- Chưa cài chế độ hệ thống thì không điều khiển được UAC, màn hình khóa và cửa sổ đang chạy bằng quyền admin, app cũng không tự mở cùng Windows.
- Chưa gửi được tổ hợp Ctrl+Alt+Del. Máy nào bắt bấm tổ hợp này mới hiện ô mật khẩu thì chưa mở khóa từ xa được.
- Máy đang ngủ (Sleep) thì không kết nối được.
- Hình được nén và giải nén trên card đồ họa; card không hỗ trợ thì app tự dùng CPU, chậm hơn nhưng vẫn chạy.
- Chỉ hiện màn hình chính. Chưa có âm thanh.

## Bảo mật

- App chỉ mở cổng `47820` trên địa chỉ Tailscale, không mở ra LAN hay Internet. Dữ liệu trên đường truyền do Tailscale mã hóa.
- Không có mật khẩu. App chỉ nhận máy đăng nhập **cùng tài khoản Tailscale**; máy của người khác, máy được chia sẻ và máy gắn tag đều bị từ chối.
- Vì vậy ai dùng được một máy trong tài khoản Tailscale của bạn là điều khiển được máy này. Hãy bật xác thực hai lớp cho tài khoản dùng để đăng nhập Tailscale, và gỡ máy không dùng nữa khỏi Tailscale.
- Chế độ hệ thống ghi nhớ tài khoản Tailscale lúc cài, chỉ admin sửa được. Nó từ chối kết nối từ chính máy đó, để chương trình quyền thường không tự bấm Yes ở UAC được.

## Cho người phát triển

- `./build.ps1`: đóng gói ra `dist/NdvRemote.exe`.
- `dotnet run --project tests/NdvRemote.Tests -c Release`: chạy test.
- `NdvRemote.exe --loopback --data <thư mục>`: tự kết nối trong một máy qua `127.0.0.1` để thử.
