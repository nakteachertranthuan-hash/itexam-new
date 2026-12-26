using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Upload;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using Newtonsoft.Json;

namespace itexam_v2.Services.CloudStorage
{
    /// <summary>
    /// Triển khai lưu trữ và điều khiển tài liệu thực hành trên Google Drive v3 thông qua Service Account.
    /// </summary>
    public class GoogleDriveStorageProvider : ICloudStorageProvider, IPracticeFileStorage, IPracticeInstructionStorage, IPracticeTemplateStorage,
        IPracticeDrawingStagingStorage, IPracticeWriterRecoveryStorage
    {
        private static readonly Lazy<GoogleCredential> _credential = CachedOnceLoaded(LoadCredentialSync);
        private static readonly Lazy<DriveService> _driveService = CachedOnceLoaded(CreateDriveService);
        private static readonly Lazy<DriveService> _privatePracticeDrive = CachedOnceLoaded(CreatePracticeDriveService);
        private static readonly PracticeInstructionPdfCache _sharedInstructionCache =
            new PracticeInstructionPdfCache(64 * 1024 * 1024, TimeSpan.FromMinutes(5));
        private readonly Func<DriveService> _getPracticeDrive;
        private readonly Func<DriveService> _getLegacyPracticeDrive;
        private readonly PracticeInstructionPdfCache _instructionCache;
        private static readonly HttpClient _httpClient = new HttpClient(DriveHttpClientFactory.Throttle(new HttpClientHandler()));

        public CloudProviderType ProviderType => CloudProviderType.GoogleDrive;

        public GoogleDriveStorageProvider() : this(() => _privatePracticeDrive.Value, _sharedInstructionCache, () => _driveService.Value) { QaIsolation.ThrowIfEnabled(); }

        internal GoogleDriveStorageProvider(Func<DriveService> getPracticeDrive, PracticeInstructionPdfCache instructionCache = null,
            Func<DriveService> getLegacyPracticeDrive = null)
        {
            _getPracticeDrive = getPracticeDrive;
            _getLegacyPracticeDrive = getLegacyPracticeDrive ?? getPracticeDrive;
            _instructionCache = instructionCache ?? new PracticeInstructionPdfCache(64 * 1024 * 1024, TimeSpan.FromMinutes(5));
        }

        /// <summary>
        /// Chỉ lưu kết quả khi tải thành công: lỗi (chưa có tệp khóa, chưa cấp quyền đọc...) được thử lại ở lần gọi sau
        /// thay vì bị giữ đến khi khởi động lại application pool.
        /// </summary>
        internal static Lazy<T> CachedOnceLoaded<T>(Func<T> factory)
        {
            return new Lazy<T>(factory, LazyThreadSafetyMode.PublicationOnly);
        }

        private static GoogleCredential LoadCredentialSync()
        {
            QaIsolation.ThrowIfEnabled();
            string physicalPath = ResolveServiceAccountKeyFile(
                ConfigurationManager.AppSettings["GoogleDrive:ServiceAccountKeyPath"], HostingEnvironment.MapPath);

            // Nạp trực tiếp từ file vào bộ nhớ bằng CredentialFactory, cô lập hoàn toàn với biến môi trường hệ thống
            var specificCredential = CredentialFactory.FromFile<ServiceAccountCredential>(physicalPath);
            return specificCredential
                .ToGoogleCredential()
                .CreateScoped(DriveService.ScopeConstants.Drive);
        }

        internal static string ResolveServiceAccountKeyFile(string configuredPath, Func<string, string> mapPath)
        {
            string virtualPath = string.IsNullOrWhiteSpace(configuredPath)
                ? itexam_v2.Services.Email.GoogleWorkspaceEmailService.DeploymentKeyPath
                : configuredPath.Trim();
            bool isVirtual = virtualPath.StartsWith("~", StringComparison.Ordinal) || virtualPath.StartsWith("/", StringComparison.Ordinal);
            string physicalPath = isVirtual ? (mapPath(virtualPath) ?? virtualPath) : virtualPath;
            string displayName = Path.GetFileName(virtualPath.Replace('\\', '/'));

            if (System.IO.File.Exists(physicalPath))
            {
                return physicalPath;
            }

            // File.Exists trả về false cả khi tệp có nhưng application pool không có quyền đọc, nên mở thử để phân biệt.
            try
            {
                using (System.IO.File.OpenRead(physicalPath)) { }
                return physicalPath;
            }
            catch (UnauthorizedAccessException ex)
            {
                System.Diagnostics.Trace.TraceError("Drive credential key permission failure: {0}", ex.GetType().Name);
                throw new UnauthorizedAccessException(
                    $"Ứng dụng không có quyền đọc tệp JSON của Google Service Account ({displayName}). Hãy cấp quyền đọc cho application pool.", ex);
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                System.Diagnostics.Trace.TraceError("Drive credential key missing: {0}", ex.GetType().Name);
                throw new FileNotFoundException(
                    $"Không tìm thấy tệp JSON của Google Service Account ({displayName}).", physicalPath, ex);
            }
        }

        private static DriveService CreateDriveService()
        {
            QaIsolation.ThrowIfEnabled();
            return new DriveService(DriveInitializer(_credential.Value, "itexam_v2_CloudWorkspace"));
        }

        internal static BaseClientService.Initializer DriveInitializer(Google.Apis.Http.IConfigurableHttpClientInitializer credential,
            string applicationName) =>
            new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                HttpClientFactory = new DriveHttpClientFactory(),
                DefaultExponentialBackOffPolicy = Google.Apis.Http.ExponentialBackOffPolicy.None,
                ApplicationName = applicationName
            };

        private static DriveService CreatePracticeDriveService()
        {
            QaIsolation.ThrowIfEnabled();
            var owner = ConfigurationManager.AppSettings["GoogleDrive:PrivatePracticeOwner"]?.Trim();
            if (string.IsNullOrWhiteSpace(owner))
            {
                throw new ConfigurationErrorsException("Chưa cấu hình tài khoản Google Workspace lưu trữ tệp thực hành riêng.");
            }

            return new DriveService(DriveInitializer(_credential.Value.CreateWithUser(owner), "itexam_v2_PrivatePractice"));
        }

