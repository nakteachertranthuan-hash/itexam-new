using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using itexam_v2.Common.Models;

namespace itexam_v2.Services.CloudStorage
{
    public sealed class ProcessedAvatarImage
    {
        public byte[] Content { get; set; }
        public string ContentType { get; set; }
        public string Extension { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>
    /// Kiểm tra nội dung ảnh đại diện (JPG/PNG, tối đa 2 MB), thu nhỏ tối đa 512x512
    /// và mã hóa lại để loại bỏ toàn bộ siêu dữ liệu EXIF/GPS.
    /// </summary>
    public static class AvatarImageProcessor
    {
        public const int MaxAvatarBytes = 2 * 1024 * 1024; // 2 MB
        public const int MaxAvatarDimension = 512;
        public const int MaxSourceDimension = 10000;
        public const long MaxSourcePixels = 25000000L; // 25 MP cap to prevent decompression bombs
        private const int ExifOrientationTagId = 0x0112;

        public static model_Result<ProcessedAvatarImage> ValidateAndProcess(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
            {
                return model_Result<ProcessedAvatarImage>.Fail("Vui lòng chọn tệp ảnh JPG hoặc PNG.");
            }

            if (rawBytes.Length > MaxAvatarBytes)
            {
                return model_Result<ProcessedAvatarImage>.Fail("Ảnh đại diện không được vượt quá 2 MB.");
            }

            bool isJpeg = HasJpegMagicBytes(rawBytes);
            bool isPng = HasPngMagicBytes(rawBytes);
            if (!isJpeg && !isPng)
            {
                return model_Result<ProcessedAvatarImage>.Fail("Chỉ hỗ trợ tệp ảnh định dạng JPG hoặc PNG hợp lệ.");
            }

            if (!TryReadHeaderDimensions(rawBytes, isPng, out int headerWidth, out int headerHeight))
            {
                return model_Result<ProcessedAvatarImage>.Fail("Tệp ảnh bị lỗi hoặc không đọc được thông tin kích thước.");
            }

            if (!AreDimensionsWithinLimits(headerWidth, headerHeight))
            {
                return model_Result<ProcessedAvatarImage>.Fail("Kích thước ảnh quá lớn hoặc không hợp lệ.");
            }

            try
            {
                using (var inputStream = new MemoryStream(rawBytes, writable: false))
                using (var sourceImage = Image.FromStream(inputStream, useEmbeddedColorManagement: false, validateImageData: true))
                {
                    if (!AreDimensionsWithinLimits(sourceImage.Width, sourceImage.Height))
                    {
                        return model_Result<ProcessedAvatarImage>.Fail("Kích thước ảnh quá lớn hoặc không hợp lệ.");
                    }

                    ApplyExifOrientation(sourceImage);

                    int targetWidth = sourceImage.Width;
                    int targetHeight = sourceImage.Height;
                    if (targetWidth > MaxAvatarDimension || targetHeight > MaxAvatarDimension)
                    {
                        double ratio = Math.Min(
                            (double)MaxAvatarDimension / targetWidth,
                            (double)MaxAvatarDimension / targetHeight);
                        targetWidth = Math.Max(1, (int)Math.Round(targetWidth * ratio));
                        targetHeight = Math.Max(1, (int)Math.Round(targetHeight * ratio));
                    }

                    PixelFormat pixelFormat = isPng ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
                    using (var resized = new Bitmap(targetWidth, targetHeight, pixelFormat))
                    {
                        resized.SetResolution(96f, 96f);
                        using (var graphics = Graphics.FromImage(resized))
                        {
                            if (!isPng)
                            {
                                graphics.Clear(Color.White);
                            }

                            graphics.CompositingMode = CompositingMode.SourceCopy;
                            graphics.CompositingQuality = CompositingQuality.HighQuality;
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            graphics.SmoothingMode = SmoothingMode.HighQuality;
                            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

                            using (var wrapMode = new ImageAttributes())
                            {
                                wrapMode.SetWrapMode(WrapMode.TileFlipXY);
                                var destRect = new Rectangle(0, 0, targetWidth, targetHeight);
                                graphics.DrawImage(
                                    sourceImage,
                                    destRect,
                                    0,
                                    0,
                                    sourceImage.Width,
                                    sourceImage.Height,
                                    GraphicsUnit.Pixel,
                                    wrapMode);
                            }
                        }

                        // Vẽ sang Bitmap mới không sao chép PropertyItems nên toàn bộ EXIF/GPS đã bị loại bỏ.
                        using (var outputStream = new MemoryStream())
                        {
                            if (isPng)
                            {
                                resized.Save(outputStream, ImageFormat.Png);
                                return model_Result<ProcessedAvatarImage>.Success(new ProcessedAvatarImage
                                {
                                    Content = outputStream.ToArray(),
                                    ContentType = "image/png",
                                    Extension = ".png",
                                    Width = targetWidth,
                                    Height = targetHeight
                                });
                            }

                            SaveJpeg(resized, outputStream, quality: 85L);
                            return model_Result<ProcessedAvatarImage>.Success(new ProcessedAvatarImage
                            {
                                Content = outputStream.ToArray(),
                                ContentType = "image/jpeg",
                                Extension = ".jpg",
                                Width = targetWidth,
                                Height = targetHeight
                            });
                        }
                    }
                }
            }
            catch
            {
                return model_Result<ProcessedAvatarImage>.Fail("Tệp tải lên không phải ảnh JPG hoặc PNG hợp lệ.");
            }
        }

        public static bool HasJpegMagicBytes(byte[] bytes)
        {
            return bytes != null &&
                   bytes.Length >= 3 &&
                   bytes[0] == 0xFF &&
                   bytes[1] == 0xD8 &&
                   bytes[2] == 0xFF;
        }

        public static bool HasPngMagicBytes(byte[] bytes)
        {
            return bytes != null &&
                   bytes.Length >= 8 &&
                   bytes[0] == 0x89 &&
                   bytes[1] == 0x50 &&
                   bytes[2] == 0x4E &&
                   bytes[3] == 0x47 &&
                   bytes[4] == 0x0D &&
                   bytes[5] == 0x0A &&
                   bytes[6] == 0x1A &&
                   bytes[7] == 0x0A;
        }

        private static bool AreDimensionsWithinLimits(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > MaxSourceDimension || height > MaxSourceDimension)
            {
                return false;
            }

            return (long)width * height <= MaxSourcePixels;
        }

        public static bool TryReadHeaderDimensions(byte[] rawBytes, bool isPng, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (rawBytes == null)
            {
                return false;
            }

            return isPng
                ? TryReadPngDimensions(rawBytes, out width, out height)
                : TryReadJpegDimensions(rawBytes, out width, out height);
        }

        private static bool TryReadPngDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;
            // 8-byte signature + 4-byte length + 4-byte "IHDR" + 4-byte width + 4-byte height = 24 bytes
            if (bytes.Length < 24)
            {
                return false;
            }

            if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
            {
                return false;
            }

            uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
            uint h = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
            if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue)
            {
                return false;
            }

