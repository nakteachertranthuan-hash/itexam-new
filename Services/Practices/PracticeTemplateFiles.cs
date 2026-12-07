using System;
using System.IO;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;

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
    }
}
