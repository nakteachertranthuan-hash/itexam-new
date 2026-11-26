using System.ComponentModel.DataAnnotations;

namespace itexam_v2.Common.Enums
{
    /// <summary>
    /// Phân quyền vai trò người dùng chính trong hệ thống.
    /// </summary>
    public enum UserRole : int
    {
        [Display(Name = "Quản trị viên (Admin)")]
        Admin = 1,

        [Display(Name = "Giáo viên")]
        Teacher = 2,

        [Display(Name = "Học sinh")]
        Student = 3,

        [Display(Name ="Ban giám hiệu")]
        Principal = 4,

        [Display(Name = "Khách (Chưa đăng nhập)")]
        Guest = 5,
    }

    /// <summary>
    /// Phân loại Khối lớp cấp Tiểu học, THCS, THPT (dùng để phân loại Bài học, Thực hành, Đề kiểm tra).
    /// </summary>
    public enum GradeLevel : int
    {

        [Display(Name = "Khối 1")]
        Grade1 = 1,

        [Display(Name = "Khối 2")]
        Grade2 = 2,

        [Display(Name = "Khối 3")]
        Grade3 = 3,

        [Display(Name = "Khối 4")]
        Grade4 = 4,

        [Display(Name = "Khối 5")]
        Grade5 = 5,

        [Display(Name = "Khối 6")]
        Grade6 = 6,

        [Display(Name = "Khối 7")]
        Grade7 = 7,

        [Display(Name = "Khối 8")]
        Grade8 = 8,

        [Display(Name = "Khối 9")]
        Grade9 = 9,

        [Display(Name = "Khối 10")]
        Grade10 = 10,

        [Display(Name = "Khối 11")]
        Grade11 = 11,

        [Display(Name = "Khối 12")]
        Grade12 = 12,
    }

    /// <summary>
    /// Phương thức xác thực tài khoản đăng nhập.
    /// </summary>
    public enum AuthProviderType : int
    {
        [Display(Name = "Tài khoản hệ thống (Local)")]
        Local = 1,

        [Display(Name = "Tài khoản Google (OAuth)")]
        Google = 2,

        [Display(Name = "Tài khoản Microsoft (OAuth)")]
        Microsoft = 3,

        [Display(Name = "Tài khoản Facebook (OAuth)")]
        Facebook = 4,

        [Display(Name = "Tài khoản Zalo (OAuth)")]
        Zalo = 5
    }

    /// <summary>
    /// Các loại câu hỏi hỗ trợ trong ngân hàng câu hỏi (Polymorphism).
    /// Dễ dàng bổ sung loại câu hỏi thứ 6, 7... mà không phá vỡ cấu trúc bảng.
    /// </summary>
    public enum QuestionType : int
    {
        [Display(Name = "Một lựa chọn đúng (4-6 đáp án)")]
        SingleChoice = 1,

        [Display(Name = "Nhiều lựa chọn đúng (4-6 đáp án, chọn từ 2 đáp án)")]
        MultipleChoice = 2,

        [Display(Name = "Đúng / Sai (Chùm 4 nhận định)")]
        TrueFalseCluster = 3,

        [Display(Name = "Điền từ vào chỗ trống (Kéo thả)")]
        FillInBlankDragDrop = 4,

        [Display(Name = "Ghép nối cặp giá trị")]
        Matching = 5,
        
        [Display(Name = "Tự luận (Nhập văn bản)")]
        Essay = 6,

        [Display(Name = "Bài thực hành (Google Docs, Sheets, Slides, draw.io)")]
        CloudPractice = 7,

        [Display(Name = "Sắp xếp thứ tự (3-8 bước)")]
        Ordering = 8
    }

    /// <summary>
    /// Mức độ nhận thức của câu hỏi (hỗ trợ lọc ngân hàng câu hỏi).
    /// </summary>
    public enum QuestionDifficulty : int
    {
        [Display(Name = "Nhận biết")]
        Easy = 1,

        [Display(Name = "Thông hiểu")]
        Medium = 2,

        [Display(Name = "Vận dụng")]
        Hard = 3,

