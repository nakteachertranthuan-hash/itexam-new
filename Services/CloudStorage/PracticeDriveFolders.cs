using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Google;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.CloudStorage
{
    public static class PracticeStorageSettings
    {
        public const string VersionSetting = "GoogleDrive:PracticeStorageVersion";
        public const string AutoCapturePdfSetting = "GoogleDrive:AutoCapturePracticePdf";
        public const string GradingGrantMinutesSetting = "GoogleDrive:PracticeGradingGrantMinutes";
        public const int DefaultGradingGrantMinutes = 120;

        /// <summary>
        /// Phiên bản lưu trữ cho bài làm mới; mặc định 1 (cách cũ). Bài làm đã tạo giữ phiên bản đã chốt.
        /// </summary>
        public static int CurrentVersion => Parse(ConfigurationManager.AppSettings[VersionSetting]);

        /// <summary>
        /// Tắt chụp PDF tự động theo mặc định (chấm trực tiếp trên tệp gốc đã khóa); giữ nguyên mã chụp PDF để bật lại khi cần.
        /// </summary>
        public static bool AutoCapturePracticePdf => ParseBool(ConfigurationManager.AppSettings[AutoCapturePdfSetting]);

        /// <summary>
        /// Thời hạn quyền chỉ xem tệp gốc cấp tạm cho giáo viên khi chấm bài (mặc định 120 phút).
        /// </summary>
        public static TimeSpan GradingGrantLifetime =>
            TimeSpan.FromMinutes(ParseGradingGrantMinutes(ConfigurationManager.AppSettings[GradingGrantMinutesSetting]));

        internal static int Parse(string raw)
        {
            return (raw ?? string.Empty).Trim() == "2" ? PracticeStorageVersions.V2 : PracticeStorageVersions.V1;
        }

        internal static bool ParseBool(string raw)
        {
            return string.Equals((raw ?? string.Empty).Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        internal static int ParseGradingGrantMinutes(string raw)
        {
            if (int.TryParse((raw ?? string.Empty).Trim(), out int minutes) && minutes >= 5 && minutes <= 480)
            {
                return minutes;
            }

            return DefaultGradingGrantMinutes;
        }
    }

    public sealed class PracticeFolderSegment
    {
        public PracticeFolderSegment(string key, string name)
        {
            Key = key;
            Name = name;
        }

        public string Key { get; }
        public string Name { get; }
    }

    /// <summary>
    /// Đường dẫn root/[mã trường]/[năm học]/[tên bài thực hành hoặc bài thi]/[lớp]; khóa mỗi cấp dùng mã số nên trùng tên hay đổi tên không làm lẫn thư mục.
    /// </summary>
    public static class PracticeFolderPaths
    {
        public static List<PracticeFolderSegment> ForTemplate(int schoolId, string schoolCode)
        {
            string schoolKey = "s" + schoolId;
            return new List<PracticeFolderSegment>
            {
                new PracticeFolderSegment(schoolKey, Clean(schoolCode, "Truong-" + schoolId)),
                new PracticeFolderSegment(schoolKey + "/template", "TEMPLATE")
            };
        }

        public static List<PracticeFolderSegment> ForPractice(int? schoolId, string schoolCode, string schoolYear, int topicId,
            string topicTitle, int? classId, string className, GradeLevel grade)
        {
            return Build(schoolId, schoolCode, schoolYear, "p" + topicId, topicTitle, classId, className, grade);
        }

        public static List<PracticeFolderSegment> ForExam(int? schoolId, string schoolCode, string schoolYear, int examId,
            string examTitle, int? classId, string className, GradeLevel? grade)
        {
            return Build(schoolId, schoolCode, schoolYear, "e" + examId, examTitle, classId, className, grade);
        }

        /// <summary>
        /// Năm học của bài làm: lấy theo lớp; bài không có lớp thì tính theo ngày tạo bài (từ tháng 8 là năm học mới),
        /// nên sang năm học mới bài cũ vẫn ở năm học cũ.
        /// </summary>
        public static string SchoolYearOf(string classSchoolYear, DateTime recordCreatedAt)
        {
            if (!string.IsNullOrWhiteSpace(classSchoolYear)) return classSchoolYear.Trim();
            int year = recordCreatedAt.Month >= 8 ? recordCreatedAt.Year : recordCreatedAt.Year - 1;
            return year + "-" + (year + 1);
        }

        private static List<PracticeFolderSegment> Build(int? schoolId, string schoolCode, string schoolYear, string assignmentKey,
            string title, int? classId, string className, GradeLevel? grade)
        {
            string yearName = Clean(schoolYear, "Chua-ro-nam-hoc");
            var yearMatch = Regex.Match(yearName, @"\A(\d{4})\s*[-/–]\s*(\d{4})\z");
            if (yearMatch.Success) yearName = yearMatch.Groups[1].Value + "-" + yearMatch.Groups[2].Value;
            string school = "s" + (schoolId ?? 0);
            string year = school + "/y" + Regex.Replace(yearName, @"\s+", string.Empty);
            string assignment = year + "/" + assignmentKey;
            string classKey = classId.HasValue ? "c" + classId.Value : "g" + (grade.HasValue ? (int)grade.Value : 0);
            string classFallback = grade.HasValue ? "K" + (int)grade.Value : "Chua-xep-lop";
            return new List<PracticeFolderSegment>
            {
                new PracticeFolderSegment(school, Clean(schoolCode, schoolId.HasValue ? "Truong-" + schoolId.Value : "Chung")),
                new PracticeFolderSegment(year, yearName),
                new PracticeFolderSegment(assignment, Clean(title, assignmentKey)),
                new PracticeFolderSegment(assignment + "/" + classKey, Clean(className, classFallback))
            };
        }

        internal static string Clean(string name, string fallback)
        {
            string value = Regex.Replace(name ?? string.Empty, @"[\s\u0000-\u001f]+", " ").Trim();
            if (value.Length == 0) value = fallback;
            return value.Length <= 120 ? value : value.Substring(0, 120).TrimEnd();
        }
    }

    /// <summary>
    /// Ảnh draw.io phiên bản 2: mỗi lần lưu ghi một tệp mới; bên gọi chỉ trỏ sang tệp mới khi CSDL đã ghi xong rồi mới xóa tệp cũ,
    /// nên lần lưu bị lỗi không bao giờ thay ảnh đã được chấp nhận.
    /// </summary>
    public static class PracticeDrawingFiles
    {
        /// <summary>
        /// Bản lưu mới nằm cùng thư mục với ảnh đã nhận trước đó, để đổi cấu trúc thư mục hay sang năm học mới không làm ảnh của bài đang làm bị dời chỗ.
        /// </summary>
        public static async Task<string> SaveRevisionAsync(IPracticeFileStorage storage, string previousFileId,
            Func<Task<string>> resolveFolder, string fileName, byte[] content)
        {
            string folderId = null;
            if (!string.IsNullOrWhiteSpace(previousFileId))
            {
                try { folderId = await storage.GetPrivateItemParentAsync(previousFileId); }
                catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound) { }
                catch (InvalidOperationException) { }
            }
            if (folderId == null) folderId = await resolveFolder();
            return await storage.SavePrivateImageAsync(null, folderId, fileName, content);
        }

        public static async Task DeleteQuietlyAsync(IPracticeFileStorage storage, string fileId)
        {
            if (string.IsNullOrWhiteSpace(fileId)) return;
            try { await storage.DeletePrivateItemAsync(fileId); } catch { }
        }
    }

    public interface IPracticeFolderStore
    {
        Task<string> FindAsync(string key);
        Task<bool> TryAddAsync(string key, string folderId);
    }

    /// <summary>
    /// Lưu mã thư mục bằng kết nối riêng, ngoài giao dịch của bài làm, để thư mục đã tạo trên Drive không bị mất dấu khi bài làm lỗi.
    /// </summary>
    public sealed class SqlPracticeFolderStore : IPracticeFolderStore
    {
        public async Task<string> FindAsync(string key)
        {
            using (var db = new ItExamDbContext())
            {
                return await db.PracticeDriveFolders.AsNoTracking()
                    .Where(f => f.FolderKey == key).Select(f => f.FolderId).FirstOrDefaultAsync();
            }
        }

        public async Task<bool> TryAddAsync(string key, string folderId)
        {
            using (var db = new ItExamDbContext())
            {
                db.PracticeDriveFolders.Add(new PracticeDriveFolder { FolderKey = key, FolderId = folderId, CreatedAt = DateTime.Now });
                try
                {
                    await db.SaveChangesAsync();
                    return true;
                }
                catch (DbUpdateException)
                {
                    return false;
                }
            }
        }
    }

    public sealed class PracticeFolderResolver
    {
        private readonly IPracticeFolderStore _store;
        private readonly IPracticeFileStorage _storage;

        public PracticeFolderResolver(IPracticeFolderStore store, IPracticeFileStorage storage)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        }

        /// <summary>
        /// Trả về mã thư mục cấp cuối, tạo các cấp còn thiếu. Hai yêu cầu cùng lúc: bên ghi sau xóa thư mục mình vừa tạo và dùng thư mục đã ghi.
        /// </summary>
        public async Task<string> ResolveAsync(IEnumerable<PracticeFolderSegment> path)
        {
            string parentId = null;
            foreach (var segment in path)
            {
                string folderId = await _store.FindAsync(segment.Key);
                if (folderId == null)
                {
                    string created = await _storage.CreatePracticeFolderAsync(parentId, segment.Name);
                    if (await _store.TryAddAsync(segment.Key, created))
                    {
                        folderId = created;
                    }
                    else
                    {
                        folderId = await _store.FindAsync(segment.Key);
                        try { await _storage.DeletePrivateItemAsync(created); } catch { }
                        if (folderId == null)
                        {
                            throw new InvalidOperationException("Không lưu được thư mục lưu trữ bài làm.");
                        }
                    }
                }
                parentId = folderId;
            }
            return parentId;
        }
    }
}
