using System;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Questions.Strategies;

namespace itexam_v2.Services.Practices
{
    public interface IPracticeTemplateStorage
    {
        Task<string> SaveTemplateAsync(string folderId, string name, byte[] bytes, string sourceMimeType, string conversionMimeType);
    }

    internal static class PracticeTemplateFiles
    {
        internal const string TooLarge = "Tệp mẫu không được vượt quá 20 MB.";
        internal const string StorageFailure = "Không thể lưu hoặc chuyển tệp mẫu trên Google Drive. Vui lòng thử lại.";

        internal static string ExtensionFor(WorkspaceAppType appType)
        {
            switch (appType)
            {
                case WorkspaceAppType.GoogleDocs: return ".docx";
                case WorkspaceAppType.GoogleSheets: return ".xlsx";
                case WorkspaceAppType.GoogleSlides: return ".pptx";
                default: return null;
            }
        }

        internal static PracticeInstructionUpload Read(WorkspaceAppType appType, string name, Stream stream)
        {
            string extension = ExtensionFor(appType);
            if (extension == null)
                throw new InvalidDataException("Ứng dụng này không hỗ trợ tải tệp mẫu.");

            string message = "Tệp mẫu phải là tệp " + extension + " hợp lệ, đúng với ứng dụng thực hành đã chọn. Không hỗ trợ PDF.";
            if (name == null || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(message);

            try { return PracticeInstructionUpload.Read(name, stream, TooLarge); }
            catch (InvalidDataException ex) when (ex.Message != TooLarge)
            {
                throw new InvalidDataException(message, ex);
            }
        }

        internal static Task<string> SaveAsync(IPracticeTemplateStorage storage, string folderId, string prefix,
            PracticeInstructionUpload upload)
        {
            if (storage == null)
                throw new InvalidOperationException(StorageFailure);

            return storage.SaveTemplateAsync(folderId, prefix + Path.GetFileNameWithoutExtension(upload.FileName),
                upload.Bytes, upload.SourceMimeType, upload.ConversionMimeType);
        }

        internal static string OwnedId(string templateId, string uploadedName)
        {
            return string.IsNullOrWhiteSpace(uploadedName) ? null : templateId;
        }

        internal static Task DeleteUnreferencedAsync(ItExamDbContext db, string templateId, Func<string, Task> delete)
        {
            return PracticeInstructionFileChanges.DeleteAsync(templateId, async id =>
            {
                if (await TopicsReferencing(db.PracticeTopics.AsNoTracking(), id).AnyAsync())
                    return;

                var options = await QuestionReferenceCandidates(db.Questions.AsNoTracking(), db.ExamAttemptAnswers.AsNoTracking(), id)
                    .Distinct().ToListAsync();
                if (!options.Any(json => OptionsReference(json, id)))
                    await delete(id);
            });
        }

        internal static IQueryable<PracticeTopic> TopicsReferencing(IQueryable<PracticeTopic> topics, string id) =>
            topics.Where(topic => topic.TemplateFileId != null && topic.TemplateFileId.Trim() == id);

        internal static IQueryable<string> QuestionReferenceCandidates(IQueryable<Question> questions, IQueryable<ExamAttemptAnswer> answers, string id)
        {
            var questionOptions = questions.Where(question => question.QuestionType == QuestionType.CloudPractice).Select(question => question.OptionsJson);
            var pinnedOptions = answers.Where(answer => answer.QuestionTypeAtStart == QuestionType.CloudPractice &&
                answer.Attempt.Status == ExamAttemptStatus.Doing).Select(answer => answer.OptionsJsonAtStart);
            return questionOptions.Concat(pinnedOptions)
                .Where(json => json != null && (json.Contains(id) || json.Contains("\\u")));
        }

        internal static bool OptionsReference(string json, string id) =>
            CloudPracticeQuestionHelper.TryReadOptions(json, out var options) &&
            string.Equals(options.TemplateFileId?.Trim(), id, StringComparison.Ordinal);
    }
}
