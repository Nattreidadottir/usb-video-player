using Usb3Video.Core.Models;

namespace Usb3Video.Core.Contracts;

/// <summary>Host services used by the standby gallery window (implemented by the application layer).</summary>
public interface IStandbyGalleryHost
{
    IReadOnlyList<StandbyItem> StandbyItems { get; }
    string ActiveStandbyId { get; }
    string GetStandbyThumbnailPath(StandbyItem item);
    string GetBuiltinStandbyThumbnailPath();
    string? GetStandbyMediaPath(StandbyItem item);

    /// <summary>Copies/imports a file into the standby library and creates its thumbnail. Returns null and an error on failure.</summary>
    StandbyItem? ImportStandbyFile(string sourcePath, out string? error);
    bool RemoveStandbyItem(string id);

    /// <summary>Applies an item as active standby; empty string selects the built-in standby artwork.</summary>
    void ApplyStandby(string itemId);
}
