# Khóa Service Account gửi email (OTP)

Dịch vụ gửi email (`GoogleWorkspaceEmailService`) tìm khóa theo thứ tự:

1. Biến môi trường `ITEXAM_GOOGLE_EMAIL_SA_JSON` (nội dung JSON).
2. Biến môi trường `ITEXAM_GOOGLE_EMAIL_SA_KEY_PATH` (đường dẫn tệp).
3. AppSetting `GoogleEmail:ServiceAccountKeyPath`.
4. Nếu không cấu hình gì ở trên: `~/App_Data/keys_sa.json`.

`App_Data/SA.json` luôn bị từ chối: khóa cũ của tệp này đã nằm trong lịch sử git.

## Đặt khóa mới tại App_Data/keys_sa.json

- Chỉ dùng **khóa mới** (không dùng lại khóa đã lộ).
- Tệp này bị `.gitignore` bỏ qua và bị `itexam-v2.wpp.targets` loại khỏi gói publish, kể cả khi tệp có trên máy build. Vì vậy phải **tải tệp lên máy chủ thủ công** (File Manager của hosting hoặc FTP) vào `App_Data/keys_sa.json`.
- Trước khi dùng khóa thật, thử bằng một tệp giả (không chứa khóa) để xác nhận vị trí và quyền.

## Giới hạn cần biết

- `App_Data`, tên tệp hay `.gitignore` **không** ngăn được một tiến trình khác chạy cùng tài khoản Windows đọc tệp. Nếu hosting dùng chung một application pool (cùng danh tính) cho nhiều khách hàng, website khác trên máy chủ có thể đọc được khóa. IIS chỉ chặn tải `App_Data` qua HTTP.
- Chỉ bật OTP thật trên hosting khi đã xác nhận: website chạy trong application pool riêng với danh tính riêng, và chỉ danh tính đó (cùng quản trị viên được phép) đọc được tệp khóa. Nếu chưa xác nhận được, giữ OTP tắt trên hosting đó.
- Xóa tệp ở đích khi publish: Web Deploy với "Remove additional files at destination" được cấu hình để bỏ qua `App_Data/keys_sa.json`. Các cách publish khác (FTP, File System) có tùy chọn "xóa toàn bộ tệp trước khi publish" **vẫn xóa** tệp đã tải lên thủ công; không bật tùy chọn đó, hoặc tải lại khóa sau khi publish.
- Bản sao lưu của hosting có thể chứa tệp khóa; ai truy cập được bản sao lưu đều đọc được khóa.
