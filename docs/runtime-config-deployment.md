# Bảo vệ connection string và machineKey trên Plesk (ASP.NET MVC 5)

Hai cấu hình trong `Web.config` được chuyển thành tham chiếu đến các file riêng
trong `App_Data/ITExamConfig`, phù hợp với cách dự án lưu khóa Google hiện có.
Nhánh này **không đổi mật khẩu database, không xoay khóa production và không
tự publish**. Cấu hình cũ từng nằm trong Git, phải coi như đã bị lộ.

## Cấu hình cục bộ trên Windows

1. Sau khi lấy bản sửa, mở PowerShell tại thư mục repo. Chạy:

   ```powershell
   .\tools\Setup-ITExamConfig.ps1
   ```

2. Nhập connection string của **database dành cho máy phát triển** vào lời
   nhắc ẩn. Script dùng `SqlConnectionStringBuilder`, bật MARS và tắt
   PersistSecurityInfo, giữ các tùy chọn khác của chuỗi kết nối. Có thể dùng
   Windows Authentication. Không nhập khóa cũ hoặc gửi thông tin thật qua chat.
3. Script sinh mới hai khóa ngẫu nhiên mật mã HMACSHA256/AES và tạo
   `App_Data/ITExamConfig/connectionStrings.config`, `machineKey.config`.
   Hai file bị Git ignore. Không đưa file thật vào project hoặc Git.
4. Chạy Visual Studio/IIS Express; kiểm tra đăng nhập, bài giảng tương tác,
   làm bài thực hành, autosave/nộp bài/chấm điểm và trạng thái session.
   Cần hai file trước khi ứng dụng khởi động; file thiếu/sai sẽ gây lỗi cấu hình.

## Chuẩn bị production, chưa đổi gì trong giờ thi

1. Đặt lịch bảo trì ngoài giờ học/thi; sao lưu có kiểm soát và xác nhận
   quyền quản lý database/app pool. Tạo mật khẩu SQL mới qua Plesk theo quy
   trình của nhà cung cấp (nếu có thể tạo user ứng dụng mới với quyền tối
   thiểu rồi chuyển trước khi thu hồi user cũ). Không tái sử dụng khóa bí mật
   đã nằm trong lịch sử Git. Không gửi mật khẩu qua chat.
2. Sinh bộ cấu hình production **riêng** vào thư mục cục bộ ngoài repository,
   chỉ dành cho thầy; nhập connection string mới khi được hỏi:

   ```powershell
   .\tools\Setup-ITExamConfig.ps1 -OutputDirectory "C:\ITExam-Private\Production"
   ```

   Dùng thư mục mới nếu đã chứa file. Không tải thư mục này lên cloud/Git.
   Giữ bản sao dự phòng mã hóa và hạn chế quyền đọc; không dùng lại bộ khóa local.
3. Qua Plesk File Manager hoặc FTP bảo mật, đưa đúng hai file thật lên
   `App_Data/ITExamConfig/` trong thư mục gốc website. Tạo thư mục nếu chưa có.
   Giữ nguyên các file nhạy cảm khác như `App_Data/keys_sa.json` và
   `AppSettings.config`. Kiểm tra tài khoản application pool riêng và quyền
   NTFS: chỉ danh tính ứng dụng và tài khoản quản trị được phép đọc. App_Data
   bị IIS chặn theo mặc định; hãy xác minh trên hosting với **file thử không
   chứa dữ liệu nhạy cảm**, sau đó xóa file thử. Nếu không xác minh được ACL
   hoặc có thể tải file qua HTTP, chưa cài cấu hình thật.
4. Publish phiên bản mã nguồn mới. Không thay đổi phần `sessionState` trong
   Web.Release.config; tiếp tục dùng `ItExamDbConnection`. Tệp private bị loại
   khỏi package bởi `itexam-v2.wpp.targets`. Không copy file mẫu thành file thật.
   - **Web Deploy:** bỏ chọn *Remove additional files at destination* trong
     lần rollout đầu; WPP có skip rules cho thư mục và file, nhưng chưa được
     kiểm thử với hosting thực tế. Kiểm tra preview nếu có.
   - **Publish Folder / ZIP:** publish vào thư mục mới, kiểm tra ZIP không
     chứa hai file private, chỉ giải nén/ghi đè các file ứng dụng; không xóa
     toàn bộ thư mục website, không ghi đè App_Data bằng thư mục sạch.
   - **FTP/FileZilla/Plesk Git:** chỉ đồng bộ file ứng dụng, không mirror xóa
     file production; kiểm tra hai file sau bước deploy.
5. Khởi động lại ứng dụng nếu cần, kiểm tra trang đăng nhập, quyền các vai
   trò, bài giảng, tạo bài thực hành, làm/nộp và chấm bài thi. Quan sát log
   IIS/ASP.NET, không bật lỗi chi tiết cho truy cập công khai. Thay machineKey
   có thể vô hiệu cookie, antiforgery token, token bài giảng đang tồn tại; yêu
   cầu đăng nhập lại, không thực hiện lúc thi.
6. Thu hồi mật khẩu SQL cũ sau khi xác nhận ứng dụng dùng mật khẩu mới.
   Nếu chưa thể thu hồi ngay, giảm quyền/truy cập cũ và hoàn tất sớm.
   Hai secret cũ vẫn còn trong các commit trước, kể cả khi HEAD đã sạch;
   xoay khóa/mật khẩu là cần thiết, không chỉ xóa file. Không sửa lịch sử
   Git/force-push khi chưa thống nhất phương án với thầy và người dùng repo.

## Kiểm tra sau mỗi lần publish

- Hai file server-local vẫn tồn tại, không bị thay thế bởi file mẫu.
- File config không truy cập được từ Internet; app pool chỉ có quyền cần thiết.
- Login, session, SQL và token bài giảng hoạt động.
- Không commit file private, bản sao lưu chứa bí mật hoặc thông tin học sinh.
- Nếu cần chuyển lại bản cũ, **không khôi phục/triển khai Web.config chứa khóa
  đã lộ**; chuẩn bị trước bản rollback đã tách cấu hình cùng bộ khóa mới.

## Giới hạn

Static checks xác nhận cấu trúc XML, gitignore, và quy tắc package. Kiểm thử
.NET Framework 4.8/IIS, Web Deploy/Plesk, truy cập SQL và ACL cần thực hiện trên
máy Windows/hosting; không coi các kiểm tra cục bộ là xác nhận production.
