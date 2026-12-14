using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Runtime.Caching;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Lessons;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace itexam_v2.Services.Lessons
{
    internal sealed class InteractiveCheckpointService
    {
        private readonly ItExamDbContext _db;

        internal InteractiveCheckpointService(ItExamDbContext db) { _db = db; }

        internal Task<model_Result<SubmitCheckpointResult>> SubmitAsync(SubmitCheckpointRequest request, UserSessionModel student)
        {
            if (request == null || !InteractiveLessonContent.IsValidCheckpointKey(request.CheckpointId) ||
                string.IsNullOrEmpty(request.AnswerJson) || request.AnswerJson.Length > 4096)
                return Task.FromResult(model_Result<SubmitCheckpointResult>.Fail("Dữ liệu checkpoint không hợp lệ."));
            return UpdateAsync(request.LessonId, request.Version, request, student);
        }

        internal Task<model_Result<SubmitCheckpointResult>> MarkVideoEndedAsync(VideoEndedRequest request, UserSessionModel student)
        {
            return UpdateAsync(request?.LessonId, request?.Version ?? 0, null, student);
        }

        private async Task<model_Result<SubmitCheckpointResult>> UpdateAsync(int? requestedLessonId, int version,
            SubmitCheckpointRequest request, UserSessionModel student)
        {
            if (!requestedLessonId.HasValue || requestedLessonId < 0 || version <= 0)
                return model_Result<SubmitCheckpointResult>.Fail("Dữ liệu bài học không hợp lệ.");
            if (student == null || !student.IsStudent || student.UserId <= 0)
                return model_Result<SubmitCheckpointResult>.Fail("Chỉ học sinh mới có thể trả lời checkpoint.");

            int lessonId = requestedLessonId.Value;
            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Serialize submissions by student, including when a progress row does not exist yet.
                await _db.Database.SqlQuery<int>("SELECT Id FROM dbo.Users WITH (UPDLOCK) WHERE Id = @p0", student.UserId).SingleAsync();
                var current = await LessonScope.InteractivePackagesForStudent(_db.LessonInteractivePackages.AsNoTracking(),
                        _db.Lessons.AsNoTracking(), student, lessonId)
                    .Select(p => new { p.Id, p.Version, p.Lesson.ContentType }).FirstOrDefaultAsync();
                var rejection = VersionError(current?.Version, version);
                if (rejection != null)
                    return model_Result<SubmitCheckpointResult>.Fail(rejection);

                var checkpoints = await _db.LessonInteractiveCheckpoints.AsNoTracking()
                    .Where(c => c.PackageId == current.Id).ToListAsync();
                var verified = await _db.StudentLessonCheckpoints.AsNoTracking()
                    .Where(c => c.StudentId == student.UserId && c.Checkpoint.PackageId == current.Id)
                    .Select(c => c.CheckpointId).ToListAsync();
                var progress = await _db.StudentLessons.SingleOrDefaultAsync(l => l.LessonId == lessonId && l.StudentId == student.UserId);
                bool isVideo = current.ContentType == LessonContentType.Video;
                bool alreadyCompleted = progress?.Status == LearningStatus.Completed;
                bool markEnded = request == null;
                model_Result<SubmitCheckpointResult> result;
                int? newlyVerified = null;
                if (markEnded)
                {
                    // The player reports the end; the server independently checks the version and all answers.
                    if (!CanRecordVideoEnd(isVideo, verified.Count, checkpoints.Count))
                        return model_Result<SubmitCheckpointResult>.Fail("Cần trả lời đúng tất cả câu hỏi trước khi hoàn thành video.");
                    result = model_Result<SubmitCheckpointResult>.Success(new SubmitCheckpointResult
                    {
                        Completed = true, VerifiedCount = verified.Count
                    });
                }
                else
                {
                    result = Grade(checkpoints, new HashSet<int>(verified), request, alreadyCompleted, out newlyVerified,
                        canComplete: !isVideo || progress?.VideoEndedVersion == version);
                }
                if (newlyVerified.HasValue || (markEnded && progress?.VideoEndedVersion != version))
                {
                    if (newlyVerified.HasValue)
                        _db.StudentLessonCheckpoints.Add(new StudentLessonCheckpoint
                        {
                            StudentId = student.UserId, CheckpointId = newlyVerified.Value, CorrectAtUtc = DateTime.UtcNow
                        });
                    var now = DateTime.Now;
                    var isFirstVisit = progress == null;
                    progress = LessonService.RecordLessonVisit(progress, lessonId, student.UserId, now);
                    if (isFirstVisit)
                        _db.StudentLessons.Add(progress);
                    if (markEnded)
                        progress.VideoEndedVersion = version;
                    if (result.Data.Completed && progress.Status != LearningStatus.Completed)
                    {
                        progress.Status = LearningStatus.Completed;
                        progress.CompletedAt = now;
                    }
                    await _db.SaveChangesAsync();
                }
                transaction.Commit();
                return result;
            }
        }

        internal static bool CanRecordVideoEnd(bool isVideo, int verified, int total) =>
            isVideo && total > 0 && verified == total;

        internal static string VersionError(int? currentVersion, int submittedVersion)
        {
            if (!currentVersion.HasValue)
                return "Bài học không tồn tại hoặc chưa được mở cho em.";
            return currentVersion.Value != submittedVersion
                ? "Bài học đã có phiên bản mới. Hãy tải lại trang."
                : null;
        }

        internal async Task<IReadOnlyList<InteractiveCheckpointState>> ReadStatesAsync(int lessonId, int version, int studentId)
        {
            return await _db.LessonInteractiveCheckpoints.AsNoTracking()
                .Where(c => c.Package.LessonId == lessonId && c.Package.Version == version)
                .OrderBy(c => c.OrderIndex)
                .Select(c => new InteractiveCheckpointState
                {
                    Key = c.Key, Prompt = c.Prompt,
                    Verified = _db.StudentLessonCheckpoints.Any(s => s.CheckpointId == c.Id && s.StudentId == studentId)
                }).ToListAsync();
        }

        internal async Task<VideoLessonViewerViewModel> ReadVideoViewerAsync(int lessonId, int version, UserSessionModel viewer)
        {
            var package = await _db.LessonInteractivePackages.AsNoTracking()
                .Where(p => p.LessonId == lessonId && p.Version == version && p.YouTubeVideoId != null)
                .Select(p => new { p.Id, p.YouTubeVideoId }).SingleOrDefaultAsync();
            if (package == null) return null;
            var questions = await _db.LessonInteractiveCheckpoints.AsNoTracking()
                .Where(c => c.PackageId == package.Id && c.VideoTimeSeconds.HasValue)
                .OrderBy(c => c.VideoTimeSeconds)
                .Select(c => new
                {
                    c.Key, c.Prompt, c.VideoTimeSeconds, c.VideoOptionsJson,
                    Verified = _db.StudentLessonCheckpoints.Any(s => s.CheckpointId == c.Id && s.StudentId == viewer.UserId)
                }).ToListAsync();
            return new VideoLessonViewerViewModel
            {
                LessonId = lessonId, Version = version, YouTubeVideoId = package.YouTubeVideoId, IsStudent = viewer.IsStudent,
                Questions = questions.Select(q => new VideoQuestionViewModel
                {
                    Key = q.Key, Prompt = q.Prompt, TimeSeconds = q.VideoTimeSeconds.Value,
                    Options = JsonConvert.DeserializeObject<string[]>(q.VideoOptionsJson), Verified = q.Verified
                }).ToList()
            };
        }

        internal static model_Result<SubmitCheckpointResult> Grade(IReadOnlyCollection<LessonInteractiveCheckpoint> checkpoints,
            HashSet<int> verified, SubmitCheckpointRequest request, bool alreadyCompleted, out int? newlyVerified,
            bool canComplete = true)
        {
            newlyVerified = null;
            var checkpoint = checkpoints.SingleOrDefault(c => string.Equals(c.Key, request.CheckpointId, StringComparison.Ordinal));
            if (checkpoint == null)
                return model_Result<SubmitCheckpointResult>.Fail("Không tìm thấy checkpoint.");
            bool correct = Matches(checkpoint, request.AnswerJson);
            if (correct && verified.Add(checkpoint.Id))
            {
                newlyVerified = checkpoint.Id;
            }
            return model_Result<SubmitCheckpointResult>.Success(new SubmitCheckpointResult
            {
                Verified = correct,
                VerifiedCount = verified.Count,
                Completed = alreadyCompleted || (canComplete && checkpoints.Count > 0 && verified.Count == checkpoints.Count)
            });
        }

        // Strings are trimmed and compared ordinally ignoring case; booleans are exact.
        // Numbers compare by decimal value, without coercing strings. Arrays are flat sequences by default;
        // ignoreOrder compares a multiset, so repeated values still have to match.
        internal static bool Matches(LessonInteractiveCheckpoint checkpoint, string answerJson)
        {
            try
            {
                var expected = ReadAnswer(checkpoint.AnswerJson);
                var actual = ReadAnswer(answerJson);
                if (!(expected is JArray left))
                    return SameValue(expected, actual);
                if (!(actual is JArray right) || left.Count != right.Count)
                    return false;
                if (!checkpoint.IgnoreAnswerOrder)
                    return left.Zip(right, SameValue).All(x => x);
                var remaining = right.ToList();
                foreach (var value in left)
                {
                    int match = remaining.FindIndex(candidate => SameValue(value, candidate));
                    if (match < 0) return false;
                    remaining.RemoveAt(match);
                }
                return true;
            }
            catch (JsonException) { return false; }
            catch (OverflowException) { return false; }
            catch (InvalidCastException) { return false; }
        }

        private static JToken ReadAnswer(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json))
            { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal, MaxDepth = 3 })
            {
                var value = JToken.ReadFrom(reader);
                return reader.Read() ? null : value;
            }
        }

        private static bool SameValue(JToken left, JToken right)
        {
            if (left == null || right == null) return false;
            if ((left.Type == JTokenType.Integer || left.Type == JTokenType.Float) &&
                (right.Type == JTokenType.Integer || right.Type == JTokenType.Float))
                return (decimal)left == (decimal)right;
            if (left.Type == JTokenType.String && right.Type == JTokenType.String)
                return string.Equals(((string)left).Trim(), ((string)right).Trim(), StringComparison.OrdinalIgnoreCase);
            return left.Type == JTokenType.Boolean && right.Type == JTokenType.Boolean && (bool)left == (bool)right;
        }
    }

    internal static class CheckpointRateLimit
    {
        private static readonly object Gate = new object();

        internal static bool Allow(int studentId, int lessonId, DateTimeOffset now, string operation = "checkpoint")
        {
            long minute = now.UtcDateTime.Ticks / TimeSpan.TicksPerMinute;
            string key = $"interactive-lesson:{operation}:{studentId}:{lessonId}:{minute}";
            lock (Gate)
            {
                int count = (MemoryCache.Default.Get(key) as int?) ?? 0;
                if (count >= 20) return false;
                MemoryCache.Default.Set(key, count + 1, DateTimeOffset.UtcNow.AddMinutes(2));
                return true;
            }
        }
    }
}
