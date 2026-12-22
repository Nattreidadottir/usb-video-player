using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;
using Usb3Video.Core.Services;

namespace Usb3Video.App.Services;

/// <summary>
/// Persistent standby-media library. Imported files are copied into the application's standby
/// data directory so history thumbnails and quick re-apply keep working if the original is moved.
/// </summary>
public sealed class StandbyLibrary
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly IAppLog _log;
    private readonly string _filesDirectory;
    private readonly string _thumbnailsDirectory;
    private readonly string _indexFile;
    private readonly object _gate = new();
    private readonly List<StandbyItem> _items = new();

    public StandbyLibrary(IAppLog log)
        : this(log, AppPaths.StandbyFilesDirectory, AppPaths.StandbyThumbnailsDirectory, AppPaths.StandbyIndexFile)
    {
    }

    public StandbyLibrary(IAppLog log, string filesDirectory, string thumbnailsDirectory, string indexFile)
    {
        _log = log;
        _filesDirectory = filesDirectory;
        _thumbnailsDirectory = thumbnailsDirectory;
        _indexFile = indexFile;
        Load();
    }

    public string FilesDirectory => _filesDirectory;
    public string ThumbnailsDirectory => _thumbnailsDirectory;

    public IReadOnlyList<StandbyItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    public StandbyItem? Find(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_gate) return _items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
    }

    public string? GetMediaPath(StandbyItem item)
    {
        if (item is null || string.IsNullOrEmpty(item.StoredFileName)) return null;
        var path = Path.Combine(_filesDirectory, Path.GetFileName(item.StoredFileName));
        return File.Exists(path) ? path : null;
    }

    public string GetThumbnailPath(StandbyItem item)
    {
        if (item is null || string.IsNullOrEmpty(item.ThumbnailFileName)) return "";
        var path = Path.Combine(_thumbnailsDirectory, Path.GetFileName(item.ThumbnailFileName));
        return File.Exists(path) ? path : "";
    }

    public StandbyItem? Import(string sourcePath, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                error = "找不到所选文件";
                return null;
            }
            if (!StandbyMediaTypes.IsSupported(sourcePath))
            {
                error = "不支持该文件类型，请选择常见图片、GIF 或视频文件";
                return null;
            }
            Directory.CreateDirectory(_filesDirectory);
            Directory.CreateDirectory(_thumbnailsDirectory);
            var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            var id = Guid.NewGuid().ToString("N");
            var fileName = id + extension;
            var destination = Path.Combine(_filesDirectory, fileName);
            File.Copy(sourcePath, destination, overwrite: false);

            var kind = StandbyMediaTypes.KindFromPath(sourcePath);
            var item = new StandbyItem
            {
                Id = id,
                DisplayName = Path.GetFileName(sourcePath),
                StoredFileName = fileName,
                OriginalPath = sourcePath,
                Kind = kind,
                Extension = extension,
                AddedAt = DateTimeOffset.Now,
            };
            var thumbName = id + ".png";
            if (TryCreateThumbnail(destination, kind, Path.Combine(_thumbnailsDirectory, thumbName)))
                item.ThumbnailFileName = thumbName;

            lock (_gate)
            {
                _items.Insert(0, item);
                SaveLocked();
            }
            _log.Info($"待机画面已添加：{item.DisplayName}（{kind}）");
            return item;
        }
        catch (Exception ex)
        {
            error = "添加待机画面失败：" + ex.Message;
            _log.Warn(error);
            return null;
        }
    }

    public bool Remove(string id)
    {
        StandbyItem? removed;
        lock (_gate)
        {
            removed = _items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
            if (removed is null) return false;
            _items.Remove(removed);
            SaveLocked();
        }
        TryDelete(Path.Combine(_filesDirectory, Path.GetFileName(removed.StoredFileName)));
        if (!string.IsNullOrEmpty(removed.ThumbnailFileName))
            TryDelete(Path.Combine(_thumbnailsDirectory, Path.GetFileName(removed.ThumbnailFileName)));
        _log.Info($"待机画面已从历史移除：{removed.DisplayName}");
        return true;
    }

    private void Load()
    {
        try
        {
            Directory.CreateDirectory(_filesDirectory);
            Directory.CreateDirectory(_thumbnailsDirectory);
            if (!File.Exists(_indexFile)) return;
            var json = File.ReadAllText(_indexFile);
            var loaded = JsonSerializer.Deserialize<List<StandbyItem>>(json, JsonOptions) ?? new List<StandbyItem>();
            var changed = false;
            lock (_gate)
            {
                foreach (var item in loaded)
                {
                    if (item is null || string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.StoredFileName)) continue;
                    item.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.StoredFileName : item.DisplayName;
                    item.StoredFileName = Path.GetFileName(item.StoredFileName);
                    item.ThumbnailFileName = Path.GetFileName(item.ThumbnailFileName ?? "");
                    item.OriginalPath ??= "";
                    item.Extension ??= "";
                    if (!File.Exists(Path.Combine(_filesDirectory, item.StoredFileName)))
                    {
                        changed = true;
                        continue;
                    }
                    if (item.ThumbnailFileName == "" || !File.Exists(Path.Combine(_thumbnailsDirectory, item.ThumbnailFileName)))
                    {
                        item.ThumbnailFileName = "";
                        changed = true;
                    }
                    _items.Add(item);
                }
                if (changed) SaveLocked();
            }
            _log.Info($"待机画面历史已加载：{_items.Count} 项");
        }
        catch (Exception ex)
        {
            _log.Warn("读取待机画面历史失败，将使用空列表：" + ex.Message);
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_indexFile)!);
            var json = JsonSerializer.Serialize(_items, JsonOptions);
            File.WriteAllText(_indexFile, json);
        }
        catch (Exception ex)
        {
            _log.Warn("保存待机画面历史失败：" + ex.Message);
        }
    }

    private bool TryCreateThumbnail(string mediaPath, StandbyMediaKind kind, string thumbnailPath)
    {
        if (kind == StandbyMediaKind.Video) return false; // video tiles use a film/reel placeholder
        try
        {
            var sequence = StandbyImageSequence.Load(mediaPath);
            var frame = sequence.Frames[0];
            var source = BitmapSource.Create(sequence.Width, sequence.Height, 96, 96, PixelFormats.Bgra32, null, frame.Bgra, sequence.Width * 4);
            var scale = Math.Min(320.0 / sequence.Width, 180.0 / sequence.Height);
            scale = Math.Min(scale, 1.0);
            BitmapSource scaled = scale < 1.0
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(scaled));
            using var file = new FileStream(thumbnailPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            encoder.Save(file);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"生成待机画面缩略图失败（{Path.GetFileName(mediaPath)}）：{ex.Message}");
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