        [Display(Name = "Vận dụng cao")]
        VeryHard = 4
    }

    /// <summary>
    /// Quy tắc tính điểm cho câu hỏi có nhiều ý thành phần (Nhiều lựa chọn, Đúng/Sai, Điền từ, Ghép nối).
    /// </summary>
    public enum QuestionScoringRule : int
    {
        [Display(Name = "Đúng toàn bộ mới có điểm")]
        AllOrNothing = 1,

        [Display(Name = "Chia đều điểm cho từng ý đúng")]
        PartialEqual = 2,

        [Display(Name = "Điểm lũy tiến (1 ý: 10%, 2 ý: 25%, 3 ý: 50%, 4 ý: 100%)")]
        PartialProgressive = 3
    }

    /// <summary>
    /// Loại ứng dụng thực hành đám mây (hỗ trợ mở rộng thêm ứng dụng mới qua IWorkspaceProvider).
    /// </summary>
    public enum WorkspaceAppType : int
    {
        [Display(Name = "Google Docs (Soạn thảo văn bản)")]
        GoogleDocs = 1,

        [Display(Name = "Google Sheets (Bảng tính)")]
        GoogleSheets = 2,

        [Display(Name = "Google Slides (Trình chiếu)")]
        GoogleSlides = 3,

        [Display(Name = "DrawIO (Sơ đồ Mindmap")]
        DrawIO = 4
    }

    /// <summary>
    /// Chế độ quyền truy cập hiện tại trên file thực hành Google Drive.
    /// </summary>
    public enum WorkspaceAccessMode : int
    {
        [Display(Name = "Chưa thiết lập quyền")]
        None = 0,

        [Display(Name = "Mở quyền sửa qua liên kết (Anyone with link can edit)")]
        AnyoneCanEdit = 1,

        [Display(Name = "Chỉ xem qua liên kết (Anyone with link can view)")]
        AnyoneViewOnly = 2,

        [Display(Name = "Phân quyền đích danh theo Email")]
        RestrictedEmail = 3
    }

    /// <summary>
    /// Trạng thái bài thực hành của học sinh.
    /// </summary>
    public enum PracticeStatus : int
    {
        [Display(Name = "Đang thực hành")]
        InProgress = 1,

        [Display(Name = "Đã đóng file / Hoàn thành")]
        Submitted = 2,

        [Display(Name = "Giáo viên đã xem")]
        Reviewed = 3,

        [Display(Name ="Giáo viên đã chấm")]
        Graded= 4
    }

    /// <summary>
    /// Trạng thái tiến độ học bài lý thuyết HTML của học sinh.
    /// </summary>
    public enum LearningStatus : int
    {
        [Display(Name = "Chưa học")]
        NotStarted = 0,

        [Display(Name = "Đang học")]
        Learning = 1,

        [Display(Name = "Đã hoàn thành")]
        Completed = 2
    }

    /// <summary>
    /// Trạng thái lượt làm bài kiểm tra của học sinh.
    /// </summary>
    public enum ExamAttemptStatus : int
    {
        [Display(Name = "Đang làm bài")]
        Doing = 1,

        [Display(Name = "Đã nộp bài")]
        Submitted = 2,

        [Display(Name = "Hết giờ (Hệ thống tự thu bài)")]
        TimeoutSubmitted = 3
    }

    /// <summary>
    /// Trạng thái xác thực lại phiên đăng nhập (Session) với Database trước khi lưu/thêm dữ liệu.
    /// </summary>
    public enum SessionVerifyStatus : int
    {
        [Display(Name = "Phiên hợp lệ")]
        Valid = 1,

        [Display(Name = "Phiên đăng nhập đã hết hạn")]
        SessionExpired = 2,

        [Display(Name = "Tài khoản đã bị khóa")]
        AccountLocked = 3,

        [Display(Name = "Tài khoản đã đăng nhập ở thiết bị khác hoặc đổi thông tin bảo mật")]
        SecurityStampMismatch = 4,

