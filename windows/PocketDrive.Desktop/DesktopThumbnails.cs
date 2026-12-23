using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using PocketDrive.Server;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace PocketDrive.Desktop;

internal static class DesktopThumbnails
{
    public static async Task<BackupThumbnail?> Create(string path, CancellationToken cancellationToken)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path).AsTask(cancellationToken);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.PicturesView, 256,
                ThumbnailOptions.ResizeThumbnail).AsTask(cancellationToken);
            if (thumbnail is null || thumbnail.Type == ThumbnailType.Icon || thumbnail.Size is 0 or > 1024 * 1024 ||
                thumbnail.ContentType is not ("image/jpeg" or "image/png" or "image/bmp" or "image/webp"))
                return null;
            using var reader = new DataReader(thumbnail);
            var length = (uint)thumbnail.Size;
            if (await reader.LoadAsync(length).AsTask(cancellationToken) != length)
                return null;
            var bytes = new byte[length];
            reader.ReadBytes(bytes);
            if (thumbnail.ContentType == "image/bmp")
            {
                // The Windows thumbnail cache often provides uncompressed BMP data.
                using var source = new MemoryStream(bytes, writable: false);
                var frame = BitmapFrame.Create(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var encoder = new JpegBitmapEncoder { QualityLevel = 80 };
                encoder.Frames.Add(frame);
                using var compressed = new MemoryStream();
                encoder.Save(compressed);
                return new BackupThumbnail(compressed.ToArray(), "image/jpeg");
            }
            return new BackupThumbnail(bytes, thumbnail.ContentType);
        }
        catch (COMException)
        {
            return null;
        }
    }
}
