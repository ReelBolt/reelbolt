using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

public class SafeMediaExtensionsTests
{
    [Fact]
    public void The_media_extension_allowlist_cannot_be_changed_from_outside()
    {
        ICollection<string> set = (ICollection<string>)SafeMediaExtensions.MediaExtensions;

        set.IsReadOnly.Should().BeTrue();
        Action add = () => set.Add(".m3u8");
        add.Should().Throw<NotSupportedException>();
        SafeMediaExtensions.MediaExtensions.Should().NotContain(".m3u8");
        SafeMediaExtensions.SafeExtension("playlist.m3u8").Should().Be(SafeMediaExtensions.NeutralExtension);
    }

    [Fact]
    public void The_allowlist_is_not_a_mutable_hash_set()
    {
        SafeMediaExtensions.MediaExtensions.Should().NotBeOfType<HashSet<string>>();
    }

    [Theory]
    [InlineData("a/b/clip.MP4", ".MP4")]
    [InlineData("a/b/clip.m3u8", ".bin")]
    [InlineData("a/b/clip.ffconcat", ".bin")]
    [InlineData("a/b/clip", "")]
    public void A_storage_key_keeps_only_a_known_media_extension(string key, string expected)
    {
        SafeMediaExtensions.SafeExtension(key).Should().Be(expected);
    }
}
