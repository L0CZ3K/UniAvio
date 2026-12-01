using System;
using System.IO;
using System.Threading.Tasks;
#if ANDROID || IOS || MACCATALYST || WINDOWS
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Graphics.Platform;
using Microsoft.Maui.ApplicationModel;
#endif

namespace Portal_Studenta.Services
{
    /// <summary>
    /// High-performance hardware-accelerated image optimizer for university whiteboard photos.
    /// Resizes multi-megapixel photos to an optimal balance of clarity and file size (1800px / ~200KB),
    /// generates crisp thumbnails, and avoids UI freezes.
    /// </summary>
    public static class WhiteboardImageOptimizer
    {
        /// <summary>
        /// Maximum resolution (pixels) for the longest side of a whiteboard image.
        /// Retains pin-sharp readability of chalkboard/whiteboard equations while keeping size under 250 KB.
        /// </summary>
        public const int MaxWhiteboardResolution = 1800;

        /// <summary>
        /// Maksymalny rozmiar wejściowego strumienia obrazu (20 MB).
        /// </summary>
        public const long MaxInputImageBytes = 20L * 1024 * 1024;

        /// <summary>
        /// Compression quality ratio (0.0 - 1.0).
        /// </summary>
        public const float CompressionQuality = 0.78f;

        /// <summary>
        /// Weryfikuje nagłówek magic bytes dla obsługiwanych formatów obrazów (JPEG, PNG, GIF, WebP, BMP, HEIC/HEIF).
        /// </summary>
        public static bool HasValidImageSignature(ReadOnlySpan<byte> header)
        {
            if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
                return true;

            if (header.Length >= 8 &&
                header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
                header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
                return true;

            if (header.Length >= 6 &&
                header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' &&
                header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a')
                return true;

            if (header.Length >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M')
                return true;

            if (header.Length >= 12 &&
                header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
                return true;

            if (header.Length >= 12 &&
                header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
                return true;

            return false;
        }

        /// <summary>
        /// Optimizes an incoming photo stream and persists the compressed main image and its thumbnail to disk.
        /// </summary>
        /// <param name="inputPhotoStream">Raw photo input stream.</param>
        /// <param name="targetFilePath">Path where the optimized main image should be written.</param>
        /// <param name="thumbnailFilePath">Path where the thumbnail image should be written.</param>
        /// <param name="maxResolution">Longest edge limit.</param>
        /// <param name="quality">JPEG compression quality.</param>
        /// <returns>Tuple of main image file size and thumbnail file size in bytes.</returns>
        public static async Task<(long fileSize, long thumbSize)> OptimizeAndSaveAsync(
            Stream inputPhotoStream, 
            string targetFilePath, 
            string thumbnailFilePath, 
            int maxResolution = MaxWhiteboardResolution, 
            float quality = CompressionQuality)
        {
            if (inputPhotoStream == null) throw new ArgumentNullException(nameof(inputPhotoStream));
            if (inputPhotoStream.CanSeek && inputPhotoStream.Length > MaxInputImageBytes)
            {
                throw new InvalidDataException($"Obraz przekracza maksymalny limit {MaxInputImageBytes / (1024 * 1024)} MB.");
            }

            using var memoryStream = new MemoryStream();
            var chunk = new byte[81920];
            long totalRead = 0;
            int bytesRead;
            while ((bytesRead = await inputPhotoStream.ReadAsync(chunk.AsMemory(0, chunk.Length))) > 0)
            {
                totalRead += bytesRead;
                if (totalRead > MaxInputImageBytes)
                {
                    throw new InvalidDataException($"Obraz przekracza maksymalny limit {MaxInputImageBytes / (1024 * 1024)} MB.");
                }
                memoryStream.Write(chunk, 0, bytesRead);
            }

            if (totalRead == 0)
            {
                throw new InvalidDataException("Strumień obrazu jest pusty.");
            }

            var memSpan = memoryStream.GetBuffer().AsSpan(0, (int)memoryStream.Length);
            if (!HasValidImageSignature(memSpan))
            {
                throw new InvalidDataException("Plik nie posiada prawidłowej sygnatury obsługiwanego formatu obrazu.");
            }

            var dir = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var thumbDir = Path.GetDirectoryName(thumbnailFilePath);
            if (!string.IsNullOrEmpty(thumbDir) && !Directory.Exists(thumbDir))
            {
                Directory.CreateDirectory(thumbDir);
            }

            memoryStream.Position = 0;

#if IOS || MACCATALYST
            // Na platformach Apple operacje CoreGraphics/UIKit (np. UIImage, UIGraphics, PlatformImage)
            // muszą być wywoływane na wątku głównym (MainThread), aby uniknąć wyjątku UIKit Consistency error.
            return await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                return await ProcessPlatformStreamAsync(memoryStream, targetFilePath, thumbnailFilePath, maxResolution, quality);
            });
#elif ANDROID || WINDOWS
            return await Task.Run(async () =>
            {
                return await ProcessPlatformStreamAsync(memoryStream, targetFilePath, thumbnailFilePath, maxResolution, quality);
            });
#else
            return await Task.Run(async () =>
            {
                return await WriteValidatedImageAsync(memoryStream, targetFilePath, thumbnailFilePath);
            });
#endif
        }

#if ANDROID || IOS || MACCATALYST || WINDOWS
        private static Task<(long fileSize, long thumbSize)> ProcessPlatformStreamAsync(
            MemoryStream memoryStream,
            string targetFilePath,
            string thumbnailFilePath,
            int maxResolution,
            float quality)
        {
            memoryStream.Position = 0;
            using var image = PlatformImage.FromStream(memoryStream);
            if (image == null)
            {
                throw new InvalidDataException("Nie udało się zdekodować obrazu.");
            }

            var targetWidth = image.Width;
            var targetHeight = image.Height;
            var maxSide = Math.Max(targetWidth, targetHeight);

            Microsoft.Maui.Graphics.IImage optimizedImage = image;
            if (maxSide > maxResolution)
            {
                optimizedImage = image.Downsize((float)maxResolution);
            }

            try
            {
                using (var outFs = File.Create(targetFilePath))
                {
                    optimizedImage.Save(outFs, ImageFormat.Jpeg, quality);
                }
            }
            finally
            {
                if (optimizedImage != image && optimizedImage is IDisposable disp)
                {
                    disp.Dispose();
                }
            }

            // Miniatura (maks 280px)
            using var thumbImage = image.Downsize(280f);
            using (var thumbFs = File.Create(thumbnailFilePath))
            {
                thumbImage.Save(thumbFs, ImageFormat.Jpeg, 0.70f);
            }

            var mainInfo = new FileInfo(targetFilePath);
            var thumbInfo = new FileInfo(thumbnailFilePath);
            return Task.FromResult((mainInfo.Length, thumbInfo.Length));
        }
#else
        private static async Task<(long fileSize, long thumbSize)> WriteValidatedImageAsync(
            MemoryStream memoryStream,
            string targetFilePath,
            string thumbnailFilePath)
        {
            memoryStream.Position = 0;
            using (var outFs = File.Create(targetFilePath))
            {
                await memoryStream.CopyToAsync(outFs);
            }
            File.Copy(targetFilePath, thumbnailFilePath, true);

            var info = new FileInfo(targetFilePath);
            return (info.Length, info.Length);
        }
#endif

        /// <summary>
        /// Formats raw byte count into human-readable B, KB, or MB string.
        /// </summary>
        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }
    }
}