        // =====================================================================
        // 1. UPLOAD: Khởi tạo phiên Resumable Upload (hỗ trợ CORS)
        // =====================================================================
        public async Task<CloudUploadSessionResult> CreateResumableUploadSessionAsync(
            CloudUploadSessionRequest request,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            bool isNative;
            string targetMimeType = ResolveTargetMimeType(request.ConvertToNativeType, request.SourceMimeType, out isNative);
            string folderId = !string.IsNullOrWhiteSpace(request.ParentFolderId)
                ? request.ParentFolderId
                : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

            string accessToken = await _credential.Value.UnderlyingCredential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
            string endpoint = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&supportsAllDrives=true&fields=id,name,size,mimeType,md5Checksum,webViewLink,webContentLink";

            using (var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                if (!string.IsNullOrWhiteSpace(request.ClientOrigin))
                {
                    httpReq.Headers.Add("Origin", request.ClientOrigin);
                }

                httpReq.Headers.Add("X-Upload-Content-Type", request.SourceMimeType);
                httpReq.Headers.Add("X-Upload-Content-Length", request.TotalSizeBytes.ToString());

                var metadata = new
                {
                    name = request.FileName,
                    mimeType = targetMimeType,
                    parents = !string.IsNullOrWhiteSpace(folderId) ? new[] { folderId } : null
                };

                string jsonBody = JsonConvert.SerializeObject(metadata, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
                httpReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                using (var response = await _httpClient.SendAsync(httpReq, cancellationToken))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string error = await response.Content.ReadAsStringAsync();
                        throw new InvalidOperationException($"Google Drive từ chối tạo phiên Upload (HTTP {(int)response.StatusCode}): {error}");
                    }

                    return new CloudUploadSessionResult
                    {
                        UploadSessionUri = response.Headers.Location,
                        ExpiresAtUtc = DateTime.UtcNow.AddDays(6),
                        RecommendedChunkSizeBytes = 5 * 1024 * 1024,
                        TargetMimeType = targetMimeType,
                        IsNativeDoc = isNative
                    };
                }
            }
        }

        // =====================================================================
        // 2. XỬ LÝ FILE & CÂY THƯ MỤC
        // =====================================================================
        public async Task<IList<CloudFolderItem>> GetSubFoldersTreeAsync(
            string rootFolderId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                string driveId = ConfigurationManager.AppSettings["GoogleDrive:DefaultDriveId"];
                string parentFolderId = !string.IsNullOrWhiteSpace(rootFolderId)
                    ? rootFolderId
                    : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

                var resultTree = new List<CloudFolderItem>();
                var listReq = _driveService.Value.Files.List();
                listReq.SupportsAllDrives = true;
                listReq.IncludeItemsFromAllDrives = true;

                if (!string.IsNullOrWhiteSpace(driveId))
                {
                    listReq.DriveId = driveId;
                    listReq.Corpora = "drive";
                }

                listReq.Q = "mimeType = 'application/vnd.google-apps.folder' and trashed = false";
                listReq.Fields = "files(id, name, parents, driveId)";
                listReq.PageSize = 500;

                var response = await listReq.ExecuteAsync(cancellationToken);
                var allFolders = response.Files ?? new List<Google.Apis.Drive.v3.Data.File>();

                if (allFolders.Count == 0)
                {
                    return resultTree;
                }

                var rootFolderObj = allFolders.FirstOrDefault(f => f.Id == parentFolderId);
                string targetDriveId = rootFolderObj?.DriveId;

                if (!string.IsNullOrEmpty(targetDriveId))
                {
                    allFolders = allFolders.Where(f => f.DriveId == targetDriveId).ToList();
                }
                else if (allFolders.Any(f => f.DriveId == parentFolderId))
                {
                    allFolders = allFolders.Where(f => f.DriveId == parentFolderId).ToList();
                }

                if (!string.IsNullOrEmpty(parentFolderId))
                {
                    BuildFolderHierarchy(allFolders, parentFolderId, 0, "", resultTree);
                }

                if (resultTree.Count == 0)
                {
                    var allFolderIds = new HashSet<string>(allFolders.Select(f => f.Id));
                    var topLevelFolders = allFolders
                        .Where(f => f.Id != parentFolderId && (f.Parents == null || !f.Parents.Any(p => allFolderIds.Contains(p))))
                        .OrderBy(f => f.Name);

                    foreach (var topFolder in topLevelFolders)
                    {
                        resultTree.Add(new CloudFolderItem
                        {
                            FolderId = topFolder.Id,
                            FolderName = topFolder.Name,
                            ParentFolderId = parentFolderId,
                            DisplayPath = $"📁 {topFolder.Name}",
                            Level = 0
                        });

                        BuildFolderHierarchy(allFolders, topFolder.Id, 1, topFolder.Name, resultTree);
                    }
                }

                return resultTree;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Lỗi khi truy vấn cây thư mục từ Google Drive.", ex);
            }
        }

        public async Task<CloudFileMetadata> GetFileMetadataAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var req = _driveService.Value.Files.Get(cloudFileId);
            req.SupportsAllDrives = true;
            req.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var file = await req.ExecuteAsync(cancellationToken);
            return MapToCloudMetadata(file);
        }

        public async Task<bool> DeleteFileAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var req = _driveService.Value.Files.Delete(cloudFileId);
            req.SupportsAllDrives = true;
            await req.ExecuteAsync(cancellationToken);
            return true;
        }

        // =====================================================================
        // 3. READ: Đọc Stream, Export PDF/Office, Đọc Text
        // =====================================================================
        public async Task<Stream> DownloadFileStreamAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var req = _driveService.Value.Files.Get(cloudFileId);
            req.SupportsAllDrives = true;
            return await DriveRetry.DownloadAsync("files.download", req.MediaDownloader, req.DownloadAsync,
                "Lỗi khi tải luồng dữ liệu từ Google Drive.", cancellationToken);
        }

        public Task<Stream> ExportNativeFileStreamAsync(
            string cloudFileId,
            string exportMimeType,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return ExportFileAsync(_driveService.Value, cloudFileId, exportMimeType, cancellationToken);
        }

        internal async Task<(string FileName, Stream Content)> DownloadExamSubmissionAsync(string fileId, bool drawing,
            string permissionId, DateTime? cutoffLocal, string revisionId, Func<Stream> openBuffer)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = "name,mimeType,ownedByMe,driveId,trashed";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (file.Trashed == true)
                throw new FileNotFoundException("Tệp bài làm đã bị đưa vào thùng rác.");
            if (file.OwnedByMe != true || !string.IsNullOrEmpty(file.DriveId) ||
                (drawing && file.MimeType != "image/png"))
                throw new InvalidOperationException("Không thể xác minh tệp bài làm.");

            if (!drawing)
                await VerifyLockedPracticeAsync(drive, fileId, permissionId, cutoffLocal, revisionId);

            const string error = "Không tải được tệp bài làm từ Google Drive.";
            var (exportType, extension) = ExamSubmissionExportFormat(file.MimeType);
            Stream content;
            if (exportType != null)
            {
                var export = drive.Files.Export(fileId, exportType);
                content = await DriveRetry.DownloadAsync("files.export", export.MediaDownloader, export.DownloadAsync,
                    error, CancellationToken.None, openBuffer);
            }
            else
            {
                var download = drive.Files.Get(fileId);
                content = await DriveRetry.DownloadAsync("files.download", download.MediaDownloader, download.DownloadAsync,
                    error, CancellationToken.None, openBuffer);
            }

            try
            {
                if (!drawing && revisionId != null)
                    await VerifyLockedPracticeAsync(drive, fileId, permissionId, cutoffLocal, revisionId);
                var name = file.Name;
                if (extension != null && !(name?.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ?? false))
                    name = (string.IsNullOrWhiteSpace(name) ? "Bai-lam" : name) + extension;
                return (name, content);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }

        internal static (string MimeType, string Extension) ExamSubmissionExportFormat(string mimeType)
        {
            switch (mimeType)
            {
                case "application/vnd.google-apps.document":
                    return ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx");
                case "application/vnd.google-apps.spreadsheet":
                    return ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx");
                case "application/vnd.google-apps.presentation":
                    return ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx");
                default:
                    return (null, null);
            }
        }

        public Task<Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage)
        {
            var drive = usesPrivateStorage ? _getPracticeDrive() : _driveService.Value;
            return ExportFileAsync(drive, cloudFileId, "application/pdf", CancellationToken.None);
        }

        internal async Task<Stream> ExportLockedPracticeAsync(string cloudFileId, string studentPermissionId, string mimeType,
            DateTime? cutoffLocal = null, string expectedRevision = null, CancellationToken token = default)
        {
            var drive = _getPracticeDrive();
            token.ThrowIfCancellationRequested();
            await VerifyLockedPracticeAsync(drive, cloudFileId, studentPermissionId, cutoffLocal, expectedRevision, token);
            var exported = await ExportFileAsync(drive, cloudFileId, mimeType, token);
            if (expectedRevision == null)
                return exported;
            try
            {
                token.ThrowIfCancellationRequested();
                await VerifyLockedPracticeAsync(drive, cloudFileId, studentPermissionId, cutoffLocal, expectedRevision, token);
                return exported;
            }
            catch
            {
                exported.Dispose();
                throw;
            }
        }

        internal async Task<bool> HasLockedPracticeLinkReaderAsync(string cloudFileId, string studentPermissionId,
            DateTime? cutoffLocal = null)
        {
            var grants = await VerifyLockedPracticeAsync(_getPracticeDrive(), cloudFileId, studentPermissionId, cutoffLocal);
            return grants.Any(IsDirectLinkReader);
        }

        private static async Task<List<Permission>> VerifyLockedPracticeAsync(DriveService drive, string cloudFileId,
            string studentPermissionId, DateTime? cutoffLocal, string expectedRevision = null, CancellationToken token = default)
        {
            var get = drive.Files.Get(cloudFileId);
            get.Fields = PracticeVerificationFields;
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
            if (!IsPrivatePracticeFile(file))
            {
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp thực hành.");
            }

            if (cutoffLocal.HasValue)
            {
                var verification = await VerifyPracticeRevisionsAsync(drive, cloudFileId, file, cutoffLocal.Value, token);
                if (verification.Error != null)
                    throw new InvalidOperationException(verification.Error);
                if (expectedRevision != null && !string.Equals(expectedRevision, verification.RevisionId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Phiên bản tệp đã thay đổi sau khi nộp bài.");
            }

            var (grants, _) = await GetLockedPracticePermissionsAsync(drive, cloudFileId, studentPermissionId, token);
            if (grants.Any(IsDirectLinkReader) && !HasOwnerReadOnlyRestriction(file))
                throw new InvalidOperationException("Chưa xác minh được khóa nội dung của tệp thực hành.");
            return grants;
        }

        private const string PracticeVerificationFields = "id,ownedByMe,writersCanShare,driveId,modifiedTime,owners(emailAddress),contentRestrictions(readOnly,ownerRestricted)";

        public async Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, DateTime cutoffLocal)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(cloudFileId);
            get.Fields = PracticeVerificationFields;
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            return await VerifyPracticeRevisionsAsync(drive, cloudFileId, file, cutoffLocal);
        }

        private static async Task<PracticeFileVerification> VerifyPracticeRevisionsAsync(DriveService drive,
            string cloudFileId, Google.Apis.Drive.v3.Data.File file, DateTime cutoffLocal, CancellationToken token = default)
        {
            if (!IsPrivatePracticeFile(file))
                return new PracticeFileVerification { Error = "Không thể xác minh quyền riêng tư của tệp thực hành." };

            DateTime? modifiedUtc = file.ModifiedTimeDateTimeOffset?.UtcDateTime;
            DateTime cutoffUtc = cutoffLocal.ToUniversalTime();
            string fallbackError = ExamPracticeRules.LateEditError(modifiedUtc, cutoffLocal);
            Revision latest = null;
            Revision lateEdit = null;
            var list = drive.Revisions.List(cloudFileId);
            list.Fields = "nextPageToken,revisions(id,modifiedTime,lastModifyingUser(emailAddress,me,displayName))";
            try
            {
                do
                {
                    var page = await DriveRetry.ExecuteAsync(list, "revisions.list", read: true, cancellationToken: token);
                    foreach (var revision in page.Revisions ?? Array.Empty<Revision>())
                    {
                        var time = revision.ModifiedTimeDateTimeOffset;
                        if (!time.HasValue || string.IsNullOrWhiteSpace(revision.Id))
                            return new PracticeFileVerification { Error = "Không xác minh được lịch sử chỉnh sửa của tệp." };
                        if (latest == null || time > latest.ModifiedTimeDateTimeOffset)
                            latest = revision;
                        var editor = revision.LastModifyingUser;
                        bool owner = editor?.Me == true || (!string.IsNullOrWhiteSpace(editor?.EmailAddress) &&
                            (file.Owners?.Any(o => string.Equals(o.EmailAddress, editor.EmailAddress, StringComparison.OrdinalIgnoreCase)) ?? false));
                        if (time.Value.UtcDateTime > cutoffUtc && !owner &&
                            (lateEdit == null || time > lateEdit.ModifiedTimeDateTimeOffset))
                            lateEdit = revision;
                    }
                    list.PageToken = page.NextPageToken;
                } while (!string.IsNullOrEmpty(list.PageToken));
            }
            catch (Google.GoogleApiException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Practice revision verification failed: HTTP {0}", ex.HttpStatusCode);
                return new PracticeFileVerification { Error = fallbackError ?? "Chưa thể xác minh lịch sử chỉnh sửa trên Google Drive. Vui lòng thử lại." };
            }

            if (lateEdit != null)
            {
                var editor = lateEdit.LastModifyingUser;
                string name = !string.IsNullOrWhiteSpace(editor?.DisplayName) ? editor.DisplayName
                    : !string.IsNullOrWhiteSpace(editor?.EmailAddress) ? editor.EmailAddress : "người chỉnh sửa ẩn danh";
                return new PracticeFileVerification { Error = string.Format(CultureInfo.InvariantCulture,
                    "Tệp có chỉnh sửa của {0} lúc {1:HH:mm:ss dd/MM/yyyy}, sau giờ nộp {2:HH:mm:ss dd/MM/yyyy}.",
                    name, lateEdit.ModifiedTimeDateTimeOffset.Value.LocalDateTime, cutoffLocal) };
            }

            return latest == null
                ? new PracticeFileVerification { Error = fallbackError, ModifiedUtc = modifiedUtc }
                : new PracticeFileVerification { RevisionId = latest.Id, ModifiedUtc = latest.ModifiedTimeDateTimeOffset.Value.UtcDateTime };
        }

        private static async Task<Stream> ExportFileAsync(DriveService drive, string cloudFileId,
            string exportMimeType, CancellationToken cancellationToken)
        {
            var req = drive.Files.Export(cloudFileId, exportMimeType);
            return await DriveRetry.DownloadAsync("files.export", req.MediaDownloader, req.DownloadAsync,
                "Lỗi khi kết xuất (Export) tài liệu Google Office.", cancellationToken);
        }

        public async Task<string> ReadFileAsTextAsync(
            string cloudFileId,
            bool isNativeDoc,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            using (Stream stream = isNativeDoc
                ? await ExportNativeFileStreamAsync(cloudFileId, "text/plain", cancellationToken)
                : await DownloadFileStreamAsync(cloudFileId, cancellationToken))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return await reader.ReadToEndAsync();
            }
        }

        // =====================================================================
        // 4. WRITE / EDIT: Tạo mới, Nhân bản từ Template hoặc Ghi đè nội dung
        // =====================================================================
        public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(
            string templateFileId, string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null) =>
            LoadMetricsDriveErrors.Observe(CreatePracticeFileCoreAsync(templateFileId, fileName, docType, studentEmail, parentFolderId));

        private async Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileCoreAsync(
            string templateFileId, string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null)
        {
            var drive = _getPracticeDrive();
            var file = await CreateOrCopyPracticeFileAsync(drive, templateFileId, fileName, docType, parentFolderId, null);

            try
            {
                var effective = await ListPracticePermissionsAsync(drive, file.Id);
                if (!IsPrivatePracticeFile(file) || effective.Any(HasUnsafeInheritedRole) ||
                    !IsOwnerOnly(DirectPracticePermissions(effective)))
                {
                    throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp thực hành.");
                }

                var permissionId = await OpenPracticeGrantsAsync(drive, file.Id, null, null, studentEmail);
                return (MapToCloudMetadata(file), permissionId);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(file.Id))
                {
                    try { await DriveRetry.ExecuteAsync(drive.Files.Delete(file.Id), "files.delete"); }
                    catch (Exception cleanup) when (DriveBusyException.IsBusy(ex))
                    {
                        System.Diagnostics.Trace.TraceWarning("Drive cleanup failed: operation=files.delete; exception={0}", cleanup.GetType().Name);
                    }
                }
                throw;
            }
        }

        private const string PracticeFileFields = "id,name,mimeType,webViewLink,webContentLink,ownedByMe,writersCanShare,driveId";

        private static async Task<Google.Apis.Drive.v3.Data.File> CreateOrCopyPracticeFileAsync(DriveService drive,
            string templateFileId, string fileName, CloudNativeDocType docType, string parentFolderId, string requestKey)
        {
            if (!string.IsNullOrWhiteSpace(templateFileId) && !IsDriveId(templateFileId))
            {
                throw new InvalidOperationException("Liên kết bên ngoài không phải là tệp mẫu Google Drive do hệ thống quản lý.");
            }

            string mimeType = ResolveTargetMimeType(docType, "application/octet-stream", out _);
            var fileMeta = new Google.Apis.Drive.v3.Data.File
            {
                Name = fileName,
                AppProperties = requestKey == null ? null : new Dictionary<string, string> { [PracticeRequestKeyProperty] = requestKey },
                Parents = new[] { PrivateParent(parentFolderId) },
                WritersCanShare = false
            };

            if (string.IsNullOrWhiteSpace(templateFileId))
            {
                fileMeta.MimeType = mimeType;
                var create = drive.Files.Create(fileMeta);
                create.IgnoreDefaultVisibility = true;
                create.Fields = PracticeFileFields;
                return await DriveRetry.ExecuteAsync(create, "files.create");
            }

            var getTemplate = drive.Files.Get(templateFileId);
            getTemplate.Fields = PracticeFileFields;
            var template = await DriveRetry.ExecuteAsync(getTemplate, "files.get", read: true);
            if (template.MimeType != mimeType || !IsPrivatePracticeFile(template) ||
                !IsOwnerOnly(await ListDirectPracticePermissionsAsync(drive, template.Id)))
            {
                throw new InvalidOperationException("Tệp mẫu thực hành phải là tệp riêng tư đúng loại do hệ thống sở hữu.");
            }

            var copy = drive.Files.Copy(fileMeta, template.Id);
            copy.IgnoreDefaultVisibility = true;
            copy.Fields = PracticeFileFields;
            return await DriveRetry.ExecuteAsync(copy, "files.copy");
        }

        private static bool IsDriveId(string id) => !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z");

        internal const string PracticeRequestKeyProperty = "itexamRequest";

        /// <summary>
        /// Tạo tệp bài làm đúng một lần cho mỗi requestKey: tệp được gắn appProperties itexamRequest=requestKey,
        /// nên lần chạy lại (sau lỗi hoặc IIS tái chế) tìm thấy tệp đã tạo và dùng lại thay vì tạo tệp mới.
        /// Không dùng files.generateIds vì Google Docs/Sheets/Slides không nhận mã tệp xin trước.
        /// </summary>
        public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceAsync(string requestKey, string templateFileId,
            string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null) =>
            LoadMetricsDriveErrors.Observe(CreatePracticeFileOnceCoreAsync(requestKey, templateFileId, fileName, docType, studentEmail,
                parentFolderId));

        private async Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceCoreAsync(string requestKey,
            string templateFileId, string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId)
        {
            if (!IsDriveId(requestKey) || requestKey.Length > 64)
                throw new InvalidOperationException("Mã yêu cầu tạo tệp không hợp lệ.");

            var drive = _getPracticeDrive();
            var file = await FindPracticeFileByRequestAsync(drive, requestKey) ??
                await CreateOrCopyPracticeFileAsync(drive, templateFileId, fileName, docType, parentFolderId, requestKey);

            string mimeType = ResolveTargetMimeType(docType, "application/octet-stream", out _);
            if (file.MimeType != mimeType || !IsPrivatePracticeFile(file))
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp thực hành.");

            var effective = await ListPracticePermissionsAsync(drive, file.Id);
            if (effective.Any(HasUnsafeInheritedRole))
                throw new InvalidOperationException("Tệp có quyền chỉnh sửa kế thừa; không thể mở quyền sửa an toàn.");
            var permissions = DirectPracticePermissions(effective);
            var grants = permissions.Where(p => p.Role != "owner").ToList();
            var students = grants.Where(p => p.Type == "user").ToList();
            var links = grants.Where(p => p.Type == "anyone").ToList();
            var link = links.FirstOrDefault();
            if (!IsOwnerOnly(permissions.Where(p => p.Role == "owner").ToList()) || students.Count > 1 || links.Count > 1 ||
                grants.Count != students.Count + links.Count ||
                (link != null && (link.AllowFileDiscovery != false || link.Role != "writer")))
            {
                throw new InvalidOperationException("Tệp thực hành có quyền chia sẻ không hợp lệ.");
            }

            // A file can finish creation after the strict exam cutoff. It is still the
            // exact owned marker; return it for SQL closure without creating a new writer.
            // Any ambiguous provider/cleanup error still throws and leaves journal dirty.
            string permissionId;
            try { permissionId = await OpenPracticeGrantsAsync(drive, file.Id, students.FirstOrDefault(), link, studentEmail); }
            catch (WriterWindowClosedException) { permissionId = StudentPractice.LinkPermissionPrefix + students.FirstOrDefault()?.Id; }
            return (MapToCloudMetadata(file), permissionId);
        }

        private static async Task<Google.Apis.Drive.v3.Data.File> FindPracticeFileByRequestAsync(DriveService drive, string requestKey)
        {
            var list = drive.Files.List();
            list.Q = "appProperties has { key='" + PracticeRequestKeyProperty + "' and value='" + requestKey + "' } and trashed = false";
            list.Spaces = "drive";
            list.Fields = "nextPageToken,files(" + PracticeFileFields + ",appProperties)";
            list.PageSize = 10;
            var page = await DriveRetry.ExecuteAsync(list, "files.list", read: true);
            var found = page.Files;
            if (!string.IsNullOrEmpty(page.NextPageToken) || (found?.Count ?? 0) > 1)
                throw new InvalidOperationException("Có nhiều tệp cùng mã yêu cầu; cần đối soát trước khi tiếp tục.");
            if (found == null || found.Count == 0)
                return null;
            var candidate = found.Single();
            if (!IsPrivatePracticeFile(candidate) || candidate.AppProperties == null ||
                !candidate.AppProperties.TryGetValue(PracticeRequestKeyProperty, out string markedKey) ||
                !string.Equals(markedKey, requestKey, StringComparison.Ordinal))
                throw new InvalidOperationException("Không thể xác minh tệp theo mã yêu cầu.");
            // Never automatically delete a potentially edited duplicate. For lost replies, the
            // persisted request key lets the successor recover the one marked owner-controlled item.
            return candidate;
        }

        private const string WriterRecoveryFields = "id,mimeType,ownedByMe,writersCanShare,driveId,trashed,appProperties,contentRestrictions(readOnly,ownerRestricted)";

        private static string WriterRecoveryMime(WorkspaceAppType type)
        {
            switch (type)
            {
                case WorkspaceAppType.GoogleDocs: return "application/vnd.google-apps.document";
                case WorkspaceAppType.GoogleSheets: return "application/vnd.google-apps.spreadsheet";
                case WorkspaceAppType.GoogleSlides: return "application/vnd.google-apps.presentation";
                default: throw new InvalidOperationException("Loại tệp khôi phục quyền không hợp lệ.");
            }
        }

        private static bool IsWriterRecoveryFile(Google.Apis.Drive.v3.Data.File file, string expectedId,
            string requestKey, WorkspaceAppType appType) => file != null && IsDriveId(file.Id) &&
            (expectedId == null || file.Id == expectedId) && file.OwnedByMe == true && string.IsNullOrEmpty(file.DriveId) &&
            file.Trashed == false && file.MimeType == WriterRecoveryMime(appType) &&
            (requestKey == null || (file.AppProperties != null &&
                file.AppProperties.TryGetValue(PracticeRequestKeyProperty, out string marker) && marker == requestKey));

        private static async Task<Google.Apis.Drive.v3.Data.File> ReadWriterRecoveryFileAsync(DriveService drive,
            string requestKey, string knownFileId, WorkspaceAppType appType, CancellationToken token)
        {
            if (requestKey != null && (!IsDriveId(requestKey) || requestKey.Length > 64) ||
                knownFileId != null && !IsDriveId(knownFileId) || requestKey == null && knownFileId == null)
                throw new InvalidOperationException("Mã khôi phục quyền không hợp lệ.");
            Google.Apis.Drive.v3.Data.File file;
            if (knownFileId == null)
            {
                // Exact private application marker only. Multiple matches require adjudication;
                // never delete, reparent or choose an arbitrary potentially edited duplicate.
                var list = drive.Files.List();
                list.Q = "appProperties has { key='" + PracticeRequestKeyProperty + "' and value='" + requestKey + "' } and trashed = false";
                list.Spaces = "drive";
                list.Fields = "nextPageToken,files(" + WriterRecoveryFields + ")";
                list.PageSize = 10;
                var page = await DriveRetry.ExecuteAsync(list, "files.list", read: true, cancellationToken: token);
                if (!string.IsNullOrEmpty(page.NextPageToken) || (page.Files?.Count ?? 0) > 1)
                    throw new InvalidOperationException("Nhiều tệp cùng mã khôi phục; cần đối soát.");
                file = page.Files?.SingleOrDefault();
            }
            else
            {
                var get = drive.Files.Get(knownFileId);
                get.Fields = WriterRecoveryFields;
                try { file = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token); }
                catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound) { return null; }
            }
            if (file == null) return null;
            if (!IsWriterRecoveryFile(file, knownFileId, requestKey, appType))
                throw new InvalidOperationException("Không xác minh được tệp khôi phục do hệ thống sở hữu.");
            return file;
        }

        public async Task<string> ResolveWriterIntentFileAsync(string requestKey, string knownFileId, WorkspaceAppType appType,
            CancellationToken token)
        {
            var file = await ReadWriterRecoveryFileAsync(_getPracticeDrive(), requestKey, knownFileId, appType, token);
            return file?.Id;
        }

        public async Task<bool> ContainWriterIntentAsync(string requestKey, string fileId, WorkspaceAppType appType,
            string knownPermissionId, string studentEmailHash, bool preserveSubmittedReader, CancellationToken token)
        {
            var drive = _getPracticeDrive();
            // Fresh exact proof after the SQL cross-reference check. A shared drive, wrong MIME,
            // unrelated object or missing marker can never be mutated by journal recovery.
            var file = await ReadWriterRecoveryFileAsync(drive, requestKey, fileId, appType, token);
            if (file == null) throw new InvalidOperationException("Tệp khôi phục chưa được quan sát.");
            var effective = await ListPracticePermissionsAsync(drive, fileId, token: token);
            var direct = DirectPracticePermissions(effective);
            if (!IsOwnerOnly(direct.Where(p => p.Role == "owner").ToList()))
                throw new InvalidOperationException("Không xác minh được chủ sở hữu tệp khôi phục.");

            string namedId = knownPermissionId != null &&
                knownPermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal)
                ? NamedStudentPermissionId(knownPermissionId) : null;
            var links = direct.Where(p => p.Type == "anyone").ToList();
            var knownStudents = direct.Where(p => p.Type == "user" && p.Role != "owner" &&
                ((!string.IsNullOrWhiteSpace(namedId) && p.Id == namedId &&
                    (studentEmailHash == null || PracticeWriterIntentJournal.IdentityHash(p.EmailAddress) == studentEmailHash)) ||
                 (studentEmailHash != null && PracticeWriterIntentJournal.IdentityHash(p.EmailAddress) == studentEmailHash))).ToList();
            bool ambiguousStudent = knownStudents.Count > 1;
            if (ambiguousStudent) knownStudents.Clear(); // still contain owner/public; don't select a named grant
            bool changed = false;
            Exception failed = null;
            async Task ContainAsync(Func<Task> action)
            {
                try { await action(); changed = true; }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    if (failed == null) failed = ex;
                }
            }
            // Contain only known direct roles and owner content. Even when an unexpected
            // inherited/unknown writer prevents proof, still try to remove known public writer.
            if (!HasOwnerReadOnlyRestriction(file) || file.WritersCanShare != false)
                await ContainAsync(async () =>
                {
                    var change = drive.Files.Update(new Google.Apis.Drive.v3.Data.File
                    {
                        WritersCanShare = false,
                        ContentRestrictions = new[] { new ContentRestriction { ReadOnly__ = true, OwnerRestricted = true } }
                    }, fileId);
                    change.Fields = "id";
                    await DriveRetry.ExecuteAsync(change, "files.update", cancellationToken: token);
                });
            foreach (var link in links)
            {
                if (!preserveSubmittedReader)
                    await ContainAsync(() => DeletePracticePermissionAsync(drive, fileId, link.Id));
                else if (!IsDirectLinkReader(link))
                    await ContainAsync(async () => await DriveRetry.ExecuteAsync(
                        drive.Permissions.Update(new Permission { Role = "reader", AllowFileDiscovery = false }, fileId, link.Id),
                        "permissions.update", cancellationToken: token));
            }
            foreach (var student in knownStudents)
            {
                if (student.Role == "reader") continue; // never remove legitimate read-only access
                if (links.Count > 0 || knownPermissionId != null && UsesLinkPermission(knownPermissionId))
                    await ContainAsync(() => DeletePracticePermissionAsync(drive, fileId, student.Id));
                else
                    await ContainAsync(async () => await DriveRetry.ExecuteAsync(
                        drive.Permissions.Update(new Permission { Role = "reader" }, fileId, student.Id),
                        "permissions.update", cancellationToken: token));
            }
            if (failed != null) throw failed;
            if (ambiguousStudent) throw new InvalidOperationException("Nhiều quyền học sinh; cần đối soát.");
            var readback = await ReadWriterRecoveryFileAsync(drive, requestKey, fileId, appType, token);
            if (readback == null || !HasOwnerReadOnlyRestriction(readback) || readback.WritersCanShare != false)
                throw new InvalidOperationException("Chưa xác minh được khóa nội dung khi khôi phục quyền.");
            var verified = await ListPracticePermissionsAsync(drive, fileId, token: token);
            RequireEffectiveReaders(verified, sharedDrive: false, requireLink: false, allowLink: preserveSubmittedReader);
            // No new public reader is created by orphan recovery; normal authorized submission
            // publication is re-armed if a bound submitted target still needs one.
            return changed || preserveSubmittedReader && DirectPracticePermissions(verified).Count(IsDirectLinkReader) != 1;
        }

        public Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail) =>
            LoadMetricsDriveErrors.Observe(OpenPracticeFileCoreAsync(cloudFileId, permissionId, studentEmail));

        private async Task<string> OpenPracticeFileCoreAsync(string cloudFileId, string permissionId, string studentEmail)
        {
            if (string.IsNullOrEmpty(permissionId) ||
                !permissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal) ||
                permissionId.Length <= StudentPractice.PrivatePermissionPrefix.Length)
                throw new InvalidOperationException("Tệp thực hành chưa được chuyển sang vùng lưu trữ do hệ thống quản lý.");

            var drive = _getPracticeDrive();
            var get = drive.Files.Get(cloudFileId);
            get.Fields = "id,ownedByMe,writersCanShare,driveId,contentRestrictions(readOnly)";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (!IsPrivatePracticeFile(file))
                throw new InvalidOperationException("Không thể xác minh quyền sở hữu tệp thực hành.");

            var effective = await ListPracticePermissionsAsync(drive, cloudFileId);
            if (effective.Any(HasUnsafeInheritedRole))
                throw new InvalidOperationException("Tệp có quyền chỉnh sửa kế thừa; không thể mở quyền sửa an toàn.");
            var permissions = DirectPracticePermissions(effective);
            var grants = permissions.Where(p => p.Role != "owner").ToList();
            var studentId = NamedStudentPermissionId(permissionId);
            var student = grants.SingleOrDefault(p => p.Type == "user" && p.Id == studentId);
            // A previous named-grant create reply may have been lost. Recover only the unique
            // direct grant whose verified student email matches; never adopt unrelated identities.
            if (student == null && UsesLinkPermission(permissionId) && !string.IsNullOrWhiteSpace(studentEmail))
                student = grants.SingleOrDefault(p => p.Type == "user" &&
                    string.Equals(p.EmailAddress, studentEmail, StringComparison.OrdinalIgnoreCase));
            var link = grants.SingleOrDefault(p => p.Type == "anyone");
            if (!IsOwnerOnly(permissions.Where(p => p.Role == "owner").ToList()) ||
                (link != null && (!UsesLinkPermission(permissionId) || link.AllowFileDiscovery != false || link.Role != "writer")) ||
                grants.Any(p => p != student && p != link))
            {
                throw new InvalidOperationException("Tệp thực hành có quyền chia sẻ không hợp lệ.");
            }

            try
            {
                if (file.ContentRestrictions?.Any(restriction => restriction.ReadOnly__ == true) == true)
                {
                    var clear = drive.Files.Update(new Google.Apis.Drive.v3.Data.File
                    {
                        ContentRestrictions = new[] { new ContentRestriction { ReadOnly__ = false } }
                    }, cloudFileId);
                    clear.Fields = "id";
                    await DriveRetry.ExecuteAsync(clear, "files.update", writerGrant: true);
                }

                return await OpenPracticeGrantsAsync(drive, cloudFileId, student, link, studentEmail);
            }
            catch (WriterWindowClosedException)
            {
                // No new enabling request after cutoff. Preserve the known marker so the
                // already-issued/known direct grants can be contained by the closure worker.
                return UsesLinkPermission(permissionId) ? StudentPractice.LinkPermissionPrefix + student?.Id : permissionId;
            }
        }

        private static bool UsesLinkPermission(string permissionId) =>
            permissionId.StartsWith(StudentPractice.LinkPermissionPrefix, StringComparison.Ordinal);

        private static string NamedStudentPermissionId(string permissionId) =>
            permissionId.Substring(UsesLinkPermission(permissionId)
                ? StudentPractice.LinkPermissionPrefix.Length
                : StudentPractice.PrivatePermissionPrefix.Length);

        private static async Task<string> OpenPracticeGrantsAsync(DriveService drive, string fileId, Permission student,
            Permission link, string studentEmail)
        {
            if (student != null && (string.IsNullOrWhiteSpace(studentEmail) ||
                !string.Equals(student.EmailAddress, studentEmail, StringComparison.OrdinalIgnoreCase)))
            {
                await DeletePracticePermissionAsync(drive, fileId, student.Id);
                student = null;
            }

            string createdStudentId = null;
            try
            {
                if (student == null && !string.IsNullOrWhiteSpace(studentEmail))
                {
                    var namedGrant = drive.Permissions.Create(new Permission
                    {
                        Type = "user",
                        Role = "writer",
                        EmailAddress = studentEmail
                    }, fileId);
                    namedGrant.SendNotificationEmail = false;
                    namedGrant.Fields = "id";
                    student = await DriveRetry.ExecuteAsync(namedGrant, "permissions.create", writerGrant: true);
                    createdStudentId = student?.Id;
                    if (string.IsNullOrWhiteSpace(createdStudentId))
                        throw new InvalidOperationException("Không lưu được quyền chỉnh sửa tệp thực hành.");
                }
                else if (student != null && student.Role != "writer")
                {
                    await DriveRetry.ExecuteAsync(drive.Permissions.Update(new Permission { Role = "writer" }, fileId, student.Id),
                        "permissions.update", writerGrant: true);
                }

                string marker = StudentPractice.LinkPermissionPrefix + student?.Id;
                if (marker.Length > 64)
                    throw new InvalidOperationException("Không lưu được quyền chỉnh sửa tệp thực hành.");

                if (link == null)
                {
                    await DriveRetry.ExecuteAsync(drive.Permissions.Create(new Permission
                    {
                        Type = "anyone",
                        Role = "writer",
                        AllowFileDiscovery = false
                    }, fileId), "permissions.create", writerGrant: true);
                }
                return marker;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(createdStudentId))
                {
                    try { await DeletePracticePermissionAsync(drive, fileId, createdStudentId); }
                    catch (Exception cleanup) when (DriveBusyException.IsBusy(ex))
                    {
                        System.Diagnostics.Trace.TraceWarning("Drive cleanup failed: operation=permissions.delete; exception={0}", cleanup.GetType().Name);
                    }
                }
                throw;
            }
        }

        private static string PrivateParent(string parentFolderId)
        {
            if (string.IsNullOrWhiteSpace(parentFolderId)) return "root";
            if (!Regex.IsMatch(parentFolderId, @"\A[A-Za-z0-9_-]+\z"))
            {
                throw new InvalidOperationException("Mã thư mục lưu trữ không hợp lệ.");
            }
            return parentFolderId;
        }

        public async Task<string> CreatePracticeFolderAsync(string parentFolderId, string name)
        {
            var drive = _getPracticeDrive();
            var create = drive.Files.Create(new Google.Apis.Drive.v3.Data.File
            {
                Name = name,
                MimeType = "application/vnd.google-apps.folder",
                Parents = new[] { PrivateParent(parentFolderId) },
                WritersCanShare = false
            });
            create.IgnoreDefaultVisibility = true;
            create.Fields = "id,ownedByMe,writersCanShare,driveId";
            var folder = await DriveRetry.ExecuteAsync(create, "files.createFolder");
            if (!IsPrivatePracticeFile(folder))
            {
                await DriveRetry.ExecuteAsync(drive.Files.Delete(folder.Id), "files.delete");
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của thư mục lưu trữ.");
            }
            return folder.Id;
        }

        private const string DrawingRequestProperty = "itexamDrawingUpload";
        private const string DrawingHashProperty = "itexamDrawingSha256";
        private const string DrawingStagingFields = "id,mimeType,ownedByMe,writersCanShare,driveId,trashed,size,sha256Checksum,parents,appProperties";

        public async Task<string> AllocateDrawingImageIdAsync(CancellationToken token)
        {
            var drive = _getPracticeDrive();
            var request = drive.Files.GenerateIds();
            request.Count = 1;
            var response = await DriveRetry.ExecuteAsync(request, "files.generateIds", read: true, cancellationToken: token);
            if (response.Ids == null || response.Ids.Count != 1 || !IsDriveId(response.Ids[0]) || response.Ids[0].Length > 128)
                throw new InvalidOperationException("Không thể cấp mã lưu ảnh sơ đồ.");
            return response.Ids[0];
        }

        public async Task<string> GetVerifiedDrawingParentAsync(string fileId, Guid requestId, string sha256, CancellationToken token)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = DrawingStagingFields;
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
            if (!IsVerifiedStagedDrawing(file, fileId, requestId, sha256, null) || file.Parents?.Count != 1 || !IsDriveId(file.Parents[0]) ||
                !IsOwnerOnly(await ListPracticePermissionsAsync(drive, fileId, token: token)))
                throw new InvalidOperationException("Không thể xác minh thư mục ảnh trước đó.");
            return file.Parents[0];
        }

        private static async Task VerifyDrawingDestinationAsync(DriveService drive, string folderId, CancellationToken token)
        {
            if (!IsDriveId(folderId))
                throw new InvalidOperationException("Không thể xác minh thư mục lưu ảnh.");
            var get = drive.Files.Get(folderId);
            get.Fields = "id,mimeType,ownedByMe,writersCanShare,driveId,trashed";
            var folder = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
            if (folder.Id != folderId || folder.MimeType != "application/vnd.google-apps.folder" ||
                folder.Trashed != false || !IsPrivatePracticeFile(folder) ||
                !IsOwnerOnly(await ListPracticePermissionsAsync(drive, folderId, token: token)))
                throw new InvalidOperationException("Thư mục lưu ảnh không riêng tư.");
        }

        public async Task StoreDrawingImageOnceAsync(string fileId, Guid requestId, string folderId, string fileName,
            string sha256, byte[] content, CancellationToken token)
        {
            if (!IsDriveId(fileId) || requestId == Guid.Empty || !Regex.IsMatch(sha256 ?? "", @"\A[0-9a-f]{64}\z"))
                throw new InvalidOperationException("Mã ảnh sơ đồ không hợp lệ.");
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = DrawingStagingFields;
            Google.Apis.Drive.v3.Data.File metadata = null;
            try { metadata = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token); }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound) { }

            if (metadata == null)
            {
                // Do not create private student material in a folder whose inherited/effective
                // ACL could expose it even before we have a chance to verify the new file.
                await VerifyDrawingDestinationAsync(drive, folderId, token);
                try
                {
                    using (var linked = DriveMutationLease.Link(token))
                    using (var stream = new MemoryStream(content, writable: false))
                    {
                        var create = drive.Files.Create(new Google.Apis.Drive.v3.Data.File
                        {
                            Id = fileId, Name = fileName, MimeType = "image/png", Parents = new[] { PrivateParent(folderId) },
                            WritersCanShare = false,
                            AppProperties = new Dictionary<string, string> {
                                [DrawingRequestProperty] = requestId.ToString("N"), [DrawingHashProperty] = sha256 }
                        }, stream, "image/png");
                        create.IgnoreDefaultVisibility = true;
                        create.Fields = DrawingStagingFields;
                        var progress = await DriveRetry.RunUploadAsync("files.createDrawing", () => create.UploadAsync(linked?.Token ?? token));
                        if (progress.Status != UploadStatus.Completed)
                            throw progress.Exception ?? new IOException("Google Drive chưa nhận đủ ảnh sơ đồ.");
                    }
                }
                catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Conflict)
                {
                    // Persisted pre-generated binary ID: a lost response/409 must be verified,
                    // never create a second image. A known existing ID is not overwritten.
                }
                metadata = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
            }

            if (!IsVerifiedStagedDrawing(metadata, fileId, requestId, sha256, content.LongLength) ||
                metadata.Parents == null || !metadata.Parents.Contains(folderId) ||
                !IsOwnerOnly(await ListPracticePermissionsAsync(drive, fileId, token: token)))
                throw new InvalidOperationException("Không xác minh được ảnh sơ đồ riêng tư đã lưu.");
        }

        private static bool IsVerifiedStagedDrawing(Google.Apis.Drive.v3.Data.File metadata, string fileId, Guid requestId,
            string sha256, long? length)
        {
            return metadata != null && metadata.Id == fileId && metadata.Trashed == false && metadata.MimeType == "image/png" &&
                IsPrivatePracticeFile(metadata) && metadata.AppProperties != null &&
                metadata.AppProperties.TryGetValue(DrawingRequestProperty, out string marker) && marker == requestId.ToString("N") &&
                metadata.AppProperties.TryGetValue(DrawingHashProperty, out string hash) && hash == sha256 &&
                (!length.HasValue || metadata.Size == length) &&
                string.Equals(metadata.Sha256Checksum, sha256, StringComparison.OrdinalIgnoreCase);
        }

        public async Task DeleteStagedDrawingAsync(string fileId, Guid requestId, string sha256, CancellationToken token)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = DrawingStagingFields;
            try
            {
                var metadata = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
                if (!IsVerifiedStagedDrawing(metadata, fileId, requestId, sha256, null) ||
                    !IsOwnerOnly(await ListPracticePermissionsAsync(drive, fileId, token: token)))
                    throw new InvalidOperationException("Không xóa ảnh sơ đồ chưa xác minh quyền sở hữu.");
                await DriveRetry.ExecuteAsync(drive.Files.Delete(fileId), "files.delete", cancellationToken: token);
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound) { }
        }

        /// <summary>
        /// Ghi ảnh PNG vào tệp riêng tư của tài khoản lưu trữ (không chia sẻ cho ai); chỉ trả về khi Drive đã nhận đủ nội dung.
        /// </summary>
        public async Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content)
        {
            var drive = _getPracticeDrive();
            const string fields = "id,ownedByMe,writersCanShare,driveId";
            if (!string.IsNullOrWhiteSpace(existingFileId))
            {
                await EnsurePrivateItemAsync(drive, existingFileId);
                await DriveRetry.RunUploadAsync("files.updateImage", async () =>
                {
                    using (var stream = new MemoryStream(content, false))
                    {
                        var update = drive.Files.Update(new Google.Apis.Drive.v3.Data.File(), existingFileId, stream, "image/png");
                        update.Fields = fields;
                        var progress = await update.UploadAsync();
                        if (progress.Status != UploadStatus.Completed)
                            throw progress.Exception ?? new IOException("Google Drive chưa nhận đủ ảnh sơ đồ.");
                    }
                    return true;
                });
                return existingFileId;
            }

            var created = await DriveRetry.RunUploadAsync("files.createImage", async () =>
            {
                using (var stream = new MemoryStream(content, false))
                {
                    var create = drive.Files.Create(new Google.Apis.Drive.v3.Data.File
                    {
                        Name = fileName,
                        MimeType = "image/png",
                        Parents = new[] { PrivateParent(parentFolderId) },
                        WritersCanShare = false
                    }, stream, "image/png");
                    create.IgnoreDefaultVisibility = true;
                    create.Fields = fields;
                    var progress = await create.UploadAsync();
                    if (progress.Status != UploadStatus.Completed)
                        throw progress.Exception ?? new IOException("Google Drive chưa nhận đủ ảnh sơ đồ.");
                    return create.ResponseBody;
                }
            });

            if (!IsPrivatePracticeFile(created) || !IsOwnerOnly(await ListDirectPracticePermissionsAsync(drive, created.Id)))
            {
                await drive.Files.Delete(created.Id).ExecuteAsync();
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của ảnh sơ đồ.");
            }
            return created.Id;
        }

        public Task<byte[]> DownloadPrivateImageAsync(string fileId) => DownloadPrivateImageAsync(fileId, CancellationToken.None);

        internal async Task<byte[]> DownloadPrivateImageAsync(string fileId, CancellationToken token)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = "ownedByMe,driveId,mimeType";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true, cancellationToken: token);
            if (file.OwnedByMe != true || !string.IsNullOrEmpty(file.DriveId) || file.MimeType != "image/png")
                throw new InvalidOperationException("Không thể xác minh tệp ảnh sơ đồ.");

            var req = drive.Files.Get(fileId);
            using (var buffer = await DriveRetry.DownloadAsync("files.downloadImage", req.MediaDownloader, req.DownloadAsync,
                "Không tải được ảnh sơ đồ từ Google Drive.", token))
                return buffer.ToArray();
        }

        public async Task<string> SaveInstructionPdfAsync(string folderId, string pdfName, byte[] bytes, string sourceMimeType, string conversionMimeType)
        {
            var drive = _getPracticeDrive();
            await EnsurePrivateItemAsync(drive, folderId);
            using (var source = new MemoryStream(bytes, false))
            {
                if (conversionMimeType == null)
                    return await UploadPrivateResourceAsync(drive, folderId, pdfName, source, sourceMimeType, sourceMimeType);

                string temporaryId = await UploadPrivateResourceAsync(drive, folderId, Path.GetFileNameWithoutExtension(pdfName),
                    source, sourceMimeType, conversionMimeType);
                try
                {
                    using (var pdf = await ExportFileAsync(drive, temporaryId, PracticeInstructionUpload.PdfMimeType, CancellationToken.None))
                    {
                        return await UploadPrivateResourceAsync(drive, folderId, pdfName, pdf,
                            PracticeInstructionUpload.PdfMimeType, PracticeInstructionUpload.PdfMimeType);
                    }
                }
                catch (Exception ex) when (IsDriveExportSizeLimit(ex))
                {
                    throw new PracticeInstructionExportTooLargeException(ex);
                }
                finally
                {
                    await PracticeInstructionFileChanges.DeleteAsync(temporaryId, DeletePrivateItemAsync);
                }
            }
        }

        private static bool IsDriveExportSizeLimit(Exception ex)
        {
            var driveError = ex as Google.GoogleApiException ?? ex.InnerException as Google.GoogleApiException;
            return driveError?.Error?.Errors?.Any(e => e.Reason == "exportSizeLimitExceeded") == true;
        }

        public async Task<string> SaveTemplateAsync(string folderId, string name, byte[] bytes, string sourceMimeType, string conversionMimeType)
        {
            var drive = _getPracticeDrive();
            await EnsurePrivateItemAsync(drive, folderId);
            using (var source = new MemoryStream(bytes, false))
                return await UploadPrivateResourceAsync(drive, folderId, name, source, sourceMimeType, conversionMimeType);
        }

        private static async Task<string> UploadPrivateResourceAsync(DriveService drive, string folderId, string name, Stream source,
            string sourceMimeType, string driveMimeType)
        {
            var upload = drive.Files.Create(new Google.Apis.Drive.v3.Data.File
            {
                Name = name,
                MimeType = driveMimeType,
                Parents = new[] { PrivateParent(folderId) },
                WritersCanShare = false
            }, source, sourceMimeType);
            upload.IgnoreDefaultVisibility = true;
            upload.Fields = "id,mimeType,ownedByMe,writersCanShare,driveId";

            var progress = await upload.UploadAsync();
            if (progress.Status != UploadStatus.Completed)
                throw new IOException("Google Drive chưa nhận đủ tệp thực hành.", progress.Exception);

            var created = upload.ResponseBody;
            if (string.IsNullOrWhiteSpace(created?.Id)) throw new IOException("Google Drive không trả về mã tệp thực hành.");
            try
            {
                if (created.MimeType != driveMimeType || !IsPrivatePracticeFile(created) ||
                    !IsOwnerOnly(await ListDirectPracticePermissionsAsync(drive, created.Id)))
                    throw new InvalidOperationException("Không thể xác minh định dạng hoặc quyền riêng tư của tệp thực hành.");
                return created.Id;
            }
            catch
            {
                await PracticeInstructionFileChanges.DeleteAsync(created.Id, id => drive.Files.Delete(id).ExecuteAsync());
                throw;
            }
        }

        public async Task<Stream> OpenInstructionPdfAsync(string fileId)
        {
            var drive = _getPracticeDrive();
            await EnsurePrivateItemAsync(drive, fileId);
            return await _instructionCache.OpenAsync(fileId, async () =>
            {
                var req = drive.Files.Get(fileId);
                using (var buffer = await DriveRetry.DownloadAsync("files.downloadInstructions", req.MediaDownloader, req.DownloadAsync,
                    "Không tải được tệp đề thực hành từ Google Drive.", CancellationToken.None))
                    return buffer.ToArray();
            });
        }

        public async Task DeletePrivateItemAsync(string fileId)
        {
            var drive = _getPracticeDrive();
            await EnsurePrivateItemAsync(drive, fileId);
            await DriveRetry.ExecuteAsync(drive.Files.Delete(fileId), "files.delete");
        }

        public async Task<string> GetPrivateItemParentAsync(string fileId)
        {
            var drive = _getPracticeDrive();
            await EnsurePrivateItemAsync(drive, fileId);
            var get = drive.Files.Get(fileId);
            get.Fields = "parents";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            return file.Parents?.FirstOrDefault();
        }

        private static async Task EnsurePrivateItemAsync(DriveService drive, string fileId)
        {
            if (string.IsNullOrWhiteSpace(fileId) || !Regex.IsMatch(fileId, @"\A[A-Za-z0-9_-]+\z"))
            {
                throw new InvalidOperationException("Mã tệp lưu trữ không hợp lệ.");
            }

            var get = drive.Files.Get(fileId);
            get.Fields = "id,ownedByMe,writersCanShare,driveId";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (!IsPrivatePracticeFile(file) || !IsOwnerOnly(await ListDirectPracticePermissionsAsync(drive, fileId)))
            {
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp lưu trữ.");
            }
        }

        private static bool IsPrivatePracticeFile(Google.Apis.Drive.v3.Data.File file)
        {
            return file.OwnedByMe == true && file.WritersCanShare == false && string.IsNullOrEmpty(file.DriveId);
        }

        private static bool IsOwnerOnly(List<Permission> permissions)
        {
            return permissions.Count == 1 && permissions[0].Role == "owner" && permissions[0].Type == "user";
        }

        private static Task<List<Permission>> ListDirectPracticePermissionsAsync(DriveService drive, string fileId,
            bool sharedDrive = false, CancellationToken token = default) =>
            ListPracticePermissionsAsync(drive, fileId, sharedDrive, token, directOnly: true);

        // The direct projection is ONLY for about-to-be-mutated grants. Never use it to prove a lock:
        // permissionDetails can include inherited-only or mixed direct/inherited grants.
        private static async Task<List<Permission>> ListPracticePermissionsAsync(DriveService drive, string fileId,
            bool sharedDrive = false, CancellationToken token = default, bool directOnly = false)
        {
            var list = drive.Permissions.List(fileId);
            if (sharedDrive)
                list.SupportsAllDrives = true;
            list.Fields = "nextPageToken,permissions(id,type,role,emailAddress,allowFileDiscovery,permissionDetails(inherited,role))";
            var permissions = new List<Permission>();
            do
            {
                var page = await DriveRetry.ExecuteAsync(list, "permissions.list", read: true, cancellationToken: token);
                if (page.Permissions != null)
                {
                    permissions.AddRange(page.Permissions);
                }
                list.PageToken = page.NextPageToken;
            } while (!string.IsNullOrEmpty(list.PageToken));
            return directOnly ? DirectPracticePermissions(permissions) : permissions;
        }

        private static List<Permission> DirectPracticePermissions(IEnumerable<Permission> permissions)
        {
            var result = new List<Permission>();
            foreach (var permission in permissions)
            {
                var details = permission.PermissionDetails;
                if (details?.Count > 0)
                {
                    var direct = details.Where(d => d.Inherited == false).ToList();
                    if (direct.Count == 0)
                        continue;
                    if (direct.Count != details.Count && direct.All(d => !string.IsNullOrEmpty(d.Role)))
                    {
                        // Preserve the effective top-level role for verification, and project a
                        // new object for mutations. Fields here match the permissions.list mask.
                        result.Add(new Permission
                        {
                            Id = permission.Id, Type = permission.Type, EmailAddress = permission.EmailAddress,
                            AllowFileDiscovery = permission.AllowFileDiscovery,
                            Role = direct.OrderBy(d => Array.IndexOf(DriveRolesByPrivilege, d.Role)).First().Role,
                            PermissionDetails = direct
                        });
                        continue;
                    }
                }
                result.Add(permission);
            }
            return result;
        }

        private static bool EffectiveReader(Permission permission) =>
            permission?.Role == "reader" && (permission.Type == "anyone" || permission.Type == "user" ||
                permission.Type == "group" || permission.Type == "domain") &&
            (permission.PermissionDetails == null ||
             permission.PermissionDetails.All(detail => detail.Role == "reader"));

        private static bool EffectiveOwner(Permission permission) =>
            permission?.Type == "user" && permission.Role == "owner" &&
            (permission.PermissionDetails == null ||
             permission.PermissionDetails.All(detail => detail.Role == "owner"));

        private static bool IsDirectGrant(Permission permission) =>
            permission.PermissionDetails == null || permission.PermissionDetails.Count == 0 ||
            permission.PermissionDetails.Any(detail => detail.Inherited == false);

        private static bool HasUnsafeInheritedRole(Permission p) =>
            !EffectiveOwner(p) && (p.PermissionDetails?.Any(d => d.Inherited == true && d.Role != "reader") == true ||
                (!IsDirectGrant(p) && !EffectiveReader(p)));

        private static bool HasOwnerReadOnlyRestriction(Google.Apis.Drive.v3.Data.File file) =>
            file.ContentRestrictions?.Any(r => r.ReadOnly__ == true && r.OwnerRestricted == true) == true;

        private static void RequireEffectiveReaders(List<Permission> permissions, bool sharedDrive,
            bool requireLink, bool allowLink)
        {
            var owners = permissions.Where(EffectiveOwner).ToList();
            var grants = permissions.Where(p => !EffectiveOwner(p)).ToList();
            var links = grants.Where(p => p.Type == "anyone").ToList();
            if ((!sharedDrive && !IsOwnerOnly(owners)) ||
                grants.Any(p => !EffectiveReader(p)) ||
                links.Any(p => !allowLink || p.AllowFileDiscovery != false) ||
                (requireLink && (links.Count != 1 || !IsDirectGrant(links[0]))))
                throw new InvalidOperationException("Chưa xác minh được quyền chỉ xem thực tế của tệp thực hành.");
        }

        private static async Task VerifySubmittedViewerAsync(DriveService drive, string fileId, bool sharedDrive,
            bool requireLink, string expectedMimeType)
        {
            var get = drive.Files.Get(fileId);
            get.Fields = "ownedByMe,writersCanShare,driveId,mimeType,contentRestrictions(readOnly,ownerRestricted),isAppAuthorized";
            if (sharedDrive)
                get.SupportsAllDrives = true;
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (file.MimeType != expectedMimeType || !HasOwnerReadOnlyRestriction(file) ||
                (sharedDrive ? string.IsNullOrEmpty(file.DriveId) || file.IsAppAuthorized != true : !IsPrivatePracticeFile(file)))
                throw new InvalidOperationException("Chưa xác minh được khóa nội dung của tệp thực hành.");
            RequireEffectiveReaders(await ListPracticePermissionsAsync(drive, fileId, sharedDrive),
                sharedDrive, requireLink, allowLink: true);
        }

        private static readonly string[] DriveRolesByPrivilege =
            { "owner", "organizer", "fileOrganizer", "writer", "commenter", "reader" };

        public async Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType,
            bool allowPrivateDrawing = false)
        {
            if (string.IsNullOrWhiteSpace(fileId))
                throw new ArgumentException(nameof(fileId));

            string mimeType;
            switch (appType)
            {
                case WorkspaceAppType.GoogleDocs: mimeType = "application/vnd.google-apps.document"; break;
                case WorkspaceAppType.GoogleSheets: mimeType = "application/vnd.google-apps.spreadsheet"; break;
                case WorkspaceAppType.GoogleSlides: mimeType = "application/vnd.google-apps.presentation"; break;
                case WorkspaceAppType.DrawIO: mimeType = "image/png"; break;
                default: throw new InvalidOperationException("Định dạng bài thực hành không được hỗ trợ.");
            }

            bool managed = appType != WorkspaceAppType.DrawIO && !string.IsNullOrEmpty(permissionId) &&
                permissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal);
            bool legacy = !managed && appType != WorkspaceAppType.DrawIO;
            var drive = legacy ? _getLegacyPracticeDrive() : _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = "ownedByMe,writersCanShare,driveId,mimeType,contentRestrictions(readOnly,ownerRestricted)";
            if (legacy)
            {
                get.SupportsAllDrives = true;
                get.Fields += ",isAppAuthorized,capabilities(canModifyOwnerContentRestriction)";
            }
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            bool sharedDrive = !string.IsNullOrEmpty(file.DriveId);
            if (file.MimeType != mimeType || (sharedDrive ? !legacy || file.IsAppAuthorized != true : file.OwnedByMe != true))
                throw new InvalidOperationException("Không thể xác minh tệp thực hành do hệ thống sở hữu.");

            var effectiveBefore = await ListPracticePermissionsAsync(drive, fileId, sharedDrive);
            var permissions = DirectPracticePermissions(effectiveBefore);
            var owners = permissions.Where(p => p.Role == "owner").ToList();
            var grants = permissions.Where(p => p.Role != "owner").ToList();
            var link = grants.SingleOrDefault(p => p.Type == "anyone");
            string studentId = managed ? NamedStudentPermissionId(permissionId) : null;
            var student = grants.FirstOrDefault(p => p.Type == "user" && p.Id == studentId && !string.IsNullOrEmpty(studentId));
            if (!sharedDrive && !IsOwnerOnly(owners))
                throw new InvalidOperationException("Không thể xác minh chủ sở hữu tệp thực hành.");

            // Unexpected/inherited privilege bars publication, but must not cause us to abandon
            // containment of known direct grants. Never edit unknown grants or parent permissions.
            bool unsafeBefore = grants.Any(p => p != link && p != student && p.Role != "reader") ||
                effectiveBefore.Any(HasUnsafeInheritedRole);
            Exception containmentFailure = null;
            async Task ContainAsync(Func<Task> action)
            {
                try { await action(); }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    if (containmentFailure == null) containmentFailure = ex;
                }
            }

            bool locked = HasOwnerReadOnlyRestriction(file);
            if (sharedDrive && !locked && file.Capabilities?.CanModifyOwnerContentRestriction != true)
                unsafeBefore = true;
            else if ((!sharedDrive && file.WritersCanShare != false) || !locked)
                await ContainAsync(async () =>
                {
                    var updateFile = drive.Files.Update(new Google.Apis.Drive.v3.Data.File
                    {
                        WritersCanShare = sharedDrive ? (bool?)null : false,
                        ContentRestrictions = locked ? null : new[] { new ContentRestriction { ReadOnly__ = true, OwnerRestricted = true } }
                    }, fileId);
                    if (sharedDrive) updateFile.SupportsAllDrives = true;
                    updateFile.Fields = "id";
                    await DriveRetry.ExecuteAsync(updateFile, "files.update");
                });

            // Downgrade a known direct public writer first, even if another grant cannot be
            // repaired. If a direct grant has inherited elevated privilege, update only its
            // direct grant; the final raw ACL readback still rejects inherited writers.
            if (link != null && !IsDirectLinkReader(link))
                await ContainAsync(async () =>
                {
                    var update = drive.Permissions.Update(new Permission { Role = "reader", AllowFileDiscovery = false }, fileId, link.Id);
                    if (sharedDrive) update.SupportsAllDrives = true;
                    await DriveRetry.ExecuteAsync(update, "permissions.update");
                });

            if (student != null && UsesLinkPermission(permissionId))
                await ContainAsync(() => DeletePracticePermissionAsync(drive, fileId, student.Id));
            else if (student != null && student.Role != "reader")
                await ContainAsync(async () => await DriveRetry.ExecuteAsync(
                    drive.Permissions.Update(new Permission { Role = "reader" }, fileId, student.Id), "permissions.update"));

            if (link == null && !unsafeBefore && containmentFailure == null)
            {
                try
                {
                    var create = drive.Permissions.Create(new Permission { Type = "anyone", Role = "reader", AllowFileDiscovery = false }, fileId);
                    if (sharedDrive) create.SupportsAllDrives = true;
                    // Explicit closure intents may lose scope while waiting on Drive. Recheck
                    // before expanding access, including each quota retry; known revocation
                    // and owner content containment still proceed independently.
                    await DriveRetry.ExecuteAsync(create, "permissions.create", readerPublication: true);
                }
                catch (Google.GoogleApiException ex) when (allowPrivateDrawing && appType == WorkspaceAppType.DrawIO && IsSharingDenied(ex))
                {
                    System.Diagnostics.Trace.TraceWarning("Drive link sharing denied for a submitted drawing; using the ITExam preview.");
                    await VerifySubmittedViewerAsync(drive, fileId, sharedDrive, requireLink: false, expectedMimeType: mimeType);
                    return;
                }
            }

            // No extra public reader is created when residual privilege or a failed containment
            // remains unresolved. Success still requires fresh effective readback, which also
            // reconciles an ambiguous/lost PATCH response without claiming an unsafe lock.
            await VerifySubmittedViewerAsync(drive, fileId, sharedDrive, requireLink: true, expectedMimeType: mimeType);
        }

        private static bool IsSharingDenied(Google.GoogleApiException ex) =>
            (ex.HttpStatusCode == HttpStatusCode.Forbidden || ex.HttpStatusCode == HttpStatusCode.BadRequest) &&
            ex.Error?.Errors?.Any(error => error.Reason == "domainPolicy" || error.Reason == "invalidSharingRequest" ||
                error.Reason == "sharingOutsideDomainNotAllowed") == true;

        private static bool IsDirectLinkReader(Permission grant) =>
            grant?.Type == "anyone" && grant.Role == "reader" && grant.AllowFileDiscovery == false;

        public async Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable,
            string studentEmail = null)
        {
            if (!string.IsNullOrEmpty(permissionId) && UsesLinkPermission(permissionId))
            {
                if (editable)
                    throw new InvalidOperationException("Hãy mở quyền chỉnh sửa qua phiên thực hành của học sinh.");

                await RemovePracticeLinkGrantsAsync(cloudFileId, permissionId);
                return;
            }

            if (string.IsNullOrEmpty(permissionId) || !permissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal)
                || permissionId.Length <= StudentPractice.PrivatePermissionPrefix.Length ||
                (editable && string.IsNullOrWhiteSpace(studentEmail)))
            {
                throw new InvalidOperationException("Tệp thực hành chưa được chuyển sang chế độ riêng tư.");
            }

            var drive = _getPracticeDrive();
            var get = drive.Files.Get(cloudFileId);
            get.Fields = "id,ownedByMe,writersCanShare,driveId,contentRestrictions(readOnly)";
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (!IsPrivatePracticeFile(file))
            {
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp thực hành.");
            }

            var id = permissionId.Substring(StudentPractice.PrivatePermissionPrefix.Length);
            var permissions = await ListDirectPracticePermissionsAsync(drive, cloudFileId);
            var owners = permissions.Where(p => p.Role == "owner").ToList();
            var grants = permissions.Where(p => p.Role != "owner").ToList();
            var studentGrant = grants.FirstOrDefault(p => p.Id == id && p.Type == "user");
            bool otherGrantsAreTeacherReadersOnly = grants
                .Where(p => p.Id != id)
                .All(p => p.Type == "user" && string.Equals(p.Role, "reader", StringComparison.OrdinalIgnoreCase));
            bool validGrants = editable
                ? permissions.Count == 2 && grants.Count == 1 && studentGrant != null
                : studentGrant != null && otherGrantsAreTeacherReadersOnly;
            if (!IsOwnerOnly(owners) || !validGrants)
            {
                throw new InvalidOperationException("Quyền truy cập tệp thực hành không khớp với tài khoản Google của học sinh.");
            }

            if (editable && !string.Equals(studentGrant.EmailAddress, studentEmail, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Hãy đăng nhập ITExam bằng tài khoản Google đã dùng để tạo bài thực hành này.");
            }

            if (!editable && studentGrant.Role == "reader")
            {
                RequireEffectiveReaders(await ListPracticePermissionsAsync(drive, cloudFileId),
                    sharedDrive: false, requireLink: false, allowLink: false);
                return;
            }

            if (editable && file.ContentRestrictions?.Any(restriction => restriction.ReadOnly__ == true) == true)
            {
                var clear = drive.Files.Update(new Google.Apis.Drive.v3.Data.File
                {
                    ContentRestrictions = new[] { new ContentRestriction { ReadOnly__ = false } }
                }, cloudFileId);
                clear.Fields = "id";
                await DriveRetry.ExecuteAsync(clear, "files.update");
            }

            await DriveRetry.ExecuteAsync(drive.Permissions.Update(new Permission { Role = editable ? "writer" : "reader" },
                cloudFileId, id), "permissions.update");
            if (!editable)
            {
                RequireEffectiveReaders(await ListPracticePermissionsAsync(drive, cloudFileId),
                    sharedDrive: false, requireLink: false, allowLink: false);
            }
        }

        private async Task RemovePracticeLinkGrantsAsync(string fileId, string permissionId)
        {
            var drive = _getPracticeDrive();
            var get = drive.Files.Get(fileId);
            get.Fields = "id,ownedByMe,writersCanShare,driveId";
            if (!IsPrivatePracticeFile(await DriveRetry.ExecuteAsync(get, "files.get", read: true)))
                throw new InvalidOperationException("Không thể xác minh quyền sở hữu tệp thực hành.");

            var permissions = await ListDirectPracticePermissionsAsync(drive, fileId);
            if (!IsOwnerOnly(permissions.Where(p => p.Role == "owner").ToList()))
                throw new InvalidOperationException("Không thể xác minh quyền sở hữu tệp thực hành.");

            string studentId = NamedStudentPermissionId(permissionId);
            foreach (var grant in permissions.Where(p => p.Type == "anyone" || (p.Type == "user" && p.Id == studentId)))
                await DeletePracticePermissionAsync(drive, fileId, grant.Id);

            if (permissions.Any(p => p.Role != "owner" && p.Type != "anyone" &&
                !(p.Type == "user" && (p.Role == "reader" || p.Id == studentId))))
            {
                throw new InvalidOperationException("Tệp thực hành có quyền chia sẻ không hợp lệ ngoài phạm vi chấm bài.");
            }
            RequireEffectiveReaders(await ListPracticePermissionsAsync(drive, fileId),
                sharedDrive: false, requireLink: false, allowLink: false);
        }

        public async Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId,
            string teacherEmail, DateTime? cutoffLocal = null, DateTime? expiresAtUtc = null)
        {
            if (string.IsNullOrWhiteSpace(cloudFileId) ||
                string.IsNullOrEmpty(studentPermissionId) ||
                !studentPermissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal) ||
                studentPermissionId.Length <= StudentPractice.PrivatePermissionPrefix.Length)
            {
                throw new InvalidOperationException("Tệp thực hành chưa được chuyển sang chế độ riêng tư.");
            }

            var trimmedTeacherEmail = (teacherEmail ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmedTeacherEmail))
            {
                throw new InvalidOperationException("Giáo viên chưa xác minh tài khoản Google để xem bài làm.");
            }

            var drive = _getPracticeDrive();
            var get = drive.Files.Get(cloudFileId);
            get.Fields = PracticeVerificationFields;
            var file = await DriveRetry.ExecuteAsync(get, "files.get", read: true);
            if (!IsPrivatePracticeFile(file))
            {
                throw new InvalidOperationException("Không thể xác minh quyền riêng tư của tệp thực hành.");
            }

            if (cutoffLocal.HasValue)
            {
                var verification = await VerifyPracticeRevisionsAsync(drive, cloudFileId, file, cutoffLocal.Value);
                if (verification.Error != null)
                {
                    throw new InvalidOperationException(verification.Error);
                }
            }

            var (grants, studentGrant) = await GetLockedPracticePermissionsAsync(drive, cloudFileId, studentPermissionId);
            if (grants.Any(IsDirectLinkReader))
            {
                if (!HasOwnerReadOnlyRestriction(file))
                    throw new InvalidOperationException("Chưa xác minh được khóa nội dung của tệp thực hành.");
                return null;
            }

            if (string.Equals(studentGrant?.EmailAddress, trimmedTeacherEmail, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            DateTimeOffset? expirationOffset = expiresAtUtc.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(expiresAtUtc.Value, DateTimeKind.Utc))
                : (DateTimeOffset?)null;

            var existingTeacherGrant = grants.FirstOrDefault(p =>
                p != studentGrant &&
                p.Type == "user" &&
                string.Equals(p.Role, "reader", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.EmailAddress, trimmedTeacherEmail, StringComparison.OrdinalIgnoreCase));
            if (existingTeacherGrant != null && !string.IsNullOrWhiteSpace(existingTeacherGrant.Id))
            {
                if (expirationOffset.HasValue)
                {
                    var update = drive.Permissions.Update(new Permission
                    {
                        Role = "reader",
                        ExpirationTimeDateTimeOffset = expirationOffset
                    }, cloudFileId, existingTeacherGrant.Id);
                    update.Fields = "id";
                    await DriveRetry.ExecuteAsync(update, "permissions.update");
                }

                return existingTeacherGrant.Id;
            }

            var create = drive.Permissions.Create(new Permission
            {
                Type = "user",
                Role = "reader",
                EmailAddress = trimmedTeacherEmail,
                ExpirationTimeDateTimeOffset = expirationOffset
            }, cloudFileId);
            create.SendNotificationEmail = false;
            create.Fields = "id";
            var created = await DriveRetry.ExecuteAsync(create, "permissions.create");
            if (created == null || string.IsNullOrWhiteSpace(created.Id))
            {
                throw new InvalidOperationException("Không thể cấp quyền chỉ xem tệp Google Drive cho giáo viên.");
            }

            return created.Id;
        }

        private static async Task<(List<Permission> Grants, Permission StudentGrant)> GetLockedPracticePermissionsAsync(
            DriveService drive, string cloudFileId, string studentPermissionId, CancellationToken token = default)
        {
            bool linkAccess = UsesLinkPermission(studentPermissionId);
            var studentId = NamedStudentPermissionId(studentPermissionId);
            var effective = await ListPracticePermissionsAsync(drive, cloudFileId, token: token);
            RequireEffectiveReaders(effective, sharedDrive: false, requireLink: false, allowLink: true);
            var permissions = effective.Where(IsDirectGrant).ToList();
            var owners = permissions.Where(p => p.Role == "owner").ToList();
            var grants = permissions.Where(p => p.Role != "owner").ToList();
            var studentGrant = grants.FirstOrDefault(p => p.Id == studentId && p.Type == "user");
            bool hasLinkReader = grants.Any(IsDirectLinkReader);
            if (!IsOwnerOnly(owners) || (!hasLinkReader && !linkAccess && studentGrant == null))
            {
                throw new InvalidOperationException("Quyền truy cập tệp thực hành không khớp với tài khoản Google của học sinh.");
            }

            if (studentGrant != null && (studentGrant.Role != "reader" || (linkAccess && !hasLinkReader)))
            {
                throw new InvalidOperationException("Tệp thực hành chưa được khóa quyền chỉnh sửa của học sinh.");
            }

            if (grants.Any(p => p != studentGrant && !IsDirectLinkReader(p) &&
                (p.Role != "reader" || p.Type == "anyone" || (!hasLinkReader && p.Type != "user"))))
            {
                throw new InvalidOperationException("Tệp thực hành có quyền chia sẻ không hợp lệ ngoài phạm vi chấm bài.");
            }

            return (grants, studentGrant);
        }

        public async Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId)
        {
            if (string.IsNullOrWhiteSpace(cloudFileId) || string.IsNullOrWhiteSpace(drivePermissionId))
            {
                return;
            }

            var drive = _getPracticeDrive();
            List<Permission> permissions;
            try
            {
                permissions = await ListDirectPracticePermissionsAsync(drive, cloudFileId);
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return;
            }

            if (permissions.Any(p => p.Id == drivePermissionId))
                await DeletePracticePermissionAsync(drive, cloudFileId, drivePermissionId);
        }

        private static async Task DeletePracticePermissionAsync(DriveService drive, string cloudFileId, string drivePermissionId)
        {
            try
            {
                await DriveRetry.ExecuteAsync(drive.Permissions.Delete(cloudFileId, drivePermissionId), "permissions.delete");
            }
            catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                // Quyền hoặc tệp đã bị gỡ trên Google Drive trước đó.
            }
        }

        public async Task<CloudFileMetadata> UpdateFileContentAsync(
            string cloudFileId,
            Stream newContentStream,
            string contentMimeType,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var dummyMeta = new Google.Apis.Drive.v3.Data.File();
            var updateReq = _driveService.Value.Files.Update(dummyMeta, cloudFileId, newContentStream, contentMimeType);
            updateReq.SupportsAllDrives = true;
            updateReq.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var progress = await updateReq.UploadAsync(cancellationToken);
            if (progress.Status != UploadStatus.Completed)
            {
                throw new IOException("Không thể cập nhật nội dung tệp lên Google Drive.", progress.Exception);
            }

            return MapToCloudMetadata(updateReq.ResponseBody);
        }

        public async Task<bool> RevokePermissionAsync(
            string cloudFileId,
            string permissionId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(permissionId)) return false;

            try
            {
                var delReq = _driveService.Value.Permissions.Delete(cloudFileId, permissionId);
                delReq.SupportsAllDrives = true;
                await delReq.ExecuteAsync(cancellationToken);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task SetFileReadOnlyAsync(
            string cloudFileId,
            bool isReadOnly,
            string reason = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var contentRestriction = new ContentRestriction
            {
                ReadOnly__ = isReadOnly,
                Reason = isReadOnly
                    ? (reason ?? "Bài thực hành đã đóng hoặc hết thời gian làm bài.")
                    : null
            };

            var fileUpdateData = new Google.Apis.Drive.v3.Data.File
            {
                ContentRestrictions = new List<ContentRestriction> { contentRestriction }
            };

            var request = _driveService.Value.Files.Update(fileUpdateData, cloudFileId);
            // Vá lỗi quan trọng: Bật SupportsAllDrives = true để khóa được file nằm trên Shared Drive
            request.SupportsAllDrives = true;
            request.Fields = "id";

            await request.ExecuteAsync(cancellationToken);
        }

        #region --- Các hàm phụ trợ nội bộ ---
        private static CloudFileMetadata MapToCloudMetadata(Google.Apis.Drive.v3.Data.File gFile)
        {
            string editUrl;
            string previewUrl;
            BuildEmbedUrls(gFile.Id, gFile.MimeType, gFile.WebViewLink, out editUrl, out previewUrl);

            return new CloudFileMetadata
            {
                CloudFileId = gFile.Id,
                FileName = gFile.Name,
                MimeType = gFile.MimeType,
                SizeBytes = gFile.Size,
                Checksum = gFile.Md5Checksum,
                WebViewLink = gFile.WebViewLink,
                WebContentLink = gFile.WebContentLink,
                EmbedEditUrl = editUrl,
                EmbedPreviewUrl = previewUrl
            };
        }

        private static void BuildEmbedUrls(string fileId, string mimeType, string fallbackWebViewLink, out string editUrl, out string previewUrl)
        {
            if (string.Equals(mimeType, "application/vnd.google-apps.document", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/document/d/{fileId}/edit?usp=sharing";// &rm=minimal"; //đoạn &rm=minimal sẽ ẩn thanh menu trên cùng, nhưng có thể gây lỗi hiển thị với một số tài liệu. Nên tạm thời bỏ ra.
                previewUrl = $"https://docs.google.com/document/d/{fileId}/preview";
                return;
            }

            if (string.Equals(mimeType, "application/vnd.google-apps.spreadsheet", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/spreadsheets/d/{fileId}/edit?usp=sharing";// &rm=minimal";
                previewUrl = $"https://docs.google.com/spreadsheets/d/{fileId}/preview";
                return;
            }

            if (string.Equals(mimeType, "application/vnd.google-apps.presentation", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/presentation/d/{fileId}/edit?usp=sharing";// &rm=minimal";
                previewUrl = $"https://docs.google.com/presentation/d/{fileId}/preview";
                return;
            }

            editUrl = fallbackWebViewLink ?? $"https://drive.google.com/file/d/{fileId}/view";
            previewUrl = $"https://drive.google.com/file/d/{fileId}/preview";
        }

        private static string ResolveTargetMimeType(CloudNativeDocType docType, string sourceMime, out bool isNative)
        {
            isNative = true;
            switch (docType)
            {
                case CloudNativeDocType.Document:
                    return "application/vnd.google-apps.document";
                case CloudNativeDocType.Spreadsheet:
                    return "application/vnd.google-apps.spreadsheet";
                case CloudNativeDocType.Presentation:
                    return "application/vnd.google-apps.presentation";
                case CloudNativeDocType.PDF:
                    return "application/pdf";
                case CloudNativeDocType.None:
                    isNative = false;
                    if (string.IsNullOrEmpty(sourceMime) || sourceMime == "application/octet-stream")
                    {
                        return "application/vnd.google-apps.folder";
                    }
                    return sourceMime;
                default:
                    isNative = false;
                    return sourceMime;
            }
        }

        private static void BuildFolderHierarchy(
            IList<Google.Apis.Drive.v3.Data.File> allFolders,
            string currentParentId,
            int level,
            string parentPath,
            IList<CloudFolderItem> outputList)
        {
            var children = allFolders
                .Where(f => f.Parents != null && f.Parents.Contains(currentParentId))
                .OrderBy(f => f.Name);

            foreach (var child in children)
            {
                string indent = level == 0 ? "📁 " : new string('\u00A0', level * 4) + "└── 📁 ";
                string fullPath = string.IsNullOrEmpty(parentPath) ? child.Name : $"{parentPath} / {child.Name}";

                outputList.Add(new CloudFolderItem
                {
                    FolderId = child.Id,
                    FolderName = child.Name,
                    ParentFolderId = currentParentId,
                    DisplayPath = $"{indent}{child.Name} ({fullPath})",
                    Level = level
                });

                BuildFolderHierarchy(allFolders, child.Id, level + 1, fullPath, outputList);
            }
        }
        #endregion
    }
}