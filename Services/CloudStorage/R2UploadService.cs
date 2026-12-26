using Amazon.S3;
using Amazon.S3.Model;
using Amazon.Runtime;
using System;
using System.Configuration;
using System.IO;
using System.Threading.Tasks;
using System.Web;
using System.Collections.Generic;
using System.Runtime.Caching;
using itexam_v2.Helpers;

namespace itexam_v2.Services
{
    public interface IR2StorageService
    {
        Task<string> UploadBytesAsync(byte[] content, string contentType, string extension, string parentFolder = "avatars", string fileLabel = "avatar");
        Task<R2UploadService.FileDownloadResult> DownloadFileFromR2WithMetadata(string fileName);
        Task DeleteFilesAsync(List<string> keys);
    }

    /// <summary>
    /// Service quản lý tương tác với Cloudflare R2.
    /// Thiết kế Singleton đảm bảo chỉ có 1 bộ credentials và config được khởi tạo.
    /// </summary>
    public class R2UploadService : IR2StorageService
    {
        // Singleton pattern với Lazy để đảm bảo thread-safe
        private static readonly Lazy<R2UploadService> _instance =
            new Lazy<R2UploadService>(() => new R2UploadService());

        public static R2UploadService Instance
        {
            get { QaIsolation.ThrowIfEnabled(); return _instance.Value; }
        }

        private readonly string _accessKey;
        private readonly string _secretKey;
        private readonly string _serviceUrl;
        private readonly string _bucketName;

        // Constructor private: Chỉ chạy 1 lần duy nhất khi ứng dụng bắt đầu dùng Service
        private R2UploadService()
        {
            QaIsolation.ThrowIfEnabled();
            _serviceUrl = ConfigurationManager.AppSettings["R2Url"];
            _bucketName = ConfigurationManager.AppSettings["R2BucketName"];

            // Giải mã credentials 1 lần duy nhất
            _accessKey = ConfigurationManager.AppSettings["R2AccessKey"]?.Decrypt() ?? string.Empty;
            _secretKey = ConfigurationManager.AppSettings["R2SecretKey"]?.Decrypt() ?? string.Empty;

            if (string.IsNullOrEmpty(_accessKey) || string.IsNullOrEmpty(_secretKey))
            {
                throw new InvalidOperationException("R2 credentials chưa được cấu hình.");
            }
        }

        private AmazonS3Config GetS3Config()
        {
            return new AmazonS3Config
            {
                ServiceURL = _serviceUrl,
                ForcePathStyle = true,
                UseHttp = false,
                MaxErrorRetry = 3,
                Timeout = TimeSpan.FromMinutes(10),
                DisableHostPrefixInjection = true
            };
        }

        /// <summary>
        /// Lấy link an toàn (Signed URL) kèm theo cơ chế Cache.
        /// cacheKey dựa trên objectKey nên không bao giờ nhầm lẫn giữa các người dùng.
        /// </summary>
        public string GetSignedUrlWithCache(string objectKey)
        {
            if (string.IsNullOrEmpty(objectKey)) return string.Empty;

            string cacheKey = $"SignedUrl_{objectKey}";

            // MemoryCache.Default là bộ nhớ đệm dùng chung nhưng an toàn (Thread-safe)
            var cachedUrl = MemoryCache.Default.Get(cacheKey) as string;
            if (cachedUrl != null) return cachedUrl;

            var credentials = new BasicAWSCredentials(_accessKey, _secretKey);
            using (var client = new AmazonS3Client(credentials, GetS3Config()))
            {
                var request = new GetPreSignedUrlRequest
                {
                    BucketName = _bucketName,
                    Key = objectKey,
                    Expires = DateTime.UtcNow.AddMinutes(20)
                };

                string newUrl = client.GetPreSignedURL(request);

                // Lưu cache 19 phút
                MemoryCache.Default.Add(cacheKey, newUrl, DateTimeOffset.UtcNow.AddMinutes(19));

                return newUrl;
            }
        }

        /// <summary>
        /// Upload file với tên duy nhất (GUID) để tránh xung đột dữ liệu giữa các người dùng.
        /// </summary>
        public async Task<string> UploadFileToR2(HttpPostedFileBase file, string parentFolder = "avatars", string userName = "file")
        {
            if (file == null || file.ContentLength == 0) return null;

            string fileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);

            if (parentFolder.EndsWith("/"))
            {
                parentFolder = parentFolder.TrimEnd('/');
            }

            string objectKey = $"{parentFolder}/{fileName}";

