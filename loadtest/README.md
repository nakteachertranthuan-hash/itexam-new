# Đo tải ITExam trên staging

Không chạy với IIS, SQL, tài khoản hoặc tệp Drive thật của nhà trường. Bộ này **chỉ đo**, không thay đổi quy tắc làm bài. Không chép thư mục `loadtest/` lên IIS.

## 1. Chuẩn bị

1. Dùng IIS Windows, .NET Framework 4.8, một worker, và SQL Server staging riêng với schema tạo từ migration của cùng phiên bản ứng dụng. Không sao chép dữ liệu thật. Dùng một DNS staging, chứng chỉ HTTPS hợp lệ và app đặt tại gốc site. Cấu hình lại chuỗi kết nối trước khi chạy migration **hoặc khởi động IIS**; dùng tài khoản SQL chỉ có quyền trên staging. Cấm kết nối từ staging tới SQL hosting. Không cấu hình DNS, proxy hay tunnel trỏ vào hosting; allowlist không thay thế cô lập mạng.
2. Thêm `<add key="LoadMetrics:Enabled" value="true" />` vào **`AppSettings.config`** (được `Web.config` nạp bằng `configSource`), recycle app pool. Bỏ khóa hoặc đặt `false` để tắt. Chỉ cấp ứng dụng quyền ghi `App_Data` trên staging. Giữ thư mục này bị IIS chặn qua HTTP, không cấp người dùng ứng dụng quyền đọc log: chỉ quản trị hệ thống có quyền filesystem được thu log. Không có endpoint công khai hay dashboard.
3. Chạy SQL mô phỏng trước (đề thường và dữ liệu giả); chạy Drive thật sau với một **dự án Cloud, service account và Workspace owner QA riêng**, đặt `GoogleDrive:PrivatePracticeOwner` và đường dẫn khóa QA đúng, không dùng owner production. Tạo một Google Docs mẫu riêng của QA nếu muốn đo Copy; bỏ mẫu chỉ đo tạo tệp trắng. Đo với thư mục Drive vừa tạo và với thư mục đã có ở lượt riêng. Để cô lập SQL khi chạy đúng đường thực hành, staging cần Drive giả do môi trường kiểm thử cung cấp; kit không đổi endpoint Google hay cung cấp nhà cung cấp giả.
4. Chạy seed **ngay trên máy SQL staging**, TCP loopback, Python 3 + `pyodbc` + Microsoft ODBC Driver 18, quyền Windows tích hợp. Chọn tên DB dạng `ITExam_LoadTest_*` và dùng chính DB này trong IIS staging. Sau khi xác minh SQL instance và DB trong SSMS, thêm dấu riêng **tại database staging duy nhất**:

   ```sql
   USE [ITExam_LoadTest_QA];
   EXEC sys.sp_addextendedproperty @name=N'ITExam.LoadTest', @value=N'isolated-staging';
   ```

   Truyền mật khẩu dành riêng cho tài khoản giả bằng biến môi trường `LOADTEST_PASSWORD` (ít nhất 12 ký tự, không commit/in ra). Tool từ chối mọi host ngoài `127.0.0.1`, DB hosting `nhtuymh5_itexam_new`, IP hosting `103.28.36.192` và DB không có dấu staging. Không chạy qua SQL tunnel; không dùng chung instance thật.

   ```powershell
   python loadtest/seed.py --database ITExam_LoadTest_QA --run exam30 --students 30
   # Có thể thêm --port 1433 --template <ID-mau-Docs-QA>
   ```

   Tool ghi một trường, lớp, tác giả không có mật khẩu, N học sinh, đề thường 30 câu, đề có 1 câu Google và 1 chủ đề thực hành riêng. Chỉ in prefix và ID fixture sau commit. Dùng nhãn mới cho mỗi lần chạy (không reset hoặc ghi đè bài cũ). Giữ kết quả để đối chiếu; dọn bằng cách hủy DB staging dùng riêng và xóa tệp QA sau khi thu số liệu.

## 2. Chạy 30 → 100 → 150 học sinh

