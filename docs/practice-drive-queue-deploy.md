# Hàng đợi Google Drive (PracticeDriveJobs) — ghi chú triển khai

Tạo tệp bài làm (bài thi, bài thực hành tự do) và khóa tệp thực hành hết giờ giờ chạy qua bảng `dbo.PracticeDriveJobs`.
Yêu cầu của học sinh chỉ ghi một dòng việc trong giao dịch SQL rồi trả về ngay; worker `PracticeDriveQueueWorker`
(khởi động trong `Startup`) gọi Google Drive ngoài giao dịch, có lease 2 phút, thử lại có giãn cách,
và vẫn còn việc sau khi IIS tái chế app pool. Học sinh thấy "Đang chuẩn bị tệp…" đến khi tệp sẵn sàng;
thời gian làm bài thực hành tính từ lúc tệp sẵn sàng.

Chống tạo trùng: trước khi gọi Drive, worker lưu một mã yêu cầu ngẫu nhiên vào `DriveRequestKey`, rồi tạo/sao chép tệp
có gắn `appProperties.itexamRequest` bằng mã đó. Lần chạy lại tìm tệp theo mã (`files.list`) và dùng lại (cấp lại quyền)
thay vì tạo tệp mới. Không dùng `files.generateIds` vì Google Docs/Sheets/Slides không nhận mã tệp xin trước.