            var credentials = new BasicAWSCredentials(_accessKey, _secretKey);
            using (var client = new AmazonS3Client(credentials, GetS3Config()))
            {
                try
                {
                    using (var newStream = new MemoryStream())
                    {
                        if (file.InputStream.CanSeek)
                        {
                            file.InputStream.Position = 0;
                        }
                        file.InputStream.CopyTo(newStream);
                        newStream.Position = 0;
                        var uploadRequest = new PutObjectRequest
                        {
                            BucketName = _bucketName,
                            Key = objectKey,
                            InputStream = newStream,
                            ContentType = file.ContentType,
                            DisablePayloadSigning = true
                        };
                        string metaFileName = SanitizeAsciiMetadata(userName);
                        uploadRequest.Metadata["original-filename"] = Path.GetFileName(metaFileName + Path.GetExtension(file.FileName));
                        uploadRequest.Metadata["upload-date"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                        PutObjectResponse response = await client.PutObjectAsync(uploadRequest);

                        if (response.HttpStatusCode == System.Net.HttpStatusCode.OK)
                        {
                            return objectKey;
                        }
                        else
                        {
                            throw new Exception($"Upload thất bại: {response.HttpStatusCode}");
                        }
                    }
                }
                catch (AmazonS3Exception s3Ex)
                {
                    throw new Exception(SafeErrors.PublicMessage(s3Ex, "R2.Transfer", "Chưa thể xử lý tệp. Vui lòng thử lại."), s3Ex);
                }
                catch (Exception ex)
                {
                    throw new Exception(SafeErrors.PublicMessage(ex, "R2.Upload", "Chưa thể tải tệp lên. Vui lòng thử lại."), ex);
                }
            }
        }

        /// <summary>
        /// Upload mảng byte đã được xác thực và xử lý lên Cloudflare R2, trả về object key.
        /// </summary>
        public async Task<string> UploadBytesAsync(
            byte[] content,
            string contentType,
            string extension,
            string parentFolder = "avatars",
            string fileLabel = "avatar")
        {
            if (content == null || content.Length == 0)
            {
                throw new ArgumentException("Nội dung tệp không được để trống.", nameof(content));
            }

            string cleanFolder = (parentFolder ?? "avatars").Trim().Trim('/');
            string cleanExtension = string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension.Trim().ToLowerInvariant();
            if (!cleanExtension.StartsWith("."))
            {
                cleanExtension = "." + cleanExtension;
            }

            string objectKey = $"{cleanFolder}/{Guid.NewGuid():N}{cleanExtension}";
            string safeLabel = SanitizeAsciiMetadata(fileLabel);

            var credentials = new BasicAWSCredentials(_accessKey, _secretKey);
            using (var client = new AmazonS3Client(credentials, GetS3Config()))
            using (var stream = new MemoryStream(content, writable: false))
            {
                var uploadRequest = new PutObjectRequest
                {
                    BucketName = _bucketName,
                    Key = objectKey,
                    InputStream = stream,
                    ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
                    DisablePayloadSigning = true
                };
                uploadRequest.Metadata["original-filename"] = safeLabel + cleanExtension;
                uploadRequest.Metadata["upload-date"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                PutObjectResponse response = await client.PutObjectAsync(uploadRequest);
                if (response.HttpStatusCode == System.Net.HttpStatusCode.OK)
                {
                    return objectKey;
                }

                throw new Exception($"Upload thất bại: {response.HttpStatusCode}");
            }
        }

        private static string SanitizeAsciiMetadata(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "file";
            }

            var chars = new char[value.Length];
            int length = 0;
            foreach (char ch in value)
            {
                if ((ch >= 'a' && ch <= 'z') ||
                    (ch >= 'A' && ch <= 'Z') ||
                    (ch >= '0' && ch <= '9') ||
                    ch == '-' || ch == '_')
                {
                    chars[length++] = ch;
                }
            }

            return length > 0 ? new string(chars, 0, length) : "file";
        }

        /// <summary>
        /// Xóa hàng loạt file giúp tiết kiệm lượt Class A (Miễn phí 1 triệu lượt/tháng).
        /// </summary>
        public async Task DeleteFilesAsync(List<string> keys)
        {
            if (keys == null || keys.Count == 0) return;

            var credentials = new BasicAWSCredentials(_accessKey, _secretKey);
            using (var client = new AmazonS3Client(credentials, GetS3Config()))
            {
                var request = new DeleteObjectsRequest
                {
                    BucketName = _bucketName,
                    Objects = new List<KeyVersion>()
                };
                foreach (var k in keys)
                {
                    request.Objects.Add(new KeyVersion { Key = k });
                    MemoryCache.Default.Remove($"SignedUrl_{k}");
                    MemoryCache.Default.Remove($"AvatarBytes_{k}");
                }
                await client.DeleteObjectsAsync(request);
            }
        }
        public async Task<List<string>> ListOfFile(string parentFolder)
        {
            parentFolder = parentFolder.EndsWith("/") ? parentFolder : parentFolder + "/";
            var awsCredential = new BasicAWSCredentials(_accessKey, _secretKey);

            var list = new List<string>();

            using (var client = new AmazonS3Client(awsCredential, GetS3Config()))
            {
                try
                {
                    ListObjectsV2Request request = new ListObjectsV2Request
                    {
                        BucketName = _bucketName,
                        Prefix = parentFolder, // Chỉ lấy các tệp bắt đầu bằng cụm từ này
                        Delimiter = "/"      // Quan trọng: Giúp XPO/S3 hiểu cấu trúc phân cấp
                    };

                    ListObjectsV2Response response;
                    do
                    {
                        response = await client.ListObjectsV2Async(request);

                        foreach (S3Object entry in response.S3Objects)
                        {
                            list.Add(entry.Key);
                        }

                        // Nếu danh sách quá dài, dùng ContinuationToken để lấy tiếp trang sau
                        request.ContinuationToken = response.NextContinuationToken;
                    } while ((bool)response.IsTruncated);
                    list.Remove(parentFolder);
                }
                catch (AmazonS3Exception e)
                {
                    SafeErrors.Report(e, "R2.Delete");
                }
                catch (Exception e)
                {
                    SafeErrors.Report(e, "R2.Delete");
                }
                return list;
            }
        }