Sau khi seed và cấu hình mật khẩu giả cho máy chạy k6, dùng kết quả của seed:

```powershell
$env:STAGING_HOSTS = "itexam.staging.example"
$env:TARGET_URL = "https://itexam.staging.example"
$env:QA_PREFIX = "lt_exam30"
$env:STUDENTS = "30"
$env:EXAM_ID = "<examId>"
$env:MODE = "exam"
$env:LOGIN_WINDOW_SECONDS = "60"
$env:SAVE_EVERY_SECONDS = "5"
$env:WORK_SECONDS = "120"
k6 run --log-format=raw --console-output exam30-evidence.log --summary-export exam30-summary.json loadtest/exam.js
```

- Lặp với 100 rồi 150, seed và prefix riêng, giữ các biến khác không đổi; đo thêm đợt 1 giây/lần lưu nếu cần. Nếu có VU không login kịp, tăng cửa sổ đăng nhập rồi chạy lại với fixture mới. Mỗi VU có tài khoản/cookie/token riêng; các VU đăng nhập trước mốc vào thi, cùng vào đề ở mốc chung, tự lưu với nhịp đã chọn, heartbeat lúc mở và mỗi phút, rồi cùng nộp ở mốc chung. Script không tự retry lỗi HTTP/nghiệp vụ để không che lỗi. Dùng tên log/summary **mới** cho mỗi fixture và giữ exit code k6; không ghi đè hoặc nối dữ liệu lượt cũ. Kịch bản dùng ID và phiên staging, từ chối production dù có tên trong allowlist và không đi theo redirect.
- `MODE=exam-drive` với `EXAM_ID=<driveExamId>`: mở một câu Google ngay sau khi vào lượt; khi API trả `Preparing=true` thì POST lại mỗi 3 giây, tối đa 101 lần và trước mốc nộp chung (dành tối đa 5 giây cho ít nhất một ACK autosave; `WORK_SECONDS` phải dài hơn phần thời gian dành riêng này). `MODE=practice` với `TOPIC_ID` từ seed: GET workspace; nếu trang đang chuẩn bị, lấy ID số từ HTML, hỏi `FileStatus` sau 2 giây rồi mỗi 3 giây; chỉ tải lại Workspace khi status báo sẵn sàng. Tải lại có thể phát sinh một giai đoạn mở lại quyền; mọi lần hỏi dùng chung giới hạn `WORK_SECONDS` và tối đa 200 status checks. Dừng ngay khi lỗi HTTP/nghiệp vụ, không retry lỗi. Không mở URL bên ngoài. Metric `drive_workspace_ready_ms` đo từ lúc xin mở đến khi nhận URL/iframe; chưa đo thời gian editor Google thực sự dựng xong.
- Sau baseline, dùng Playwright/thao tác thủ công trên staging cho trường hợp nộp hết giờ, chập mạng/retry, 2 tab cùng tài khoản, giáo viên xem dashboard, IIS recycle và nộp trong lúc chờ mở file. Nếu có giả lập Drive, tiêm 403 quota/429, timeout sau copy, và kiểm cùng số bản đáp án/tệp trong DB và Drive QA. Các ca này không tự động chạy trong k6.

## 3. Thu số liệu và đọc kết quả

