# Khóa Service Account gửi email (OTP)

Dịch vụ gửi email (`GoogleWorkspaceEmailService`) tìm khóa theo thứ tự:

1. Biến môi trường `ITEXAM_GOOGLE_EMAIL_SA_JSON` (nội dung JSON).
2. Biến môi trường `ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH` (đường dẫn tệp).
3. AppSetting `GoogleEmail:ServiceAccountKeyPath`.
4. Nếu không cấu hình gì ở trên: `~/App_Data/keys_sa.json`.

`App_Data/SA.json` luôn bị từ chối: tệp này được commit ở `0520ba4` và xóa khỏi repo ở `0adfc49`, nhưng khóa cũ vẫn nằm trong lịch sử git, nên khóa đó phải luôn ở trạng thái thu hồi.

## Đặt khóa mới tại App_Data/keys_sa.json

- Chỉ dùng **khóa mới** (không dùng lại khóa đã lộ).
- `.gitignore` chỉ chặn việc **vô tình thêm mới** tệp này vào git; nó không gỡ được tệp đã được track hay xóa khỏi lịch sử. `itexam-v2.wpp.targets` loại tệp khỏi gói publish, kể cả khi tệp có trên máy build. Vì vậy phải **tải tệp lên máy chủ thủ công** (File Manager của hosting hoặc FTP) vào `App_Data/keys_sa.json`.
- Trước khi dùng khóa thật, thử bằng một tệp giả (không chứa khóa) để xác nhận vị trí và quyền.

## Giới hạn cần biết

- `App_Data`, tên tệp hay `.gitignore` **không** ngăn được một tiến trình khác chạy cùng tài khoản Windows đọc tệp. Nếu hosting dùng chung một application pool (cùng danh tính) cho nhiều khách hàng, website khác trên máy chủ có thể đọc được khóa. IIS chỉ chặn tải `App_Data` qua HTTP.
- Chỉ bật OTP thật trên hosting khi đã xác nhận: website chạy trong application pool riêng với danh tính riêng, và chỉ danh tính đó (cùng quản trị viên được phép) đọc được tệp khóa. Nếu chưa xác nhận được, giữ OTP tắt trên hosting đó.
- Xóa tệp ở đích khi publish: `itexam-v2.wpp.targets` có quy tắc `MsDeploySkipRules` để Web Deploy với "Remove additional files at destination" bỏ qua `App_Data/keys_sa.json`. Quy tắc này **chưa được kiểm chứng bằng một lần Web Deploy thật**; sau lần publish đầu tiên, hãy kiểm tra tệp vẫn còn. Các cách publish khác (FTP, File System) có tùy chọn "xóa toàn bộ tệp trước khi publish" **vẫn xóa** tệp đã tải lên thủ công; không bật tùy chọn đó, hoặc tải lại khóa sau khi publish.
- Bản sao lưu của hosting có thể chứa tệp khóa; ai truy cập được bản sao lưu đều đọc được khóa.

## Khóa Google Drive (bài thực hành) là điều kiện riêng

Khóa email ở trên **không** dùng cho Google Drive. Trên một hosting mới, OTP có thể chạy được nhưng học sinh vẫn **không tạo được tài liệu bài thực hành** nếu chưa có khóa Drive.

- Drive (`GoogleDriveStorageProvider`) chỉ đọc khóa từ AppSetting `GoogleDrive:ServiceAccountKeyPath` (hiện là `/App_Data/SA.json`, đường dẫn ảo được map vào thư mục website). Không có biến môi trường hay vị trí dự phòng.
- Cả `App_Data/SA.json` và `App_Data/keys_sa.json` đều bị loại khỏi gói publish, nên quản trị viên phải **tự đặt khóa Drive** tại đúng vị trí đã cấu hình trên máy chủ.
- Khóa Drive phải là khóa hợp lệ **chưa bị lộ**: không khôi phục khóa cũ từ lịch sử git, và không dùng khóa của tài khoản gửi email để thay thế.
- Quy tắc bỏ qua của Web Deploy ở trên chỉ áp dụng cho `keys_sa.json`, **không** bảo vệ tệp khóa Drive. Khi publish, không bật "Remove additional files at destination" hay "xóa toàn bộ tệp trước khi publish"; nếu đã bật, phải đặt lại khóa Drive sau khi publish.
- Các giới hạn về danh tính dùng chung, quyền đọc tệp và bản sao lưu ở trên cũng áp dụng cho khóa Drive.
