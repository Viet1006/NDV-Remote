# NDV Remote

Điều khiển máy Windows từ xa, dùng cá nhân, không tốn phí. Hai máy nối với nhau qua mạng riêng Tailscale.

## Cài đặt

Làm lần lượt trên **cả hai máy**. Máy nào đã có Tailscale thì bỏ qua bước 1, chỉ cần kiểm tra hai máy đang dùng cùng một tài khoản.

### Bước 1: Cài Tailscale

Tailscale nối hai máy thành một mạng riêng, để máy này thấy máy kia dù khác Wi-Fi hay khác nhà. Gói Personal miễn phí cho cá nhân.

**1.1.** Mở https://tailscale.com/download/windows và bấm **Download Tailscale for Windows**.

![Bấm nút Download Tailscale for Windows](docs/images/01-tai-tailscale.png)

**1.2.** Mở file vừa tải và làm theo hướng dẫn cài. Windows hỏi quyền thì bấm **Yes**.

**1.3.** Cài xong mà trang đăng nhập chưa tự hiện: bấm mũi tên **^** ở góc phải thanh taskbar **(1)**, bấm biểu tượng Tailscale **(2)** rồi chọn **Log in**.

![Bấm mũi tên ở khay hệ thống rồi bấm biểu tượng Tailscale](docs/images/02-khay-he-thong.png)

**1.4.** Trình duyệt mở trang đăng nhập: chọn một cách đăng nhập **(1)**, ví dụ **Sign in with Google**. Được hỏi kết nối máy này thì bấm **Connect**. Lần đầu đăng nhập thì Tailscale tự tạo tài khoản.

![Chọn cách đăng nhập](docs/images/04-dang-nhap.png)

**1.5.** Sang máy kia làm lại từ 1.1, **đăng nhập đúng tài khoản vừa dùng**. Máy đầu chọn Google thì máy sau cũng chọn Google với cùng địa chỉ Gmail. Khác tài khoản thì NDV Remote sẽ từ chối.

**1.6.** Kiểm tra: bấm lại biểu tượng Tailscale trên từng máy. Phải thấy chữ **Connected** và **cùng một email** ở ô **(1)**.

![Menu Tailscale hiện Connected và email đang đăng nhập](docs/images/03-menu-tailscale.png)

### Bước 2: Cài NDV Remote

**2.1.** Mở [trang tải](https://github.com/Viet1006/NDV-Remote/releases/latest), kéo xuống phần **Assets** và bấm **NdvRemote.exe (1)**. Hai file "Source code" bên dưới không cần tải.

![Bấm NdvRemote.exe trong phần Assets](docs/images/06-tai-ndv-remote.png)

**2.2.** Mở file vừa tải. Nếu Windows hiện bảng xanh vì file chưa có chữ ký số: bấm **More info (1)**, rồi bấm **Run anyway (2)**.

![Bấm More info rồi bấm Run anyway](docs/images/07-smartscreen.png)

**2.3.** Windows hỏi quyền admin: trên máy **bị điều khiển** thì bấm **Yes (1)** để điều khiển được cả UAC và màn hình khóa. Máy chỉ dùng để điều khiển máy khác thì bấm **No** cũng được. Nếu Windows hỏi về tường lửa thì bấm **Allow (2)**.

![Bấm Yes ở hộp xin quyền admin và Allow ở hộp tường lửa](docs/images/08-quyen-admin-tuong-lua.png)

**2.4.** Trên máy của bạn, chọn máy kia trong danh sách **(1)** rồi bấm **Kết nối (2)**.

![Chọn máy kia rồi bấm Kết nối](docs/images/09-ket-noi.png)

### Bước 3: Để máy bị điều khiển luôn vào được từ xa (nên làm)

**3.1. Kết nối được cả khi chưa ai đăng nhập Windows**, ví dụ sau khi khởi động lại: bấm biểu tượng Tailscale ở khay, chọn **Settings** (ô **(2)** trong ảnh ở mục 1.6), rồi bật **Run unattended (1)**. Bản Tailscale cũ hơn thì mục này nằm trong **Preferences**.

![Bật Run unattended trong Settings của Tailscale](docs/images/05-run-unattended.png)

**3.2. Không bị rớt sau vài tháng:** mặc định 180 ngày Tailscale bắt đăng nhập lại một lần, tới hạn mà bạn đang ở xa thì không vào được. Mở [trang quản lý máy](https://login.tailscale.com/admin/machines), bấm **...** cạnh máy đó, chọn **Disable key expiry**. Đổi lại, nếu mất máy thì phải tự vào trang này xóa nó đi.

**3.3. Không cho máy ngủ:** Settings > System > Power, đặt Sleep là **Never** khi cắm điện. Tắt màn hình thì không sao.

### Không kết nối được?

| Hiện tượng | Cách xử lý |
|---|---|
| Không thấy máy kia trong danh sách | Máy kia chưa bật Tailscale, hoặc hai máy khác tài khoản. Xem lại ở [trang quản lý máy](https://login.tailscale.com/admin/machines) rồi bấm **Tải lại danh sách** |
| "Máy kia chỉ nhận máy đăng nhập cùng tài khoản Tailscale" | Đăng xuất Tailscale ở một máy rồi đăng nhập lại đúng tài khoản. Nếu đổi tài khoản ở máy bị điều khiển thì gỡ chế độ hệ thống rồi bật lại |
| "Máy kia không trả lời" | Máy kia đang tắt, đang ngủ hoặc mất mạng |
| "Máy kia chưa bật chế độ cho điều khiển" | Mở NDV Remote ở máy kia |

## Sử dụng

- Trên máy cần điều khiển: để app mở, máy kia sẽ thấy nó trong danh sách.
- Trên máy của bạn: chọn máy ở cột phải (hoặc gõ địa chỉ), bấm **Kết nối**. Không cần mật khẩu.
- Máy điều khiển còn chạy bản 0.4.0 trở về trước: gõ `ndvremote` vào ô mật khẩu.

| Việc | Cách làm |
|---|---|
| Vào/ra toàn màn hình | `Ctrl+Alt+Enter` |
| Hiện thanh công cụ khi toàn màn hình | Đưa chuột lên sát mép trên |
| Giữ `Alt+Tab`, phím Windows ở lại máy mình | Bỏ chọn "Gửi phím Windows, Alt+Tab" |
| Copy/paste chữ và hình ảnh | Copy ở máy này, paste ở máy kia như bình thường, dùng được cả hai chiều khi đang kết nối. Copy hình cần bản 0.6.0 trở lên ở cả hai máy, mỗi hình tối đa 30 MB. Copy file thì dùng nút **Gửi file** |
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

- Muốn kết nối được cả khi chưa ai đăng nhập Windows (ví dụ sau khi khởi động lại): bật **Run unattended** trong Tailscale trên máy đó, xem [bước 3](#bước-3-để-máy-bị-điều-khiển-luôn-vào-được-từ-xa-nên-làm).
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
