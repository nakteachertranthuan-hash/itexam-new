# Giao diện không gian làm việc

## Chọn phong cách khi triển khai

Sao chép `App_Data/config.xml` cùng bản phát hành (không chép/đụng các tệp khóa khác trong `App_Data`).

```xml
<?xml version="1.0" encoding="utf-8"?>
<cau_hinh>
  <phong_cach>midnight</phong_cach>
</cau_hinh>
```

| Giá trị | Giao diện |
| --- | --- |
| `midnight` | Bản đã duyệt: Midnight Slate / Electric Blue / Lime, switch Sáng/Tối, điều hướng ngang trên desktop, thẻ lớp theo khối. |
| `classic` | Giao diện trước đây: menu bên trái, bộ chọn lớp hiện có. |

Đổi giá trị rồi tải lại trang, không cần khởi động lại ứng dụng. Tệp thiếu, XML lỗi, giá trị lạ hoặc DTD/entity đều trở về `classic`; không làm hỏng trang. Không có URL hay API công khai để đổi cấu hình. `App_Data` được IIS bảo vệ như trước.

Switch Sáng/Tối chỉ đổi chế độ của phong cách đang chọn, không sửa cấu hình máy chủ. Ưu tiên lựa chọn đã lưu trên trình duyệt (`itexam.workspace.theme`), sau đó tùy chọn của hệ điều hành. Khi localStorage bị chặn, switch vẫn dùng được trong trang hiện tại.

## Tách màu và bố cục

- `Content/themes/classic.css`: giữ các biến màu gốc của giao diện cũ.
- `Content/themes/midnight.css`: toàn bộ màu và alias cho bản mới; Light ở `:root[data-workspace-style="midnight"]`, Dark ghi đè cùng biến dưới `[data-theme="dark"]`.
- `Content/workspace-midnight.css`: cấu trúc, responsive và các thành phần dùng `var(...)`, không chứa mã màu trực tiếp.
- `Content/learning-ui.css`: cấu trúc/kiểu cũ còn được giữ nguyên cho chế độ `classic`.

Thêm một bảng màu mới trong cùng hệ bố cục: tạo `Content/themes/<ten>.css` từ tệp palette hiện tại (đổi selector `data-workspace-style`, giữ tên biến/alias), thêm giá trị vào allow-list của `Helpers/WorkspaceStyle.cs`, khai báo tệp trong csproj, rồi chọn `<phong_cach><ten></phong_cach>`. Không cần sửa CSS từng thành phần. Tên cấu hình chỉ được trả về từ allow-list, không được dùng làm đường dẫn tùy ý.

Homepage, đăng nhập, trang làm bài trực tiếp và trình xem tài liệu không dùng bảng màu mới. Màu chữ logo ITExam không thay đổi.

## Dữ liệu và phân quyền

Thẻ lớp được dựng từ chính các option đã được server giới hạn theo quyền, năm học và môn dạy. Tab thực hành dùng `PracticeSubjectIds`; tab tài khoản dùng `StudentAccountClasses`. Không lấy hợp của các lớp để hiển thị sai quyền giữa các tab. Thẻ chỉ thay cách chọn lớp; luồng lọc đề/bài thực hành và tải danh sách học sinh vẫn dùng handler hiện có. Khi chuyển tab, giữ lớp nếu lớp đó hợp lệ ở tab mới; nếu không thì chọn lớp hợp lệ đầu tiên. Không tự chọn đề/bài thực hành.

Tiến độ lấy từ danh sách đầy đủ đã tải, không lấy từ bảng sau khi lọc: kiểm tra tính `Completed`; thực hành tính `Submitted`, `Reviewed`, `Graded`. Không hiển thị số liệu minh họa hoặc lặp sĩ số trong tiêu đề lớp. Không thay đổi tải ZIP.

## Tệp phát hành

Không thêm dependency chạy mới, DLL phụ hay migration. Ngoài `bin/itexam-v2.dll`, chép các view đã thay đổi, `App_Data/config.xml`, ba CSS mới, `learning-ui.css`, `Scripts/workspace-theme.js`, `Scripts/teacher-class-rail.js`, `Scripts/workspace-navigation.js`. Nếu phát hành thủ công, chép cả palette `Content/themes/classic.css` vì bundle chung dùng tệp này. Không ghi đè Web.config hoặc các khóa dịch vụ.

## Kiểm tra không cần DB

```sh
node itexam-v2.Tests/WorkspaceThemeTests.js
node itexam-v2.Tests/TeacherClassRailTests.js
node itexam-v2.Tests/TeacherDashboardNavigationTests.js
```

Hai bài đầu dùng jsdom từ `itexam-v2.Tests/package.json` (`npm install` trong thư mục test). `WorkspaceStyleTests` nằm trong NUnit suite. Build/test theo README của test project. Chạy giao diện thật cần IIS/Windows và DB thử nghiệm riêng, không dùng DB hosting.
