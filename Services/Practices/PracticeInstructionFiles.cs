using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;

namespace itexam_v2.Services.Practices
{
    public interface IPracticeInstructionStorage
    {
        Task<string> SaveInstructionPdfAsync(string folderId, string pdfName, byte[] bytes, string sourceMimeType, string conversionMimeType);
        Task<Stream> OpenInstructionPdfAsync(string fileId);
    }

    internal sealed class PracticeInstructionPdfCache
    {
        private const int MaxEntries = 32;
        private readonly object _gate = new object();
        private readonly Dictionary<string, (byte[] Bytes, DateTime Expires)> _entries =
            new Dictionary<string, (byte[], DateTime)>(StringComparer.Ordinal);
        private readonly Dictionary<string, Task<byte[]>> _loads = new Dictionary<string, Task<byte[]>>(StringComparer.Ordinal);
        private readonly long _maxBytes;
        private readonly TimeSpan _lifetime;
        private readonly Func<DateTime> _utcNow;
        private long _bytes;

        internal PracticeInstructionPdfCache(long maxBytes, TimeSpan lifetime, Func<DateTime> utcNow = null)
        {
            _maxBytes = maxBytes;
            _lifetime = lifetime;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        internal async Task<Stream> OpenAsync(string fileId, Func<Task<byte[]>> download)
        {
            TaskCompletionSource<byte[]> load = null;
            Task<byte[]> pending;
            lock (_gate)
            {
                RemoveExpired(_utcNow());
                if (_entries.TryGetValue(fileId, out var entry))
                    return new MemoryStream(entry.Bytes, writable: false);

                if (!_loads.TryGetValue(fileId, out pending))
                {
                    load = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _loads.Add(fileId, pending = load.Task);
                }
            }

            if (load != null)
                await PopulateAsync(fileId, download, load).ConfigureAwait(false);
            return new MemoryStream(await pending.ConfigureAwait(false), writable: false);
        }

        private async Task PopulateAsync(string fileId, Func<Task<byte[]>> download, TaskCompletionSource<byte[]> load)
        {
            try
            {
                byte[] bytes = await download().ConfigureAwait(false);
                lock (_gate)
                {
                    if (bytes.Length <= _maxBytes)
                    {
                        var now = _utcNow();
                        RemoveExpired(now);
                        while (_bytes + bytes.Length > _maxBytes || _entries.Count >= MaxEntries)
                            Remove(_entries.OrderBy(pair => pair.Value.Expires).First().Key);
                        _entries.Add(fileId, (bytes, now.Add(_lifetime)));
                        _bytes += bytes.Length;
                    }
                    _loads.Remove(fileId);
                    load.SetResult(bytes);
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _loads.Remove(fileId);
                    load.SetException(ex);
                }
            }
        }

        private void RemoveExpired(DateTime now)
        {
            foreach (var fileId in _entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                Remove(fileId);
        }

        private void Remove(string fileId)
        {
            _bytes -= _entries[fileId].Bytes.Length;
            _entries.Remove(fileId);
        }
    }

    internal sealed class PracticeInstructionExportTooLargeException : IOException
    {
        internal PracticeInstructionExportTooLargeException(Exception innerException)
            : base("Bản PDF chuyển đổi vượt giới hạn 10 MB của Google Drive. Vui lòng lưu tệp Office thành PDF trên máy rồi tải bản PDF lên.", innerException)
        {
        }
    }

    internal sealed class PracticeInstructionUpload
    {
        internal const int MaxBytes = 20 * 1024 * 1024;
        internal const string PdfMimeType = "application/pdf";

        internal string FileName { get; private set; }
        internal byte[] Bytes { get; private set; }
        internal string SourceMimeType { get; private set; }
        internal string ConversionMimeType { get; private set; }

        internal string PdfName(int topicId) => "[p" + topicId + "] " + Path.GetFileNameWithoutExtension(FileName) + ".pdf";

        internal static PracticeInstructionUpload Read(string rawName, Stream source, string sizeError = "Tệp đề bài không được vượt quá 20 MB.")
        {
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Any(char.IsControl)) throw InvalidFile();
            string name;
            try { name = Path.GetFileName(rawName.Replace('\\', '/')); }
            catch (ArgumentException) { throw InvalidFile(); }
            string extension = Path.GetExtension(name).ToLowerInvariant();
            string stem = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrWhiteSpace(stem)) throw InvalidFile();
            var result = new PracticeInstructionUpload { FileName = stem.Substring(0, Math.Min(stem.Length, 180)) + extension };

            string part;
            string partType;
            switch (extension)
            {
                case ".docx":
                    result.SourceMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                    result.ConversionMimeType = "application/vnd.google-apps.document";
                    part = "/word/document.xml";
                    partType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
                    break;
                case ".xlsx":
                    result.SourceMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                    result.ConversionMimeType = "application/vnd.google-apps.spreadsheet";
                    part = "/xl/workbook.xml";
                    partType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
                    break;
                case ".pptx":
                    result.SourceMimeType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                    result.ConversionMimeType = "application/vnd.google-apps.presentation";
                    part = "/ppt/presentation.xml";
                    partType = "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";
                    break;
                case ".pdf":
                    result.SourceMimeType = PdfMimeType;
                    part = partType = null;
                    break;
                default:
                    throw InvalidFile();
            }

            using (var content = new MemoryStream())
            {
                byte[] buffer = new byte[81920];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (content.Length + count > MaxBytes)
                        throw new InvalidDataException(sizeError);
                    content.Write(buffer, 0, count);
                }

                byte[] bytes = content.GetBuffer();
                if (part == null)
                {
                    if (content.Length < 8 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw InvalidFile();
                    int tailLength = (int)Math.Min(content.Length, 2048);
                    string tail = Encoding.ASCII.GetString(bytes, (int)content.Length - tailLength, tailLength);
                    if (tail.IndexOf("%%EOF", StringComparison.Ordinal) < 0)
                        throw new InvalidDataException("Tệp PDF bị thiếu phần kết thúc. Vui lòng lưu lại tệp PDF rồi tải lên lại.");
                }
                else
                {
                    if (content.Length < 4 || bytes[0] != 'P' || bytes[1] != 'K' || bytes[2] != 3 || bytes[3] != 4)
                        throw InvalidFile();
                    content.Position = 0;
                    ValidateOfficePackage(content, part, partType);
                }
                result.Bytes = content.ToArray();
            }
            return result;
        }