        #region Download file từ R2
        /// <summary>
        /// DTO để lưu thông tin file từ R2 (nội dung + metadata)
        /// </summary>
        public class FileDownloadResult
        {
            public byte[] FileContent { get; set; }
            public string OriginalFileName { get; set; }
            public string ContentType { get; set; }
            public DateTime? UploadDate { get; set; }
        }

        /// <summary>
        /// Download file từ R2 và trả về thông tin đầy đủ (nội dung + metadata)
        /// </summary>
        /// <param name="fileName">Tên file (objectKey) để tải, ví dụ: "forms/guid.pdf"</param>
        /// <returns>FileDownloadResult chứa byte content và original filename</returns>
        public async Task<FileDownloadResult> DownloadFileFromR2WithMetadata(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                throw new ArgumentException("Tên file không được để trống");
            }

            var credentials = new BasicAWSCredentials(_accessKey, _secretKey);

            using (var client = new AmazonS3Client(credentials, GetS3Config()))
            {
                try
                {
                    var getRequest = new GetObjectRequest
                    {
                        BucketName = _bucketName,
                        Key = fileName
                    };

                    using (GetObjectResponse response = await client.GetObjectAsync(getRequest))
                    {
                        if (response.HttpStatusCode == System.Net.HttpStatusCode.OK)
                        {
                            // ✅ Đọc nội dung file
                            byte[] fileContent;
                            using (var ms = new MemoryStream())
                            {
                                await response.ResponseStream.CopyToAsync(ms);
                                fileContent = ms.ToArray();
                            }

                            // ✅ Lấy metadata từ R2
                            string originalFileName = "downloaded_file";
                            DateTime? uploadDate = null;

                            if (response.Metadata != null && response.Metadata.Count > 0)
                            {
                                if (response.Metadata["original-filename"] != null)
                                {
                                    originalFileName = response.Metadata["original-filename"];
                                }

                                if (response.Metadata["upload-date"] != null &&
                                    DateTime.TryParse(response.Metadata["upload-date"], out DateTime parsedDate))
                                {
                                    uploadDate = parsedDate;
                                }
                            }

                            return new FileDownloadResult
                            {
                                FileContent = fileContent,
                                OriginalFileName = originalFileName,
                                ContentType = response.Headers.ContentType,
                                UploadDate = uploadDate
                            };
                        }
                        else
                        {
                            throw new Exception($"Download thất bại: {response.HttpStatusCode}");
                        }
                    }
                }
                catch (AmazonS3Exception s3Ex)
                {
                    if (s3Ex.ErrorCode == "NoSuchKey")
                    {
                        throw new FileNotFoundException($"File '{fileName}' không tồn tại trên R2");
                    }
                    throw new Exception(SafeErrors.PublicMessage(s3Ex, "R2.Transfer", "Chưa thể xử lý tệp. Vui lòng thử lại."), s3Ex);
                }
                catch (Exception ex)
                {
                    throw new Exception(SafeErrors.PublicMessage(ex, "R2.Download", "Chưa thể tải tệp xuống. Vui lòng thử lại."), ex);
                }
            }
        }

        /// <summary>
        /// Download file từ R2 và trả về byte array (cách cũ - backward compatible)
        /// </summary>
        /// <param name="fileName">Tên file (objectKey) để tải</param>
        /// <returns>Byte array nội dung file</returns>
        public async Task<byte[]> DownloadFileFromR2(string fileName)
        {
            var result = await DownloadFileFromR2WithMetadata(fileName);
            return result.FileContent;
        }

        /// <summary>
        /// Download file từ R2 và trả về Stream
        /// </summary>
        /// <param name="fileName">Tên file (objectKey) để tải</param>
        /// <returns>Stream nội dung file</returns>
        public async Task<Stream> DownloadFileStreamFromR2(string fileName)
        {
            byte[] fileBytes = await DownloadFileFromR2(fileName);
            return new MemoryStream(fileBytes);
        }
        #endregion
    }
}