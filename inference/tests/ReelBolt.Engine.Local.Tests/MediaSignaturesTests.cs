using System.Text;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class MediaSignaturesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "reelbolt-sig-" + Guid.NewGuid().ToString("N"));

    public MediaSignaturesTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public static IEnumerable<object[]> Positives() => Cases().Where(c => (bool)c[3]).Select(c => c[..3]);

    public static IEnumerable<object[]> Negatives() => Cases().Where(c => !(bool)c[3]).Select(c => c[..3]);

    [Theory]
    [MemberData(nameof(Positives))]
    public void A_real_signature_is_served_inline_with_its_type(string label, string name, byte[] bytes)
    {
        var served = Serve(name, bytes);

        served.Inline.Should().BeTrue(label);
        served.ContentType.Should().NotBe("application/octet-stream", label);
    }

    [Theory]
    [MemberData(nameof(Negatives))]
    public void A_signature_that_is_off_by_one_byte_or_is_text_is_an_octet_stream(string label, string name, byte[] bytes)
    {
        var served = Serve(name, bytes);

        served.Inline.Should().BeFalse(label);
        served.ContentType.Should().Be("application/octet-stream", label);
    }

    [Theory]
    [InlineData("a.mp4")]
    [InlineData("a.mp3")]
    [InlineData("a.m4a")]
    [InlineData("a.aac")]
    [InlineData("a.png")]
    [InlineData("a.ts")]
    public void Text_with_any_byte_order_mark_is_never_media(string name)
    {
        foreach (var text in new[] { "<svg xmlns='http://www.w3.org/2000/svg'/>", " <html></html>", "<?xml version='1.0'?><x/>", "\t\r\n <svg/>", "x" })
        {
            foreach (var bytes in new[]
            {
                Pad([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)], 1000),
                [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)],
                Pad([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)], 1000),
                [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)],
                [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)],
            })
            {
                Serve(name, bytes).Inline.Should().BeFalse($"{name} {text}");
            }
        }
    }

    [Fact]
    public void An_empty_file_and_a_one_byte_file_are_octet_streams_for_every_family()
    {
        foreach (var name in new[] { "a.mp4", "a.mp3", "a.png", "a.ts", "a.m2ts", "a.aac" })
        {
            Serve(name, []).Inline.Should().BeFalse(name);
            Serve(name, [0xFF]).Inline.Should().BeFalse(name);
        }
    }

    [Fact]
    public void A_transport_stream_is_typed_video_mp2t_whatever_the_extension_map_says()
    {
        Serve("a.mts", Ts(5, 188, 0)).ContentType.Should().Be("video/mp2t");
        Serve("a.m2ts", Ts(5, 192, 4)).ContentType.Should().Be("video/mp2t");
        Serve("a.ts", Ts(5, 188, 0)).ContentType.Should().Be("video/mp2t");
    }

    [Theory]
    [InlineData("a.html")]
    [InlineData("a.svg")]
    [InlineData("a.xml")]
    [InlineData("a.js")]
    [InlineData("a.txt")]
    [InlineData("a.bin")]
    [InlineData("a")]
    [InlineData("a.pdf")]
    public void Signature_valid_media_bytes_under_a_non_passive_extension_are_an_octet_stream_attachment(string name)
    {
        foreach (var bytes in new[] { Box("ftyp", 24), Pad([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), Mp3(), Pad("OggS"u8.ToArray()) })
        {
            var served = Serve(name, bytes);

            served.Inline.Should().BeFalse(name);
            served.ContentType.Should().Be("application/octet-stream", name);
        }
    }

    [Fact]
    public void An_image_extension_with_audio_or_video_bytes_and_the_reverse_is_an_octet_stream()
    {
        Serve("a.png", Box("ftyp", 24)).Inline.Should().BeFalse();
        Serve("a.mp4", Pad([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])).Inline.Should().BeFalse();
    }

    [Fact]
    public void Utf16_text_shaped_into_two_valid_mpeg_frames_is_served_as_the_rule_says()
    {
        var text = "\uFEFF" + "a" + new string('x', 102) + "\uFEFF" + "a" + new string('y', 300);
        var bytes = Encoding.Unicode.GetBytes(text);

        var served = Serve("a.mp3", bytes);

        served.ContentType.Should().Be("audio/mpeg");
        served.Inline.Should().BeTrue();
    }

    private ServedMedia Serve(string name, byte[] bytes)
    {
        var path = Path.Combine(_directory, Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        File.WriteAllBytes(path, bytes);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read);
        return MediaTypes.Serve(name, stream);
    }

    private static IEnumerable<object[]> Cases()
    {
        var cases = new List<(string Label, string Name, byte[] Bytes, bool Inline)>();
        void Add(string label, string name, byte[] good, byte[] bad)
        {
            cases.Add((label, name, good, true));
            cases.Add((label + " one byte off", name, bad, false));
        }

        Add("ftyp", "a.mp4", Box("ftyp", 24), Box("ftyq", 24));
        Add("ftyp m4a", "a.m4a", Box("ftyp", 24), Box("gtyp", 24));
        foreach (var kind in new[] { "wide", "mdat", "moov", "free", "skip", "pnot", "junk" })
        {
            Add(kind, "a.mov", Box(kind, 32), Box(kind[..3] + (char)(kind[3] + 1), 32));
        }

        cases.Add(("moov larger than the file", "a.mov", Box("moov", 5000, 1000), false));
        cases.Add(("box smaller than its header", "a.mov", Box("moov", 4, 1000), false));
        cases.Add(("mdat size 0 to end of file", "a.mov", Pad([0, 0, 0, 0, 0x6D, 0x64, 0x61, 0x74]), true));
        cases.Add(("moov size 0", "a.mov", Pad([0, 0, 0, 0, 0x6D, 0x6F, 0x6F, 0x76]), false));
        cases.Add(("mdat 64-bit size", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0x10, 0, 0, 0]), true));
        cases.Add(("mdat 64-bit size beyond the file", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 1, 0, 0, 0, 0]), true));
        cases.Add(("mdat 64-bit size below 16", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0, 0, 0, 0x0F]), false));
        cases.Add(("mdat 64-bit size cut off", "a.mov", [0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0], false));
        cases.Add(("mdat 64-bit size with an unknown type", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x75, 0, 0, 0, 0, 0x10, 0, 0, 0]), false));
        cases.Add(("opus", "a.opus", Pad([.. "OggS"u8.ToArray(), 0, 2, .. new byte[20], .. "OpusHead"u8.ToArray()]), true));
        cases.Add(("opus one byte off", "a.opus", Pad([.. "OggT"u8.ToArray(), 0, 2, .. new byte[20], .. "OpusHead"u8.ToArray()]), false));
        Add("ebml", "a.webm", Pad([0x1A, 0x45, 0xDF, 0xA3]), Pad([0x1A, 0x45, 0xDF, 0xA4]));
        Add("ogg", "a.ogg", Pad("OggS"u8.ToArray()), Pad("OggT"u8.ToArray()));
        Add("flac", "a.flac", Pad("fLaC"u8.ToArray()), Pad("fLaD"u8.ToArray()));
        Add("id3", "a.mp3", Pad([0x49, 0x44, 0x33, 3, 0, 0]), Pad([0x49, 0x44, 0x33, 5, 0, 0]));
        Add("id3 text", "a.mp3", Pad([0x49, 0x44, 0x33, 4, 0, 0]), Pad([0x49, 0x45, 0x33, 4, 0, 0]));
        Add("mp3 frames", "a.mp3", Mp3(), BreakAt(Mp3(), 417));
        Add("mp3 sampling index", "a.mp3", Mp3(), SetAt(Mp3(), 2, 0x9C));
        Add("mp3 bitrate index", "a.mp3", Mp3(), SetAt(Mp3(), 2, 0xF0));
        Add("mp3 free bitrate", "a.mp3", Mp3(), SetAt(Mp3(), 2, 0x00));
        Add("mp3 reserved layer", "a.mp3", Mp3(), SetAt(Mp3(), 1, 0xF9));
        Add("mp3 reserved version", "a.mp3", Mp3(), SetAt(Mp3(), 1, 0xEB));
        Add("mpeg-2 layer III 22.05 kHz", "a.mp3", Frames([0xFF, 0xF3, 0x80, 0x00], 208), Frames([0xFF, 0xF3, 0x80, 0x00], 209));
        Add("mpeg-2 layer III 24 kHz", "a.mp3", Frames([0xFF, 0xF3, 0x84, 0x00], 192), Frames([0xFF, 0xF3, 0x84, 0x00], 193));
        Add("mpeg-2 layer III 16 kHz", "a.mp3", Frames([0xFF, 0xF3, 0x88, 0x00], 288), Frames([0xFF, 0xF3, 0x88, 0x00], 289));
        Add("mpeg-2 layer II", "a.mp3", Frames([0xFF, 0xF5, 0x80, 0x00], 417), Frames([0xFF, 0xF5, 0x80, 0x00], 418));
        Add("mpeg-2 layer I", "a.mp3", Frames([0xFF, 0xF7, 0x80, 0x00], 276), Frames([0xFF, 0xF7, 0x80, 0x00], 277));
        Add("mpeg-2.5 layer III 11.025 kHz", "a.mp3", Frames([0xFF, 0xE3, 0x80, 0x00], 417), Frames([0xFF, 0xE3, 0x80, 0x00], 418));
        Add("mpeg-2.5 layer III 12 kHz", "a.mp3", Frames([0xFF, 0xE3, 0x84, 0x00], 384), Frames([0xFF, 0xE3, 0x84, 0x00], 385));
        Add("mpeg-2.5 layer III 8 kHz", "a.mp3", Frames([0xFF, 0xE3, 0x88, 0x00], 576), Frames([0xFF, 0xE3, 0x88, 0x00], 577));
        Add("mpeg-1 padding bit", "a.mp3", Frames([0xFF, 0xFB, 0x92, 0x00], 418), Frames([0xFF, 0xFB, 0x92, 0x00], 417));
        Add("mpeg reserved version", "a.mp3", Frames([0xFF, 0xE3, 0x80, 0x00], 417), Frames([0xFF, 0xEB, 0x80, 0x00], 417));
        Add("mpeg-1 layer I padding bit", "a.mp3", Frames([0xFF, 0xFF, 0x92, 0x00], 316), Frames([0xFF, 0xFF, 0x92, 0x00], 312));
        Add("mpeg-1 frame sync bits", "a.mp3", Mp3(), SetAt(Mp3(), 1, 0xDB));
        Add("mpeg-1 version bits", "a.mp3", Mp3(), SetAt(Mp3(), 1, 0xF3));
        Add("id3 revision", "a.mp3", Pad([0x49, 0x44, 0x33, 3, 0, 0]), Pad([0x49, 0x44, 0x33, 3, 0xFF, 0]));
        Add("mdat 64-bit size of exactly 16", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0, 0, 0, 0x10]), Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0, 0, 0, 0x0F]));
        Add("mdat 64-bit box in a file of exactly 16 bytes", "a.mov", Pad([0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0, 0, 0, 0x10], 16), [0, 0, 0, 1, 0x6D, 0x64, 0x61, 0x74, 0, 0, 0, 0, 0, 0, 0]);
        Add("adts length of exactly 7", "a.aac", AdtsOf([0xFF, 0xF1, 0x50, 0x80, 0x00, 0xE0, 0x00]), AdtsOf([0xFF, 0xF1, 0x50, 0x80, 0x00, 0xC0]));
        Add("adts layer bits 00", "a.aac", AdtsOf([0xFF, 0xF1, 0xF0, 0x80, 0x00, 0xE0, 0x00]), AdtsOf([0xFF, 0xF3, 0xF0, 0x80, 0x00, 0xE0, 0x00]));
        Add("adts layer bits 10", "a.aac", AdtsOf([0xFF, 0xF1, 0xF0, 0x80, 0x00, 0xE0, 0x00]), AdtsOf([0xFF, 0xF5, 0xF0, 0x80, 0x00, 0xE0, 0x00]));
        Add("adts layer bits 11", "a.aac", AdtsOf([0xFF, 0xF1, 0xF0, 0x80, 0x00, 0xE0, 0x00]), AdtsOf([0xFF, 0xF7, 0xF0, 0x80, 0x00, 0xE0, 0x00]));
        Add("adts", "a.aac", Adts(), BreakAt(Adts(), 100));
        Add("adts rate index", "a.aac", Adts(), SetAt(Adts(), 2, 0x3C));
        Add("adts short frame", "a.aac", Adts(), SetAt(SetAt(Adts(), 4, 0), 3, 0x80));
        Add("flv", "a.flv", Pad([0x46, 0x4C, 0x56, 1]), Pad([0x46, 0x4C, 0x56, 2]));
        Add("midi", "a.mid", Pad([0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 6]), Pad([0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 7]));
        Add("asf", "a.wmv", Pad([0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11]), Pad([0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x12]));
        Add("mpeg ps", "a.mpg", Pad([0, 0, 1, 0xBA]), Pad([0, 0, 1, 0xBB]));
        Add("mpeg video", "a.mpeg", Pad([0, 0, 1, 0xB3]), Pad([0, 0, 1, 0xB4]));
        Add("avi", "a.avi", Riff("AVI "), Riff("AVJ "));
        Add("wave", "a.wav", Riff("WAVE"), Riff("WAVF"));
        Add("aiff", "a.aif", Pad("FORM\0\0\0\0AIFF"u8.ToArray()), Pad("FORM\0\0\0\0AIFG"u8.ToArray()));
        Add("png", "a.png", Pad([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), Pad([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0B]));
        Add("jpeg", "a.jpg", Pad([0xFF, 0xD8, 0xFF, 0xE0]), Pad([0xFF, 0xD8, 0xFE, 0xE0]));
        Add("gif87", "a.gif", Pad("GIF87a"u8.ToArray()), Pad("GIF88a"u8.ToArray()));
        Add("gif89", "a.gif", Pad("GIF89a"u8.ToArray()), Pad("GIF90a"u8.ToArray()));
        Add("bmp", "a.bmp", Bmp(40), Bmp(41));
        Add("webp", "a.webp", Riff("WEBP"), Riff("WEBQ"));
        Add("avif", "a.avif", Pad([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66]), Pad([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x67]));
        Add("avis", "a.avif", Pad([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x73]), Pad([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x74]));
        Add("ts", "a.ts", Ts(5, 188, 0), BreakAt(Ts(5, 188, 0), 188));
        Add("mts", "a.mts", Ts(5, 188, 0), BreakAt(Ts(5, 188, 0), 188));
        Add("m2ts", "a.m2ts", Ts(5, 192, 4), BreakAt(Ts(5, 192, 4), 196));
        cases.Add(("typescript text", "a.ts", Encoding.UTF8.GetBytes("const x: number = 1;\nexport default x;\n"), false));
        cases.Add(("typescript text starting with G", "a.mts", Encoding.UTF8.GetBytes("G" + new string('x', 400)), false));
        cases.Add(("one packet only", "a.ts", Ts(1, 188, 0), false));
        return cases.Select(c => new object[] { c.Label, c.Name, c.Bytes, c.Inline });
    }

    private static byte[] Pad(byte[] head, int size = 1000) => [.. head, .. new byte[Math.Max(0, size - head.Length)]];

    private static byte[] Box(string kind, int boxSize, int fileSize = 1000)
    {
        byte[] head = [(byte)(boxSize >> 24), (byte)(boxSize >> 16), (byte)(boxSize >> 8), (byte)boxSize, .. Encoding.ASCII.GetBytes(kind)];
        return Pad([.. head, .. Encoding.ASCII.GetBytes("mp42")], fileSize);
    }

    private static byte[] Riff(string kind) => Pad([.. "RIFF\0\0\0\0"u8.ToArray(), .. Encoding.ASCII.GetBytes(kind)]);

    private static byte[] Bmp(byte dib) => Pad([0x42, 0x4D, 0, 0, 0, 0, 0, 0, 0, 0, 0x36, 0, 0, 0, dib, 0, 0, 0]);

    private static byte[] Mp3(int frames = 3)
    {
        var bytes = new List<byte>();
        for (var index = 0; index < frames; index++)
        {
            bytes.AddRange([0xFF, 0xFB, 0x90, 0x00]);
            bytes.AddRange(new byte[413]);
        }

        return [.. bytes];
    }

    private static byte[] Frames(byte[] header, int length, int count = 3)
    {
        var bytes = new List<byte>();
        for (var index = 0; index < count; index++)
        {
            bytes.AddRange(header);
            bytes.AddRange(new byte[length - header.Length]);
        }

        return [.. bytes];
    }

    private static byte[] AdtsOf(byte[] frame) => [.. frame, .. frame, .. frame, .. new byte[8]];

    private static byte[] Adts(int frames = 3)
    {
        var bytes = new List<byte>();
        for (var index = 0; index < frames; index++)
        {
            bytes.AddRange([0xFF, 0xF1, 0x50, 0x80, 0x0C, 0x9F, 0xFC]);
            bytes.AddRange(new byte[93]);
        }

        return [.. bytes];
    }

    private static byte[] Ts(int packets, int stride, int offset)
    {
        var bytes = new byte[offset + (packets * stride)];
        for (var index = 0; index < packets; index++)
        {
            bytes[offset + (index * stride)] = 0x47;
        }

        return bytes;
    }

    private static byte[] SetAt(byte[] bytes, int index, byte value)
    {
        var copy = (byte[])bytes.Clone();
        copy[index] = value;
        return copy;
    }

    private static byte[] BreakAt(byte[] bytes, int index) => SetAt(bytes, index, (byte)(bytes[index] ^ 0xFF));
}
