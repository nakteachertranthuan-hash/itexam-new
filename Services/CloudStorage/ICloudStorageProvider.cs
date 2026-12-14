using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Cloud;

namespace itexam_v2.Services.CloudStorage
{
    /// <summary>
    /// Giao diện chuẩn hóa các thao tác lưu trữ và quản lý tài liệu thực hành trên đám mây.
    /// Thiết kế đa hình giúp dễ dàng bổ sung nhà cung cấp mới (như OneDrive/Office 365) về sau.
    /// </summary>
    public interface ICloudStorageProvider
    {
        /// <summary>
        /// Định danh nhà cung cấp đám mây hiện tại.
        /// </summary>
        CloudProviderType ProviderType { get; }

        // 1. NGHIỆP VỤ UPLOAD
        Task<CloudUploadSessionResult> CreateResumableUploadSessionAsync(
            CloudUploadSessionRequest request,
            CancellationToken cancellationToken = default(CancellationToken));

        // 2. NGHIỆP VỤ QUẢN LÝ FILE & THƯ MỤC
        Task<CloudFileMetadata> GetFileMetadataAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<bool> DeleteFileAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<IList<CloudFolderItem>> GetSubFoldersTreeAsync(
            string rootFolderId = null,
            CancellationToken cancellationToken = default(CancellationToken));

        // 3. NGHIỆP VỤ ĐỌC & KẾT XUẤT (READ / EXPORT)
        Task<Stream> DownloadFileStreamAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<Stream> ExportNativeFileStreamAsync(
            string cloudFileId,
            string exportMimeType,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<string> ReadFileAsTextAsync(
            string cloudFileId,
            bool isNativeDoc,
            CancellationToken cancellationToken = default(CancellationToken));

        // 4. NGHIỆP VỤ TẠO MỚI, NHÂN BẢN FILE MẪU & CẬP NHẬT
        Task<CloudFileMetadata> UpdateFileContentAsync(
            string cloudFileId,
            Stream newContentStream,
            string contentMimeType,
            CancellationToken cancellationToken = default(CancellationToken));

        // 5. NGHIỆP VỤ PHÂN QUYỀN & KHÓA NỘI DUNG
        Task<bool> RevokePermissionAsync(
            string cloudFileId,
            string permissionId,
            CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>
        /// Khóa hoặc mở khóa chỉnh sửa nội dung tệp tức thì bằng ContentRestriction.
        /// </summary>
        Task SetFileReadOnlyAsync(
            string cloudFileId,
            bool isReadOnly,
            string reason = null,
            CancellationToken cancellationToken = default(CancellationToken));
    }

    public interface IPracticeFileStorage
    {
        Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
            CloudNativeDocType docType, string studentEmail, string parentFolderId = null);
        Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceAsync(string requestKey, string templateFileId,
            string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null);
        Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail);
        Task<string> CreatePracticeFolderAsync(string parentFolderId, string name);
        Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content);
        Task<byte[]> DownloadPrivateImageAsync(string fileId);
        Task DeletePrivateItemAsync(string fileId);
        Task<string> GetPrivateItemParentAsync(string fileId);
        Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable, string studentEmail = null);
        Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType, bool allowPrivateDrawing = false);
        Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId, string teacherEmail, System.DateTime? cutoffLocal = null, System.DateTime? expiresAtUtc = null);
        Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId);
        Task<Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage);
        Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, System.DateTime cutoffLocal);
    }

    public sealed class PracticeFileVerification
    {
        public string Error { get; set; }
        public string RevisionId { get; set; }
        public System.DateTime? ModifiedUtc { get; set; }
    }
}