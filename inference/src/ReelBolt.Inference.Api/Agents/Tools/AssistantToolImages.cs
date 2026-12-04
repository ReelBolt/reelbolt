namespace ReelBolt.Inference.Api.Agents.Tools;

/// <summary>
/// The frames a tool hands to the connected MCP assistant as image content (F11). The MCP tool-call route opens a slot
/// around one call; a tool that looked at frames offers the JPEGs it already read. With no slot open (the in-app chat,
/// the REST twins) an offer is dropped, so frames never enter a chat model's context through this path and no tool needs
/// to know which surface called it. The slot bounds the count and the total bytes, so one result stays small.
/// </summary>
internal static class AssistantToolImages
{
    /// <summary>Most images one result carries.</summary>
    internal const int MaxImages = 6;

    /// <summary>Most raw JPEG bytes one result carries in all (about 1.2 MB once base64-encoded).</summary>
    internal const long MaxTotalBytes = 900_000;

    private static readonly AsyncLocal<Slot?> Current = new();

    internal sealed class Slot
    {
        private readonly List<(byte[] Data, string MimeType)> _images = [];
        private long _bytes;

        public IReadOnlyList<(byte[] Data, string MimeType)> Images => _images;

        internal bool TryAdd(byte[] data, string mimeType)
        {
            if (_images.Count >= MaxImages || _bytes + data.Length > MaxTotalBytes)
                return false;
            _images.Add((data, mimeType));
            _bytes += data.Length;
            return true;
        }
    }

    /// <summary>Opens the slot for the calling flow; the route reads <see cref="Slot.Images"/> after the tool returns.</summary>
    internal static Slot Begin()
    {
        Slot slot = new();
        Current.Value = slot;
        return slot;
    }

    /// <summary>True when a slot is open, i.e. the caller can show images.</summary>
    internal static bool IsOpen => Current.Value is not null;

    /// <summary>Adds one JPEG; false (and nothing added) when no slot is open or the count or byte bound is reached.</summary>
    internal static bool Offer(byte[] jpeg, string mimeType = "image/jpeg") =>
        Current.Value is { } slot && slot.TryAdd(jpeg, mimeType);
}