Hết giờ bài thực hành: bài chỉ được ghi là đã nộp sau khi Drive đã khóa tệp; trong lúc chờ khóa, bài vẫn ở trạng thái đang làm.
Giới hạn đồng thời `GoogleDrive:MaxConcurrentRequests` và thử lại 429 (PR #101) giữ nguyên vì mọi lệnh Drive vẫn
đi qua `DriveHttpClientFactory`/`DriveRetry`.

## Cần triển khai (thứ tự)

1. Áp migration `202612091556146_AddPracticeDriveQueue` lên cơ sở dữ liệu hosting (chỉ tạo bảng `PracticeDriveJobs`
   và 2 chỉ mục; không đổi bảng cũ). Script SQL: `Update-Database -Script -SourceMigration 202612090010000_EnforceUniqueActiveExamAttempt -TargetMigration 202612091556146_AddPracticeDriveQueue`.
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


## Mở lại quyền chỉnh sửa (PERF-03)

- Thêm hai loại job số nguyên: `ReopenExamFile = 5`, `ReopenPracticeFile = 6`. Không thêm cột SQL.
- API mở bài ghi job, commit, trả trạng thái chuẩn bị; worker thực hiện cấp lại quyền Drive ngoài transaction và kiểm tra trạng thái trước/sau khi gọi. Job mở thành công được giữ đến khi trình duyệt nhận lại kết quả; poll không xếp thêm job trong lúc job đang chờ.
- Worker thu/chốt bài thi và worker khóa bài thực hành chờ job mở đang xử lý xong. Nếu đã nộp/hết giờ trong khi cấp quyền, không trả URL cho phiên chỉnh sửa mới; xếp lại job khóa. Link Drive đã biết có thể vẫn đọc được sau khi nộp theo quyết định SEC-04, nhưng không được giữ quyền writer. Thao tác đóng/chấm bài thực hành đang mở quyền yêu cầu thử lại để tránh grant/lock xung đột.
- Không trộn worker mới/cũ khi deploy: worker cũ không biết loại job 5/6 và có thể xóa chúng. Deploy ngoài giờ thi, dừng app pool/worker cũ rồi cập nhật app và metadata migration nếu cần.

## Quyết định SEC-04 — giữ chia sẻ theo link (26/12/2026)

- Khi phiên làm bài hợp lệ: `anyone` writer, `AllowFileDiscovery=false`; khi tạm đóng/hết giờ: gỡ quyền writer theo link và quyền chỉnh sửa học sinh tương ứng. Sau khi nộp và khóa thành công: `anyone` reader không discoverable, nội dung read-only/owner-restricted; không còn quyền sửa/bình luận ngoài chủ sở hữu. Không bắt buộc chuyển thành chế độ chỉ tài khoản Google có tên. Người nhận link có thể chuyển tiếp và xem bài đã nộp; không giới hạn theo danh tính/trường/lớp. `AllowStudentViewResult` chỉ kiểm soát việc công bố dữ liệu kết quả/link trong ITExam, không thu hồi quyền Drive qua link người đọc đã biết. Lịch sử sửa đổi là chứng cứ kiểm tra sau hạn, không phải cơ chế kiểm soát truy cập hay xác minh danh tính người chỉnh sửa.
- SEC-04A còn mở: đọc lại ACL **hiệu lực** (kể cả quyền kế thừa) và content restriction sau tạm đóng/hết hạn/nộp bài; nếu quyền writer ngoài chủ vẫn còn hoặc trạng thái Google không xác định, không báo khóa thành công; retry/reconcile. `ListDirectPracticePermissionsAsync` hiện lọc quyền chỉ kế thừa; đường publish có thể ghi log lỗi chia sẻ reader nhưng vẫn giữ chứng cứ capture/verify. Cần trạng thái publish riêng có thể retry/kiểm tra, không đánh đồng lỗi publish với mất dữ liệu capture, không mở lại writer để sửa lỗi reader. Không thay đổi code theo quyết định tài liệu này.
- Trường hợp DrawIO bị chính sách domain cấm chia sẻ reader dùng preview trong ITExam; không cấp writer để vượt chính sách.

### WORKER-01 — kiểm chứng IIS/Plesk (không phải thay cấu hình production)

MachineKey cố định và SQL Session State duy trì phiên/cookie qua recycle; SQL queue và lease duy trì **công việc**, không giữ tiến trình worker đang chạy. Hai worker trong app chỉ khởi động từ Startup khi `QA:IsolationMode` tắt; timer 5 giây, lease SQL 120 giây, heartbeat 30 giây, retry. Trên shared hosting có idle timeout (QA đã quan sát 5 phút), nếu IIS ngủ thì không có tiến trình đảm bảo khóa Drive đúng thời điểm hết hạn; hệ thống chỉ tiếp tục xử lý job khi app thức dậy. Không suy ra link writer đã mất quyền chỉ vì SQL báo hết giờ; xác minh ACL sau khi khóa. MachineKey không giải quyết uptime của worker. Không thay cấu hình pool dùng chung, MachineKey hoặc session của production trong đợt này. Chỉ cân nhắc keepalive được nhà cung cấp cho phép, pool riêng có AlwaysRunning/Preload/idle phù hợp, hoặc worker độc lập sau kiểm thử/cho phép riêng.

Checklist staging:

1. Mở lại bài thường và bài thi, quan sát pending -> ready; thử hai tab và SQL transaction không giữ khóa khi Drive chậm.
2. Đặt breakpoint/delay trong hàm grant, đồng thời nộp bài thi hoặc để hết hạn bài thường; không có quyền chỉnh sửa mới sau khi hết giờ, job khóa phải chạy sau. Đọc lại ACL hiệu lực và content restriction trên Drive thật; khi nộp có thể còn link reader, không còn writer ngoài chủ.
3. Recycle IIS khi Worker đang grant, trước/sau khi hoàn thành SQL; kiểm tra job được nhận lại sau lease, không file trùng, không phát lại quyền sửa nếu đã đóng (link reader đã biết vẫn có thể đọc).
4. Kiểm tra phiên đăng nhập, antiforgery token, autosave trong lần recycle.
5. Kiểm tra worker đang chờ retry hoặc queue chưa rỗng khi app ngừng; xác minh job xử lý tiếp sau khi app khởi động.

**Phạm vi còn lại:** các luồng upload PNG draw.io, đóng/chấm bài thường vẫn có lệnh Drive trong giao dịch; chưa refactor ở đây vì cần thay đổi riêng về outbox và xử lý nhất quán. Trường hợp worker mất lease giữa lệnh Drive, hoặc Google đã thay quyền nhưng client mất phản hồi, vẫn cần kiểm thử và biện pháp fencing/phục hồi (WORKER-02); SQL lease một mình không thể hủy lệnh Drive đang chạy. Windows CI [run #4](https://github.com/nakteachertranthuan-hash/itexam-new/actions/runs/51797784395) trên commit `092ad09` đã kiểm thử SQL LocalDB và Drive giả lập. PR #163 ghi nhận migration QA SQL Server 2016 và kiểm thử lifecycle Google Docs thật trên local Workspace QA (cả practice/mixed exam, khôi phục một lần tiến trình local) PASS; không suy ra full hosting IIS/Plesk recycle, kiểm thử lỗi/429 hoặc ACL kế thừa, cũng không suy ra tải đã đạt. Công cụ tải trong `loadtest/` hỗ trợ poll trạng thái pending/reopen và đối chiếu ACK đề thi; không thay thế kiểm tra quyền Drive thật.
