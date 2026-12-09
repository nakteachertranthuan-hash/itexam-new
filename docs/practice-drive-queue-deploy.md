# Hàng đợi Google Drive (PracticeDriveJobs) — ghi chú triển khai

Tạo tệp bài làm (bài thi, bài thực hành tự do) và khóa tệp thực hành hết giờ giờ chạy qua bảng `dbo.PracticeDriveJobs`.
Yêu cầu của học sinh chỉ ghi một dòng việc trong giao dịch SQL rồi trả về ngay; worker `PracticeDriveQueueWorker`
(khởi động trong `Startup`) gọi Google Drive ngoài giao dịch, có lease 2 phút, thử lại có giãn cách,
và vẫn còn việc sau khi IIS tái chế app pool. Học sinh thấy "Đang chuẩn bị tệp…" đến khi tệp sẵn sàng;
thời gian làm bài thực hành tính từ lúc tệp sẵn sàng.

Chống tạo trùng: worker xin trước mã tệp (`files.generateIds`), lưu vào `ReservedFileId`, rồi tạo/sao chép tệp
với đúng mã đó. Lần chạy lại tìm thấy tệp cũ thì dùng lại (và cấp lại quyền) thay vì tạo tệp mới.
Giới hạn đồng thời `GoogleDrive:MaxConcurrentRequests` và thử lại 429 (PR #101) giữ nguyên vì mọi lệnh Drive vẫn
đi qua `DriveHttpClientFactory`/`DriveRetry`.

## Cần triển khai (thứ tự)

1. Áp migration `202612091546221_AddPracticeDriveQueue` lên cơ sở dữ liệu hosting (chỉ tạo bảng `PracticeDriveJobs`
   và 2 chỉ mục; không đổi bảng cũ). Script SQL: `Update-Database -Script -SourceMigration 202612090010000_EnforceUniqueActiveExamAttempt -TargetMigration 202612091546221_AddPracticeDriveQueue`.
2. Chép `bin/itexam-v2.dll` (và `itexam-v2.pdb` nếu có). Không có DLL thư viện mới.
3. Chép view mới `Views/Practice/WorkspacePreparing.cshtml` và view đã sửa `Views/Exam/TakeExam.cshtml` (giữ UTF-8 BOM).
4. `Web.config`/`AppSettings.config`: không đổi; không ghi đè.

Áp migration và chép DLL cùng lúc: DLL cũ gặp bảng mới sẽ báo "model backing 'ItExamDbContext' has changed".

## Kiểm tra sau triển khai

- Mở một bài thực hành Google Docs: trang hiện "Đang chuẩn bị tệp…" rồi tự mở tệp sau vài giây.
- `SELECT Kind, TargetId, Attempts, FailedAtUtc, LastError FROM dbo.PracticeDriveJobs` nên trống hoặc gần trống;
  dòng có `FailedAtUtc` là việc tạo tệp đã hết lượt thử (học sinh bấm mở lại để thử tiếp) hoặc việc khóa tệp đang
  thử lại mỗi 5 phút.
- Không chạy kiểm thử tải trên production.