        private static void ValidateOfficePackage(Stream content, string part, string partType)
        {
            try
            {
                using (var zip = new ZipArchive(content, ZipArchiveMode.Read, true))
                {
                    var types = zip.GetEntry("[Content_Types].xml");
                    if (types == null || types.Length > 1024 * 1024 || zip.GetEntry(part.Substring(1)) == null ||
                        zip.Entries.Count > 4096 || zip.Entries.Sum(e => (decimal)e.Length) > 100 * 1024 * 1024)
                        throw InvalidFile();

                    using (var manifest = types.Open())
                    using (var xml = XmlReader.Create(manifest, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 }))
                    {
                        bool matches = false;
                        while (xml.Read())
                        {
                            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Override" &&
                                xml.NamespaceURI == "http://schemas.openxmlformats.org/package/2006/content-types" &&
                                xml.GetAttribute("PartName") == part && xml.GetAttribute("ContentType") == partType)
                                matches = true;
                        }
                        if (matches) return;
                    }
                }
            }
            catch (InvalidDataException) { throw InvalidFile(); }
            catch (XmlException) { throw InvalidFile(); }
            throw InvalidFile();
        }

        private static InvalidDataException InvalidFile() => new InvalidDataException("Tệp đề bài phải đúng định dạng PDF, Word (.docx), Excel (.xlsx) hoặc PowerPoint (.pptx).");
    }

    internal static class PracticeInstructionFileChanges
    {
        internal static async Task ReplaceAsync(string previousFileId, Func<Task<string>> upload, Func<string, Task> save,
            Func<string, Task> delete)
        {
            string newId = await upload();
            try
            {
                await save(newId);
            }
            catch
            {
                await DeleteAsync(newId, delete);
                throw;
            }
            await DeleteAsync(previousFileId, delete);
        }

        internal static async Task DeleteAsync(string id, Func<string, Task> delete)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            try { await delete(id); }
            catch (Exception ex) { Trace.TraceWarning("Không dọn được tệp đề thực hành trên Google Drive ({0}).", ex.GetType().Name); }
        }
    }
}
