# Khóa Service Account (email OTP và Google Drive)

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

## Google Drive dùng chung tệp keys_sa.json

- `AppSettings.config` đặt `GoogleDrive:ServiceAccountKeyPath` = `~/App_Data/keys_sa.json`, cùng tệp mà email dùng khi không cấu hình gì khác. Chỉ cần **một tệp khóa mới** đặt thủ công trên máy chủ.
- Service account của khóa đó phải **đã có** quyền truy cập thư mục/Shared Drive của bài thực hành và ủy quyền toàn miền `gmail.send` cho địa chỉ người gửi. Mỗi dịch vụ vẫn giữ scope, người được ủy quyền và quy tắc truy cập riêng như trước.
- Dùng chung một khóa nghĩa là nếu khóa bị lộ thì cả Drive lẫn email cùng bị ảnh hưởng. Với trường học chạy thật, dùng hai service account riêng (mỗi cái chỉ có đúng quyền cần) an toàn hơn; hai tệp khóa của **cùng** một service account không tách được quyền.
- Vẫn ghi đè được như trước: `GoogleDrive:ServiceAccountKeyPath` cho Drive; biến môi trường hoặc AppSetting `GoogleEmail:ServiceAccountKeyPath` cho email.
- Không có vị trí dự phòng nào trỏ về `App_Data/SA.json`; không khôi phục khóa cũ từ lịch sử git.
- Các giới hạn ở trên (danh tính dùng chung, quyền đọc tệp, xóa tệp ở đích khi publish, bản sao lưu) áp dụng cho tệp dùng chung này.

## Chuyển từ hosting đang dùng App_Data/SA.json

1. Trước khi publish bản này, tải khóa mới lên `App_Data/keys_sa.json` trên hosting. Nếu chưa có tệp, cả Drive lẫn OTP sẽ lỗi.
2. Sau khi publish, `AppSettings.config` trỏ Drive tới `keys_sa.json`; tệp `App_Data/SA.json` trên hosting không còn được dùng (trừ khi đã ghi đè lại đường dẫn).
3. Khởi động lại application pool, rồi kiểm tra tạo tài liệu bài thực hành và gửi OTP.
4. Khi đã chạy ổn, xóa `App_Data/SA.json` khỏi hosting. Nếu tệp đó chứa khóa cũ đã lộ, thu hồi khóa đó trong Google Cloud.

## Kiểm tra khi không gửi được OTP chuyển thiết bị

- Kiểm tra `GoogleSenderEmail` trong `AppSettings.config` là địa chỉ hộp thư Workspace được ủy quyền gửi.
- Thu thập log `System.Diagnostics.Trace` mức Error từ application pool (cần trace listener trên hosting), rồi nhấn nút gửi OTP trên trang chuyển thiết bị. Tìm dòng `Device transfer OTP failed` với giai đoạn `Render`, `CredentialKeyLoad`, `TokenDelegation` hoặc `GmailApi`. Log chỉ có địa chỉ nhận đã che, lý do kỹ thuật đã lọc và loại ngoại lệ.
- Với lỗi `CredentialKeyLoad`, kiểm tra đường dẫn và quyền đọc khóa của application pool. Thông tin xác thực chỉ được lưu trong tiến trình khi tải thành công; lỗi tải khóa được thử lại ở yêu cầu sau, nên sau khi sửa không cần khởi động lại pool.

## Mã bí mật khi không gửi được OTP (chỉ quản trị viên và giáo viên)

Khi không gửi được email OTP trên trang chuyển thiết bị (hoặc tài khoản chưa liên kết email Google), tài khoản quản trị viên và giáo viên có thêm ô nhập mã bí mật. Học sinh không có lựa chọn này.

- Chỉ lưu **mã băm** trong `AppSettings.config` trên máy chủ, không bao giờ lưu mã gốc trong git:
  `<add key="LoginTransfer:SecretCodeHash" value="pbkdf2-sha256$<số vòng>$<salt base64>$<hash base64>" />`
- Thiếu hoặc sai định dạng (số vòng < 100000, salt < 16 byte, hash < 32 byte) thì ô nhập không hiện và mọi lần nhập đều bị từ chối.
- Nhập sai được tính chung giới hạn với OTP theo tài khoản; mỗi lần dùng mã đúng/sai đều ghi `System.Diagnostics.Trace` (mã người dùng, IP, không ghi mã).
- Tạo mã băm bằng PowerShell (thay mã bí mật khi được hỏi):

```powershell
$code = Read-Host "Mã bí mật"; $iter = 210000
$salt = New-Object byte[] 16; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($salt)
$kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($code, $salt, $iter, [Security.Cryptography.HashAlgorithmName]::SHA256)
"pbkdf2-sha256`$$iter`$$([Convert]::ToBase64String($salt))`$$([Convert]::ToBase64String($kdf.GetBytes(32)))"
```

- Đổi mã: tạo mã băm mới và thay giá trị trên máy chủ. Tắt tính năng: xóa khóa này.
