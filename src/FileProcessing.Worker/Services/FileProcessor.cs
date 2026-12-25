using System.IO.Compression;
using FileProcessing.Shared.Models;
using FileProcessing.Shared.Storage;
using SkiaSharp;

namespace FileProcessing.Worker.Services;

public class FileProcessor(StoragePaths storage)
{
    private const int ThumbnailSize = 200;

    public async Task<string> ProcessAsync(string storedFileName, ProcessingType type, CancellationToken ct)
    {
        var inputPath = storage.Upload(storedFileName);
        if (!File.Exists(inputPath))
            throw new FileNotFoundException($"Không tìm thấy file gốc: {inputPath}");

        var resultName = type switch
        {
            ProcessingType.Thumbnail => await CreateThumbnailAsync(inputPath, ct),
            ProcessingType.Compress  => await CompressAsync(inputPath, ct),
            _ => throw new NotSupportedException($"Không hỗ trợ kiểu xử lý {type}.")
        };
        return $"results/{resultName}";
    }

    private async Task<string> CreateThumbnailAsync(string inputPath, CancellationToken ct)
    {
        var resultName = $"{Path.GetFileNameWithoutExtension(inputPath)}_thumb.jpg";

        using var original = SKBitmap.Decode(inputPath)
            ?? throw new InvalidOperationException("File không phải là ảnh hợp lệ, không tạo được thumbnail.");

        // Giữ đúng tỉ lệ, cạnh dài nhất = ThumbnailSize
        var scale = Math.Min(1f, (float)ThumbnailSize / Math.Max(original.Width, original.Height));
        var info = new SKImageInfo(Math.Max(1, (int)(original.Width * scale)), Math.Max(1, (int)(original.Height * scale)));

        using var resized = original.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidOperationException("Không resize được ảnh.");
        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);

        await using var output = File.Create(storage.Result(resultName));
        data.SaveTo(output);

        return resultName;
    }

    private async Task<string> CompressAsync(string inputPath, CancellationToken ct)
    {
        var resultName = $"{Path.GetFileName(inputPath)}.gz";

        await using var input = File.OpenRead(inputPath);
        await using var output = File.Create(storage.Result(resultName));
        await using var gzip = new GZipStream(output, CompressionLevel.Optimal);
        await input.CopyToAsync(gzip, ct);

        return resultName;
    }
}