- Lưu summary k6 theo đợt + các log `App_Data/itexam-load-metrics.jsonl*` đã xoay. Mỗi request có thời điểm UTC, tên controller/action do MVC chọn (không URL/query, route không nhận diện là `unmatched`), HTTP status, tổng ms, thời gian trong `CustomAuth`, số và tổng thời gian command EF6, thời gian transaction dài nhất trong các luồng đo (vào thi, tự lưu, nộp, ping, mở thực hành). Thời gian command không gồm đọc hết data reader/materialization; nhiều SQL statement có thể chung một command. Không đồng nhất HTTP 200 với thành công nghiệp vụ: k6 kiểm `IsSuccess`, biên nhận và heartbeat.
- `driveCount`/`driveMs` đếm và đo các lần gửi HTTP của SDK Drive trong request, gồm retry nhưng không gồm thời gian backoff hoặc đọc hết nội dung sau header. `driveStatuses` gồm HTTP 403, 429 và nhóm lỗi truyền tải; `driveErrorReasons` chỉ giữ mã trong danh sách cho phép từ nhánh retry hoặc ngoại lệ tạo/mở workspace; không coi đây là phân loại mọi HTTP 403. Worker nền không gắn vào request; theo dõi hàng chờ, thời gian lock và file mồ côi riêng. Recording dùng hàng đợi có giới hạn và tối đa một file hiện tại + ba file cũ (xoay quanh 8 MiB/file); có thể mất bản ghi lúc recycle, quá tải hàng đợi hoặc lỗi ghi. Tách khoảng thời gian từng đợt; đối chiếu số bản ghi với số request k6.
- Tính p50/p95/p99 theo `route` từ `totalMs`, `authMs`, `dbMs`, `transactionMaxMs`, `driveMs`, cùng phân phối `dbCount` và tổng `driveStatuses["403"]`, `driveStatuses["429"]`. Dùng Query Store và Extended Events trên SQL staging lọc theo database (RPC/batch completed, duration/CPU/logical reads, deadlocks/lock waits; đối chiếu cùng giờ UTC). Không thu tham số/token/đáp án từ traffic thật; chỉ giữ số liệu staging cần cho phân tích. Theo dõi thread pool IIS, số kết nối SQL và thời gian chờ pool, queue tuổi cao nhất, số bản sao mỗi bài và quyền sửa thực tế sau khi nộp/hết giờ.
- **Ngưỡng ban đầu:** p95 tự lưu < 1 giây; p95 nộp đề thường < 3 giây (script áp ngưỡng này); không mất đáp án đã ACK, không sinh lượt/tệp dư sau đối soát, không còn quyền sửa sau khi xác nhận đã khóa. Soát DB/Drive QA và mở link để kiểm ba điều kiện cuối; một lần HTTP 200 không đủ. Ghi p95/p99 từ lúc bấm mở đến lúc editor sẵn sàng, và khoảng thời gian tới lúc quyền thật sự hết, rồi thống nhất ngưỡng vận hành với giáo viên.

## 4. Đối chiếu ACK với SQL sau mỗi lượt exam/exam-drive

Chạy sau khi k6 kết thúc trên **máy SQL staging**, bằng tài khoản Windows chỉ cần quyền đọc database fixture (không cấp quyền ghi cho bước này). Công cụ dùng cùng guard loopback + tên DB + dấu staging như seed. Chỉ truy vấn học sinh giả của đúng trường/prefix/đề được seed; không dùng log hoặc dữ liệu học sinh thật. Mỗi ACK và biên nhận được log với ID fixture, revision và lựa chọn A/B giả; không ghi mật khẩu, token, email hoặc URL Drive. Giữ file evidence và summary riêng, không commit.

```powershell
python loadtest/reconcile.py --database ITExam_LoadTest_QA --prefix lt_exam30 --exam-id <examId> --students 30 --mode exam --evidence exam30-evidence.log
```

Với `exam-drive`, đặt `--mode exam-drive`, dùng ID đề Drive và file evidence tương ứng. Tool FAIL nếu không đủ biên nhận/ACK cho mọi học sinh giả, revision ACK bị thiếu/trùng, DB sinh lượt dư, lượt chưa nộp, nội dung/revision cuối cùng không khớp ACK, hoặc tập ID câu hỏi không đúng fixture. Hàng chưa ACK phải có revision 0 và không có payload. Chỉ xem một đợt PASS khi **cả exit code k6 và đối chiếu SQL đều thành công**. Kiểm tra quyền chỉnh sửa thật, file trùng/mồ côi và queue Drive riêng theo runbook; công cụ này không truy cập Google Drive.

Kiểm thử ngoại tuyến (không cần network/SQL/k6): `node loadtest/test_staging.mjs`, `node loadtest/test_drive_poll.mjs`, `python -B loadtest/test_reconcile.py`. Các bài này kiểm guard, trạng thái pending/reload/timeout và đối chiếu bằng fixture giả, không thay thế tải HTTP thật.
