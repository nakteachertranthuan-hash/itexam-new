namespace itexam_v2.Migrations
{
    using itexam_v2.Common.Enums;
    using itexam_v2.Data;
    using itexam_v2.Helpers.Security;
    using itexam_v2.Models.Entities;
    using itexam_v2.Models.QuestionPayloads;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Data.Entity;
    using System.Data.Entity.Migrations;
    using System.Linq;

    internal sealed class Configuration : DbMigrationsConfiguration<itexam_v2.Data.ItExamDbContext>
    {
        public Configuration()
        {
            AutomaticMigrationsEnabled = false;
        }

        internal static bool ShouldSeedSampleData(IQueryable<AppUser> users) => !users.Any();

        protected override void Seed(ItExamDbContext context)
        {
            if (!ShouldSeedSampleData(context.Users))
                return;

            #region Mẫu kiểm thử
            // 1. KHỞI TẠO TRƯỜNG HỌC MẪU
            var school = new School
            {
                SchoolCode = "THCS_CVA",
                SchoolName = "Trường THCS Chu Văn An",
                Address = "Quận 1, TP. Hồ Chí Minh",
                IsActive = true,
                CreatedAt = DateTime.Now
            };
            context.Schools.AddOrUpdate(s => s.SchoolCode, school);
            context.SaveChanges();

            var savedSchool = context.Schools.First(s => s.SchoolCode == "THCS_CVA");

            // 2. KHỞI TẠO LỚP HỌC CHO 4 KHỐI (6, 7, 8, 9)
            var classes = new[]
            {
                new SchoolClass { SchoolId = savedSchool.Id, ClassName = "6A1", Grade = GradeLevel.Grade6, SchoolYear = "2026-2027", IsActive = true },
                new SchoolClass { SchoolId = savedSchool.Id, ClassName = "7A1", Grade = GradeLevel.Grade7, SchoolYear = "2026-2027", IsActive = true },
                new SchoolClass { SchoolId = savedSchool.Id, ClassName = "8A1", Grade = GradeLevel.Grade8, SchoolYear = "2026-2027", IsActive = true },
                new SchoolClass { SchoolId = savedSchool.Id, ClassName = "9A1", Grade = GradeLevel.Grade9, SchoolYear = "2026-2027", IsActive = true }
            };

            foreach (var cls in classes)
            {
                context.Classes.AddOrUpdate(c => new { c.SchoolId, c.ClassName }, cls);
            }
            context.SaveChanges();

            var class6A1 = context.Classes.First(c => c.SchoolId == savedSchool.Id && c.ClassName == "6A1");

            // 3. KHỞI TẠO 3 TÀI KHOẢN MẪU (ADMIN, GIÁO VIÊN, HỌC SINH KHỐI 6)
            // Lưu ý: Mật khẩu khởi tạo chỉ phục vụ môi trường phát triển (Local Dev), cần đổi ngay khi lên Production.
            string defaultPasswordHash = PasswordHasherHelper.HashPassword("ItExam@123");

            var adminUser = new AppUser
            {
                Username = "admin",
                PasswordHash = defaultPasswordHash,
                FullName = "Quản trị viên Hệ thống",
                Email = "admin@itexam.online",
                Role = UserRole.Admin,
                SchoolId = savedSchool.Id,
                ClassId = null,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true
            };

            var teacherUser = new AppUser
            {
                Username = "gv_tinhoc",
                PasswordHash = defaultPasswordHash,
                FullName = "Giáo viên Tin học",
                Email = "giaovien@itexam.online",
                Role = UserRole.Teacher,
                SchoolId = savedSchool.Id,
                ClassId = null,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true
            };

            var studentUser = new AppUser
            {
                Username = "hs_khoi6",
                PasswordHash = defaultPasswordHash,
                FullName = "Nguyễn Minh An",
                Email = "hocsinh6a1@itexam.online",
                Role = UserRole.Student,
                SchoolId = savedSchool.Id,
                ClassId = class6A1.Id,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                IsActive = true
            };

            context.Users.AddOrUpdate(u => u.Username, adminUser, teacherUser, studentUser);
            context.SaveChanges();

            var savedTeacher = context.Users.First(u => u.Username == "gv_tinhoc");

            // 4. KHỞI TẠO BÀI HỌC LÝ THUYẾT HTML MẪU (KHỐI 6)
            context.Lessons.AddOrUpdate(
                l => l.Title,
                new Lesson
                {
                    Grade = GradeLevel.Grade6,
                    OrderIndex = 1,
                    Title = "Bài 1: Làm quen với Soạn thảo văn bản trên đám mây (Google Docs)",
                    Summary = "Tìm hiểu giao diện, cách định dạng phông chữ, căn lề đoạn văn và lưu trữ tự động trên Google Drive.",
                    ContentHtml = @"<div class='lesson-content'>
                                        <h4>1. Ưu điểm của Google Docs</h4>
                                        <p>Google Docs giúp học sinh soạn thảo văn bản trực tiếp trên trình duyệt web và <strong>tự động lưu trữ</strong> mọi thay đổi.</p>
                                        <h4>2. Các thao tác định dạng cơ bản</h4>
                                        <ul>
                                            <li><strong>Ctrl + B</strong>: In đậm chữ (Bold)</li>
                                            <li><strong>Ctrl + I</strong>: In nghiêng chữ (Italic)</li>
                                            <li><strong>Ctrl + U</strong>: Gạch chân chữ (Underline)</li>
                                        </ul>
                                    </div>",
                    IsPublished = true,
                    CreatedByUserId = savedTeacher.Id,
                    CreatedAt = DateTime.Now
                });

            // 5. KHỞI TẠO CHỦ ĐỀ THỰC HÀNH CLOUD MẪU (DOCS & SHEETS KHỐI 6)
            context.PracticeTopics.AddOrUpdate(
                t => t.Title,
                new PracticeTopic
                {
                    Grade = GradeLevel.Grade6,
                    Title = "Thực hành 1: Trình bày đơn xin phép nghỉ học trên Google Docs",
                    InstructionsHtml = "<p>Em hãy trình bày văn bản theo đúng mẫu Quốc hiệu, Tiêu ngữ, căn giữa tiêu đề và định dạng phông chữ Times New Roman cỡ 13.</p>",
                    AppType = WorkspaceAppType.GoogleDocs,
                    TemplateFileId = null,
                    DefaultDurationMinutes = 45,
                    IsPublished = true,
                    CreatedByUserId = savedTeacher.Id,
                    CreatedAt = DateTime.Now
                },
                new PracticeTopic
                {
                    Grade = GradeLevel.Grade6,
                    Title = "Thực hành 2: Lập bảng điểm cá nhân trên Google Sheets",
                    InstructionsHtml = "<p>Em hãy nhập điểm các môn học và sử dụng hàm <code>=AVERAGE(...)</code> để tính điểm trung bình.</p>",
                    AppType = WorkspaceAppType.GoogleSheets,
                    TemplateFileId = null,
                    DefaultDurationMinutes = 45,
                    IsPublished = true,
                    CreatedByUserId = savedTeacher.Id,
                    CreatedAt = DateTime.Now
                });
            context.SaveChanges();

            // 6. KHỞI TẠO 5 CÂU HỎI MẪU THUỘC 5 LOẠI ĐA HÌNH & 1 ĐỀ KIỂM TRA KHỐI 6
            if (!context.Exams.Any(e => e.Title == "Kiểm tra 15 phút: Ứng dụng Văn phòng Đám mây (Khối 6)"))
            {
                // Câu 1: SingleChoice (1 lựa chọn đúng)
                var q1 = new Question
                {
                    Grade = GradeLevel.Grade6,
                    QuestionType = QuestionType.SingleChoice,
                    Difficulty = QuestionDifficulty.Easy,
                    ScoringRule = QuestionScoringRule.AllOrNothing,
                    ContentHtml = "<p>Tổ hợp phím nào dùng để <strong>In đậm (Bold)</strong> văn bản trong Google Docs?</p>",
                    OptionsJson = JsonConvert.SerializeObject(new ChoiceOptionsPayload
                    {
                        Options = new List<ChoiceOptionItem>
                        {
                            new ChoiceOptionItem { Id = "A", Text = "Ctrl + B" },
                            new ChoiceOptionItem { Id = "B", Text = "Ctrl + I" },
                            new ChoiceOptionItem { Id = "C", Text = "Ctrl + U" },
                            new ChoiceOptionItem { Id = "D", Text = "Ctrl + P" }
                        }
                    }),
                    AnswerKeyJson = JsonConvert.SerializeObject(new SingleChoiceAnswerPayload { SelectedId = "A" }),
                    ExplanationHtml = "<p>Ctrl + B (Bold) dùng để in đậm văn bản.</p>",
                    CreatedByUserId = savedTeacher.Id
                };

                // Câu 2: MultipleChoice (Nhiều lựa chọn đúng)
                var q2 = new Question
                {
                    Grade = GradeLevel.Grade6,
                    QuestionType = QuestionType.MultipleChoice,
                    Difficulty = QuestionDifficulty.Medium,
                    ScoringRule = QuestionScoringRule.PartialEqual,
                    ContentHtml = "<p>Những ứng dụng nào sau đây thuộc hệ sinh thái văn phòng trực tuyến của <strong>Google</strong>? (Chọn từ 2 đáp án đúng)</p>",
                    OptionsJson = JsonConvert.SerializeObject(new ChoiceOptionsPayload
                    {
                        Options = new List<ChoiceOptionItem>
                        {
                            new ChoiceOptionItem { Id = "A", Text = "Google Docs" },
                            new ChoiceOptionItem { Id = "B", Text = "Google Sheets" },
                            new ChoiceOptionItem { Id = "C", Text = "Microsoft Paint" },
                            new ChoiceOptionItem { Id = "D", Text = "Windows Explorer" }
                        }
                    }),
                    AnswerKeyJson = JsonConvert.SerializeObject(new MultipleChoiceAnswerPayload
                    {
                        SelectedIds = new List<string> { "A", "B" }
                    }),
                    ExplanationHtml = "<p>Google Docs và Google Sheets là hai ứng dụng trực tuyến của Google.</p>",
                    CreatedByUserId = savedTeacher.Id
                };

                // Câu 3: TrueFalseCluster (Đúng/Sai 4 nhận định - Tính điểm lũy tiến)
                var q3 = new Question
                {
                    Grade = GradeLevel.Grade6,
                    QuestionType = QuestionType.TrueFalseCluster,
                    Difficulty = QuestionDifficulty.Medium,
                    ScoringRule = QuestionScoringRule.PartialProgressive,
                    ContentHtml = "<p>Xét các phát biểu sau về việc làm bài thực hành trên Google Docs và Google Sheets:</p>",
                    OptionsJson = JsonConvert.SerializeObject(new TrueFalseOptionsPayload
                    {
                        Statements = new List<TrueFalseStatementItem>
                        {
                            new TrueFalseStatementItem { Id = "a", Content = "Mọi nội dung gõ vào Google Docs đều được lưu tự động lên đám mây." },
                            new TrueFalseStatementItem { Id = "b", Content = "Bắt buộc phải cài đặt đĩa CD phần mềm vào ổ cứng mới mở được Google Docs." },
                            new TrueFalseStatementItem { Id = "c", Content = "Trong Google Sheets, mọi công thức tính toán đều bắt đầu bằng dấu bằng (=)." },
                            new TrueFalseStatementItem { Id = "d", Content = "Chế độ Chỉ xem (View-Only) cho phép người xem xóa toàn bộ nội dung trong tệp." }
                        }
                    }),
                    AnswerKeyJson = JsonConvert.SerializeObject(new TrueFalseAnswerPayload
                    {
                        Answers = new Dictionary<string, bool>
                        {
                            { "a", true },
                            { "b", false },
                            { "c", true },
                            { "d", false }
                        }
                    }),
                    ExplanationHtml = "<p>Ý (a) và (c) Đúng; ý (b) và (d) Sai.</p>",
                    CreatedByUserId = savedTeacher.Id
                };

                // Câu 4: FillInBlankDragDrop (Điền từ kéo thả)
                var q4 = new Question
                {
                    Grade = GradeLevel.Grade6,
                    QuestionType = QuestionType.FillInBlankDragDrop,
                    Difficulty = QuestionDifficulty.Medium,
                    ScoringRule = QuestionScoringRule.PartialEqual,
                    ContentHtml = "<p>Hệ thống trí tuệ nhân tạo Gemini là sản phẩm của tập đoàn {{1}}, trong khi ứng dụng bảng tính trực tuyến của hãng này có tên là {{2}}.</p>",
                    OptionsJson = JsonConvert.SerializeObject(new FillInBlankOptionsPayload
                    {
                        BlankKeys = new List<string> { "1", "2" },
                        WordBank = new List<string> { "Google", "Google Sheets", "Apple", "Photoshop" }
                    }),
                    AnswerKeyJson = JsonConvert.SerializeObject(new FillInBlankAnswerPayload
                    {
                        FilledBlanks = new Dictionary<string, string>
                        {
                            { "1", "Google" },
                            { "2", "Google Sheets" }
                        }
                    }),
                    ExplanationHtml = "<p>Vị trí (1) là Google, vị trí (2) là Google Sheets.</p>",
                    CreatedByUserId = savedTeacher.Id
                };

                // Câu 5: Matching (Ghép nối cặp giá trị)
                var q5 = new Question
                {
                    Grade = GradeLevel.Grade6,
                    QuestionType = QuestionType.Matching,
                    Difficulty = QuestionDifficulty.Hard,
                    ScoringRule = QuestionScoringRule.PartialEqual,
                    ContentHtml = "<p>Em hãy ghép mỗi công cụ/hàm ở Cột A với chức năng tương ứng ở Cột B:</p>",
                    OptionsJson = JsonConvert.SerializeObject(new MatchingOptionsPayload
                    {
                        LeftColumn = new List<MatchingNodeItem>
                        {
                            new MatchingNodeItem { Id = "L1", Content = "Hàm =SUM(A1:A5)" },
                            new MatchingNodeItem { Id = "L2", Content = "Hàm =MAX(A1:A5)" },
                            new MatchingNodeItem { Id = "L3", Content = "Tổ hợp phím Ctrl + Z" }
                        },
                        RightColumn = new List<MatchingNodeItem>
                        {
                            new MatchingNodeItem { Id = "R1", Content = "Tính tổng các số trong vùng A1 đến A5" },
                            new MatchingNodeItem { Id = "R2", Content = "Tìm giá trị lớn nhất trong vùng A1 đến A5" },
                            new MatchingNodeItem { Id = "R3", Content = "Hoàn tác (Quay lại thao tác vừa thực hiện)" }
                        }
                    }),
                    AnswerKeyJson = JsonConvert.SerializeObject(new MatchingAnswerPayload
                    {
                        Pairs = new Dictionary<string, string>
                        {
                            { "L1", "R1" },
                            { "L2", "R2" },
                            { "L3", "R3" }
                        }
                    }),
                    ExplanationHtml = "<p>SUM: tính tổng, MAX: giá trị lớn nhất, Ctrl + Z: hoàn tác.</p>",
                    CreatedByUserId = savedTeacher.Id
                };

                context.Questions.AddRange(new[] { q1, q2, q3, q4, q5 });
                context.SaveChanges();

                var demoExam = new Exam
                {
                    Grade = GradeLevel.Grade6,
                    Title = "Kiểm tra 15 phút: Ứng dụng Văn phòng Đám mây (Khối 6)",
                    Description = "Đề kiểm tra tổng hợp gồm 5 loại câu hỏi: 1 lựa chọn, Nhiều lựa chọn, Đúng/Sai, Kéo thả từ và Ghép nối.",
                    DurationMinutes = 15,
                    MaxAttempts = 3,
                    ShuffleQuestions = true,
                    ShuffleOptions = true,
                    IsPublished = true,
                    CreatedByUserId = savedTeacher.Id,
                    CreatedAt = DateTime.Now
                };
                context.Exams.Add(demoExam);
                context.SaveChanges();

                context.ExamQuestions.AddRange(new[]
                {
                    new ExamQuestion { ExamId = demoExam.Id, QuestionId = q1.Id, Score = 2.0m, OrderIndex = 1 },
                    new ExamQuestion { ExamId = demoExam.Id, QuestionId = q2.Id, Score = 2.0m, OrderIndex = 2 },
                    new ExamQuestion { ExamId = demoExam.Id, QuestionId = q3.Id, Score = 2.0m, OrderIndex = 3 },
                    new ExamQuestion { ExamId = demoExam.Id, QuestionId = q4.Id, Score = 2.0m, OrderIndex = 4 },
                    new ExamQuestion { ExamId = demoExam.Id, QuestionId = q5.Id, Score = 2.0m, OrderIndex = 5 }
                });
                context.SaveChanges();
            }
            #endregion
        }
    }
}