            width = (int)w;
            height = (int)h;
            return true;
        }

        private static bool TryReadJpegDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
            {
                return false;
            }

            int i = 2;
            while (i + 1 < bytes.Length)
            {
                if (bytes[i] != 0xFF)
                {
                    return false;
                }

                while (i < bytes.Length && bytes[i] == 0xFF)
                {
                    i++;
                }

                if (i >= bytes.Length)
                {
                    return false;
                }

                byte marker = bytes[i++];
                if (marker == 0xD9 || marker == 0xDA) // EOI or SOS
                {
                    return false;
                }

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8)) // Standalone markers
                {
                    continue;
                }

                if (i + 1 >= bytes.Length)
                {
                    return false;
                }

                int segmentLength = (bytes[i] << 8) | bytes[i + 1];
                if (segmentLength < 2 || i + segmentLength > bytes.Length)
                {
                    return false;
                }

                bool isSof =
                    (marker >= 0xC0 && marker <= 0xC3) ||
                    (marker >= 0xC5 && marker <= 0xC7) ||
                    (marker >= 0xC9 && marker <= 0xCB) ||
                    (marker >= 0xCD && marker <= 0xCF);

                if (isSof)
                {
                    if (segmentLength < 7)
                    {
                        return false;
                    }

                    height = (bytes[i + 3] << 8) | bytes[i + 4];
                    width = (bytes[i + 5] << 8) | bytes[i + 6];
                    return width > 0 && height > 0;
                }

                i += segmentLength;
            }

            return false;
        }

        public static string GetInitials(string fullName, string fallbackUsername = null)
        {
            string source = !string.IsNullOrWhiteSpace(fullName) ? fullName.Trim() : (fallbackUsername ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(source))
            {
                return "HS";
            }

            var parts = source.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1)
            {
                string single = parts[0];
                return single.Length >= 2
                    ? single.Substring(0, 2).ToUpperInvariant()
                    : single.ToUpperInvariant();
            }

            char first = parts[0][0];
            char last = parts[parts.Length - 1][0];
            return (first.ToString() + last.ToString()).ToUpperInvariant();
        }

        private static void ApplyExifOrientation(Image image)
        {
            try
            {
                if (!image.PropertyIdList.Contains(ExifOrientationTagId))
                {
                    return;
                }

                var prop = image.GetPropertyItem(ExifOrientationTagId);
                if (prop?.Value == null || prop.Value.Length < 2)
                {
                    return;
                }

                int orientation = BitConverter.ToUInt16(prop.Value, 0);
                RotateFlipType flip = RotateFlipType.RotateNoneFlipNone;
                switch (orientation)
                {
                    case 2: flip = RotateFlipType.RotateNoneFlipX; break;
                    case 3: flip = RotateFlipType.Rotate180FlipNone; break;
                    case 4: flip = RotateFlipType.Rotate180FlipX; break;
                    case 5: flip = RotateFlipType.Rotate90FlipX; break;
                    case 6: flip = RotateFlipType.Rotate90FlipNone; break;
                    case 7: flip = RotateFlipType.Rotate270FlipX; break;
                    case 8: flip = RotateFlipType.Rotate270FlipNone; break;
                }

                if (flip != RotateFlipType.RotateNoneFlipNone)
                {
                    image.RotateFlip(flip);
                }
            }
            catch
            {
                // Bỏ qua nếu ảnh không có bảng EXIF chuẩn
            }
        }

        private static void SaveJpeg(Bitmap bitmap, Stream output, long quality)
        {
            ImageCodecInfo jpegCodec = ImageCodecInfo
                .GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

            if (jpegCodec == null)
            {
                bitmap.Save(output, ImageFormat.Jpeg);
                return;
            }

            using (var encoderParams = new EncoderParameters(1))
            using (var qualityParam = new EncoderParameter(Encoder.Quality, quality))
            {
                encoderParams.Param[0] = qualityParam;
                bitmap.Save(output, jpegCodec, encoderParams);
            }
        }
    }
}
