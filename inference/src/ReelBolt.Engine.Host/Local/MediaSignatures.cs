using ReelBolt.Shared.Storage;

namespace ReelBolt.Engine.Host.Local;

internal static class MediaSignatures
{
    public const int HeadBytes = 8192;

    private static readonly string[] IsoBoxes = ["ftyp", "wide", "mdat", "moov", "free", "skip", "pnot", "junk"];
    private static readonly uint[] BmpHeaders = [12, 40, 52, 56, 64, 108, 124];
    private static readonly int[] Mpeg1Layer1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
    private static readonly int[] Mpeg1Layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
    private static readonly int[] Mpeg1Layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Layer1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
    private static readonly int[] Mpeg2Layer23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] AdtsRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    public static bool IsTransportStream(FileStream stream) =>
        stream.Length > 0 && TransportStreamMimeSniffer.LooksLikeTransportStream(ReadHead(stream));

    public static bool Matches(string contentType, FileStream stream)
    {
        var head = ReadHead(stream);
        var length = stream.Length;
        return contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? IsImage(head, length) : IsAudioVideo(head, length);
    }

    private static byte[] ReadHead(FileStream stream)
    {
        var buffer = new byte[HeadBytes];
        stream.Position = 0;
        var read = 0;
        while (read < HeadBytes)
        {
            var count = stream.Read(buffer, read, HeadBytes - read);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        stream.Position = 0;
        return buffer[..read];
    }

    private static bool IsImage(byte[] head, long length) =>
        Starts(head, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
        || Starts(head, 0, 0xFF, 0xD8, 0xFF)
        || Starts(head, 0, "GIF87a"u8)
        || Starts(head, 0, "GIF89a"u8)
        || IsBmp(head)
        || (Starts(head, 0, "RIFF"u8) && Starts(head, 8, "WEBP"u8))
        || (IsoBox(head, length, "ftyp") && (Starts(head, 8, "avif"u8) || Starts(head, 8, "avis"u8)));

    private static bool IsAudioVideo(byte[] head, long length) =>
        IsoBox(head, length, null)
        || Starts(head, 0, 0x1A, 0x45, 0xDF, 0xA3)
        || Starts(head, 0, "OggS"u8)
        || Starts(head, 0, "fLaC"u8)
        || IsId3(head)
        || Starts(head, 0, "FLV"u8) && head.Length > 3 && head[3] == 1
        || Starts(head, 0, "MThd"u8) && Starts(head, 4, 0, 0, 0, 6)
        || Starts(head, 0, 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11)
        || Starts(head, 0, 0x00, 0x00, 0x01, 0xBA)
        || Starts(head, 0, 0x00, 0x00, 0x01, 0xB3)
        || (Starts(head, 0, "RIFF"u8) && (Starts(head, 8, "AVI "u8) || Starts(head, 8, "WAVE"u8)))
        || (Starts(head, 0, "FORM"u8) && (Starts(head, 8, "AIFF"u8) || Starts(head, 8, "AIFC"u8)))
        || IsMpegAudio(head)
        || IsAdts(head);

    private static bool IsoBox(byte[] head, long length, string? only)
    {
        if (head.Length < 8)
        {
            return false;
        }

        var size = ((long)head[0] << 24) | ((long)head[1] << 16) | ((long)head[2] << 8) | head[3];
        var kind = System.Text.Encoding.ASCII.GetString(head, 4, 4);
        if (only is not null ? kind != only : !IsoBoxes.Contains(kind, StringComparer.Ordinal))
        {
            return false;
        }

        return size switch
        {
            0 => kind == "mdat",
            1 => LargeSizeIsSane(head),
            _ => size >= 8 && size <= length,
        };
    }

    private static bool LargeSizeIsSane(byte[] head)
    {
        if (head.Length < 16)
        {
            return false;
        }

        ulong large = 0;
        for (var index = 8; index < 16; index++)
        {
            large = (large << 8) | head[index];
        }

        return large >= 16;
    }

    private static bool IsId3(byte[] head) =>
        Starts(head, 0, "ID3"u8) && head.Length >= 6 && head[3] is >= 2 and <= 4 && head[4] != 0xFF;

    private static bool IsBmp(byte[] head) =>
        Starts(head, 0, "BM"u8) && head.Length >= 18
        && BmpHeaders.Contains((uint)(head[14] | (head[15] << 8) | (head[16] << 16) | ((uint)head[17] << 24)));

    private static bool IsMpegAudio(byte[] head)
    {
        var first = MpegFrameLength(head, 0);
        return first > 0 && FollowedByFrame(head, first, MpegFrameLength);
    }

    private static bool IsAdts(byte[] head)
    {
        var first = AdtsFrameLength(head, 0);
        return first > 0 && FollowedByFrame(head, first, AdtsFrameLength);
    }

    private static bool FollowedByFrame(byte[] head, int first, Func<byte[], int, int> frameAt) =>
        first + 4 <= head.Length && frameAt(head, first) > 0;

    private static int MpegFrameLength(byte[] head, int at)
    {
        if (head.Length < at + 4 || head[at] != 0xFF || (head[at + 1] & 0xE0) != 0xE0)
        {
            return 0;
        }

        var version = (head[at + 1] >> 3) & 3;
        var layer = (head[at + 1] >> 1) & 3;
        var bitrateIndex = head[at + 2] >> 4;
        var rateIndex = (head[at + 2] >> 2) & 3;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return 0;
        }

        var mpeg1 = version == 3;
        var rate = (mpeg1 ? new[] { 44100, 48000, 32000 } : version == 2 ? new[] { 22050, 24000, 16000 } : new[] { 11025, 12000, 8000 })[rateIndex];
        var padding = (head[at + 2] >> 1) & 1;
        var table = layer == 3
            ? (mpeg1 ? Mpeg1Layer1 : Mpeg2Layer1)
            : layer == 2 ? (mpeg1 ? Mpeg1Layer2 : Mpeg2Layer23) : (mpeg1 ? Mpeg1Layer3 : Mpeg2Layer23);
        var bitrate = table[bitrateIndex] * 1000;
        return layer == 3
            ? ((12 * bitrate / rate) + padding) * 4
            : (layer == 1 && !mpeg1 ? 72 : 144) * bitrate / rate + padding;
    }

    private static int AdtsFrameLength(byte[] head, int at)
    {
        if (head.Length < at + 7 || head[at] != 0xFF || (head[at + 1] & 0xF6) != 0xF0)
        {
            return 0;
        }

        var rateIndex = (head[at + 2] >> 2) & 0xF;
        if (rateIndex >= AdtsRates.Length)
        {
            return 0;
        }

        var length = ((head[at + 3] & 3) << 11) | (head[at + 4] << 3) | (head[at + 5] >> 5);
        return length >= 7 ? length : 0;
    }

    private static bool Starts(byte[] head, int offset, params byte[] expected) =>
        Starts(head, offset, (ReadOnlySpan<byte>)expected);

    private static bool Starts(byte[] head, int offset, ReadOnlySpan<byte> expected) =>
        head.Length >= offset + expected.Length && head.AsSpan(offset, expected.Length).SequenceEqual(expected);
}
