#nullable enable
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>Every transition the compile can pick is a word the document holds, so a seam is never snapped to another word.</summary>
public class SeamWordCatalogueTests
{
    [Fact]
    public void Every_transition_the_compile_can_choose_is_a_word_of_the_document()
    {
        string[] names = [.. EditorTransitionCatalog.Presets.Select(p => p.Xfade), .. EditorTransitionCatalog.WhipPresets.Select(p => p.Xfade), "fade", "fadeblack", "hblur"];
        names.Where(n => !EditTimelineValidator.TransitionTypes.Contains(n)).Should().BeEmpty();
    }

    [Fact]
    public void The_words_the_primitives_accept_are_the_words_the_validator_accepts()
    {
        System.Reflection.FieldInfo field = typeof(TimelinePrimitives).GetField("TransitionTypes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        ((string[])field.GetValue(null)!).Should().BeEquivalentTo(EditTimelineValidator.TransitionTypes);
    }
}
