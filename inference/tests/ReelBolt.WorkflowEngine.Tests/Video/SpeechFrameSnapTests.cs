using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video;

public sealed class SpeechFrameSnapTests
{
    private static (double Start, double End) Word(double start, double end) => (start, end);

    [Fact]
    public void An_end_that_rounds_up_into_the_next_word_rounds_down_instead()
    {
        // Given a word starting a hair after a pause cut at 18.14 s on a 30 fps clip
        // When the span snaps to frames
        (long start, long end) = SpeechFrameSnap.Frames(12.0, 18.14, 30, 1, [Word(18.147, 18.38)]);

        // Then the end frame stays before the word
        start.Should().Be(360);
        end.Should().Be(544);
    }

    [Fact]
    public void A_start_that_rounds_down_into_the_previous_word_rounds_up_instead()
    {
        // Given a word ending a hair before a pause cut at 12.02 s
        // When the span snaps to frames
        (long start, long end) = SpeechFrameSnap.Frames(12.02, 18.0, 30, 1, [Word(11.8, 12.01)]);

        // Then the start frame stays after the word
        start.Should().Be(361);
        end.Should().Be(540);
    }

    [Fact]
    public void Edges_outside_every_word_round_the_usual_way()
    {
        // Given no word near the edges
        // When the span snaps to frames
        (long start, long end) = SpeechFrameSnap.Frames(1.01, 2.01, 30, 1, [Word(5, 6)]);

        // Then the start rounds down and the end rounds up
        (start, end).Should().Be((30L, 61L));
    }

    [Fact]
    public void A_gap_shorter_than_a_frame_moves_the_edge_to_the_nearest_frame_outside_the_words()
    {
        // Given two words with a 6 ms pause between them on a 30 fps clip
        // When the span ending in that pause snaps to frames
        (long _, long end) = SpeechFrameSnap.Frames(70.0, 79.987, 30, 1, [Word(79.767, 79.984), Word(79.99, 80.202)]);

        // Then the end frame moves out of both words
        end.Should().Be(2393);
    }
}
