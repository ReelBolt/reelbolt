using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class MediaRangeTests
{
    [Theory]
    [InlineData("bytes=0-", MediaRangeKind.Partial, 0, 1000)]
    [InlineData("bytes=0-0", MediaRangeKind.Partial, 0, 1)]
    [InlineData("bytes=10-19", MediaRangeKind.Partial, 10, 10)]
    [InlineData("bytes=990-2000", MediaRangeKind.Partial, 990, 10)]
    [InlineData("bytes=999-", MediaRangeKind.Partial, 999, 1)]
    [InlineData("bytes=0-99999999999999999999999", MediaRangeKind.Partial, 0, 1000)]
    [InlineData("bytes=-10", MediaRangeKind.Partial, 990, 10)]
    [InlineData("bytes=-1000", MediaRangeKind.Partial, 0, 1000)]
    [InlineData("bytes=-5000", MediaRangeKind.Partial, 0, 1000)]
    [InlineData("BYTES=5-6", MediaRangeKind.Partial, 5, 2)]
    [InlineData(" bytes=5-6 ", MediaRangeKind.Partial, 5, 2)]
    public void A_satisfiable_range_resolves_to_its_start_and_length(string header, MediaRangeKind kind, long start, long length)
    {
        // When resolving against a 1000 byte file
        var result = MediaRange.Resolve([header], 1000);

        // Then it is the exact slice
        result.Should().Be(new MediaRangeResult(kind, start, length));
    }

    [Theory]
    [InlineData("bytes=1000-")]
    [InlineData("bytes=1000-1005")]
    [InlineData("bytes=2000-3000")]
    [InlineData("bytes=99999999999999999999999-")]
    [InlineData("bytes=-0")]
    [InlineData("bytes=-")]
    [InlineData("bytes=")]
    [InlineData("bytes=9-3")]
    [InlineData("bytes=5-4")]
    [InlineData("bytes=1-0")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=1-2-3")]
    [InlineData("bytes=+1-2")]
    [InlineData("bytes=1 -2")]
    [InlineData("bytes=0-1,5-9")]
    [InlineData("bytes=0-1, 5-")]
    [InlineData("bytes=,")]
    public void An_unsatisfiable_or_refused_range_is_416(string header)
    {
        MediaRange.Resolve([header], 1000).Kind.Should().Be(MediaRangeKind.Unsatisfiable);
    }

    [Theory]
    [InlineData("items=0-3")]
    [InlineData("pages")]
    [InlineData("")]
    public void An_unknown_unit_or_an_empty_header_is_ignored_and_the_whole_file_is_served(string header)
    {
        MediaRange.Resolve([header], 1000).Should().Be(new MediaRangeResult(MediaRangeKind.Whole, 0, 1000));
    }

    [Fact]
    public void No_header_serves_the_whole_file()
    {
        MediaRange.Resolve([], 1000).Should().Be(new MediaRangeResult(MediaRangeKind.Whole, 0, 1000));
    }

    [Fact]
    public void Two_range_headers_are_refused()
    {
        MediaRange.Resolve(["bytes=0-1", "bytes=5-6"], 1000).Kind.Should().Be(MediaRangeKind.Unsatisfiable);
    }

    [Theory]
    [InlineData("bytes=0-")]
    [InlineData("bytes=0-0")]
    [InlineData("bytes=-5")]
    public void Every_range_of_an_empty_file_is_416(string header)
    {
        MediaRange.Resolve([header], 0).Kind.Should().Be(MediaRangeKind.Unsatisfiable);
    }

    [Fact]
    public void An_empty_file_without_a_range_is_whole_and_empty()
    {
        MediaRange.Resolve([], 0).Should().Be(new MediaRangeResult(MediaRangeKind.Whole, 0, 0));
    }

    [Fact]
    public void A_range_never_resolves_past_the_end_for_any_size()
    {
        for (long size = 1; size <= 40; size++)
        {
            for (long a = 0; a <= size + 2; a++)
            {
                for (long b = a; b <= size + 2; b++)
                {
                    var result = MediaRange.Resolve([$"bytes={a}-{b}"], size);
                    if (a >= size)
                    {
                        result.Kind.Should().Be(MediaRangeKind.Unsatisfiable);
                        continue;
                    }

                    result.Kind.Should().Be(MediaRangeKind.Partial);
                    result.Start.Should().Be(a);
                    result.Length.Should().Be(Math.Min(b, size - 1) - a + 1);
                    (result.Start + result.Length).Should().BeLessThanOrEqualTo(size);
                }
            }
        }
    }
}