        [Display(Name = "Quyền hạn hoặc Khối/Lớp đã thay đổi")]
        RoleOrGradeChanged = 5,

        [Display(Name = "Chưa cập nhật thông tin Trường/Lớp")]
        ProfileIncomplete = 6
    }

    /// <summary>
    /// Định danh nhà cung cấp dịch vụ lưu trữ đám mây.
    /// </summary>
    public enum CloudProviderType : int
    {
        [Display(Name = "Google Drive")]
        GoogleDrive = 1,

        [Display(Name = "Microsoft OneDrive")]
        MicrosoftOneDrive = 2
    }

    /// <summary>
    /// Định dạng tài liệu gốc trên đám mây (Google Docs, Sheets, Slides, PDF hoặc Thư mục).
    /// </summary>
    public enum CloudNativeDocType : int
    {
        [Display(Name = "Tệp nhị phân hoặc Thư mục")]
        None = 0,

        [Display(Name = "Tài liệu văn bản (Google Docs)")]
        Document = 1,

        [Display(Name = "Bảng tính (Google Sheets)")]
        Spreadsheet = 2,

        [Display(Name = "Trình chiếu (Google Slides)")]
        Presentation = 3,

        [Display(Name = "Tài liệu PDF")]
        PDF = 4
    }

    /// <summary>
    /// Mức phân quyền truy cập tệp trên Google Drive.
    /// </summary>
    public enum DrivePermissionRole : int
    {
        [Display(Name = "Riêng tư (Thu hồi quyền chia sẻ)")]
        Private = 0,

        [Display(Name = "Ai có liên kết đều được Xem (View-Only)")]
        AnyoneReader = 1,

        [Display(Name = "Ai có liên kết đều được Sửa (Edit)")]
        AnyoneWriter = 2,

        [Display(Name = "Cấp quyền sửa theo Email cụ thể")]
        SpecificUser = 3
    }

    /// <summary>
    /// Trạng thái lịch sử học sinh thuộc một lớp trong năm học.
    /// </summary>
    public enum StudentClassHistoryStatus : int
    {
        [Display(Name = "Đang học")]
        Active = 1,

        [Display(Name = "Đã lên lớp")]
        Promoted = 2,

        [Display(Name = "Ở lại lớp")]
        Retained = 3,

        [Display(Name = "Đã tốt nghiệp")]
        Graduated = 4,

        [Display(Name = "Đã chuyển lớp")]
        Transferred = 5
    }

    /// <summary>
    /// Hành động xử lý từng học sinh trong quy trình kết thúc năm học / chuyển lớp.
    /// </summary>
    public enum ClassRolloverAction : int
    {
        [Display(Name = "Giữ nguyên")]
        Keep = 0,

        [Display(Name = "Lên lớp")]
        Promote = 1,

        [Display(Name = "Ở lại lớp")]
        Retain = 2,

        [Display(Name = "Tốt nghiệp (Khóa tài khoản)")]
        Graduate = 3,

        [Display(Name = "Chuyển lớp khác")]
        Transfer = 4
    }

    /// <summary>
    /// Phân loại lỗi câu hỏi do học sinh phản ánh.
    /// </summary>
    public enum QuestionIssueType : int
    {
        [Display(Name = "Đáp án chưa chính xác")]
        WrongAnswerKey = 1,

        [Display(Name = "Lỗi chính tả / Đề chưa rõ")]
        TypoOrUnclear = 2,

        [Display(Name = "Lỗi hình ảnh / Định dạng")]
        BrokenMediaOrFormat = 3,

        [Display(Name = "Lỗi khác")]
        Other = 4
    }

    /// <summary>
    /// Trạng thái xử lý phản ánh lỗi câu hỏi của giáo viên.
    /// </summary>
    public enum QuestionIssueStatus : int
    {
        [Display(Name = "Chờ xem xét")]
        Open = 1,

        [Display(Name = "Đang kiểm tra")]
        InReview = 2,

        [Display(Name = "Đã chỉnh sửa")]
        Resolved = 3,

        [Display(Name = "Không lỗi / Từ chối")]
        Dismissed = 4
    }
}