#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Editing.Proposals;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class RecutRegexTimeoutTests
{
    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static T Forced<T>(string operation, Func<T> act, CapturingLogger? log = null)
    {
        ILogger previous = RecutRequestIntent.Logger;
        if (log is not null) RecutRequestIntent.Logger = log;
        RecutRequestIntent.ForceTimeout = op => op == operation;
        try { return act(); }
        finally
        {
            RecutRequestIntent.ForceTimeout = null;
            RecutRequestIntent.Logger = previous;
        }
    }

    [Fact]
    public void Backtracking_patterns_use_a_generous_two_second_timeout() =>
        RecutRequestIntent.BacktrackingTimeout.Should().Be(TimeSpan.FromSeconds(2));

    [Theory]
    [InlineData("cut all the silences", RecutOpClass.Cut, RecutTarget.Silence)]
    [InlineData("remove the silences", RecutOpClass.Cut, RecutTarget.Silence)]
    [InlineData("taglia i silenzi", RecutOpClass.Cut, RecutTarget.Silence)]
    [InlineData("cut the ums and uhs", RecutOpClass.Cut, RecutTarget.Fillers)]
    [InlineData("trim the pauses", RecutOpClass.Cut, RecutTarget.Silence)]
    [InlineData("cut all the spoken words", RecutOpClass.Cut, RecutTarget.Speech)]
    public void Forced_timeout_in_Classify_still_reads_the_plain_request(string brief, RecutOpClass op, RecutTarget target)
    {
        CapturingLogger log = new();
        Forced(nameof(RecutRequestIntent.Classify), () => RecutRequestIntent.Classify(brief), log).Should().Be((op, target));
        RecutRequestIntent.Classify(brief).Should().Be((op, target));
        log.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("Classify") && !e.Message.Contains(brief));
    }

    [Theory]
    [InlineData("leave the silences")]
    [InlineData("don't touch the pauses")]
    public void Forced_timeout_in_Classify_keeps_a_keep_request_from_cutting(string brief) =>
        Forced(nameof(RecutRequestIntent.Classify), () => RecutRequestIntent.Classify(brief).OpClass).Should().BeNull();

    [Fact]
    public void Forced_timeout_in_Classify_does_not_turn_an_audio_removal_into_a_cut() =>
        Forced(nameof(RecutRequestIntent.Classify), () => RecutRequestIntent.Classify("remove the camera audio")).Should().Be(((RecutOpClass?)null, (RecutTarget?)null));

    [Theory]
    [InlineData("cut all the silences", RecutTarget.Silence, true)]
    [InlineData("remove the silences", RecutTarget.Silence, true)]
    [InlineData("remove the silences except the intro", RecutTarget.Silence, false)]
    [InlineData("remove the silences in the second act", RecutTarget.Silence, false)]
    [InlineData("cut the part where I mention prices", RecutTarget.Speech, false)]
    public void Forced_timeout_in_IsUnscoped_keeps_the_plain_request_unscoped(string brief, RecutTarget target, bool expected) =>
        Forced(nameof(RecutRequestIntent.IsUnscoped), () => RecutRequestIntent.IsUnscoped(brief, target)).Should().Be(expected);

    [Fact]
    public void Forced_timeout_in_ReadClipScope_does_not_fail_a_brief_with_no_scoping_words()
    {
        RecutRequestIntent.ClipScope scope = Forced(nameof(RecutRequestIntent.ReadClipScope), () => RecutRequestIntent.ReadClipScope("cut all the silences", ["Intro", "Main"]));
        scope.Failed.Should().BeFalse();
        scope.Included.Should().BeEmpty();
    }

    [Theory]
    [InlineData("remove the silences except the Intro")]
    [InlineData("remove the silences in the Intro")]
    [InlineData("cut the pauses but not Main")]
    public void Forced_timeout_in_ReadClipScope_fails_closed_when_the_brief_scopes_by_clip(string brief) =>
        Forced(nameof(RecutRequestIntent.ReadClipScope), () => RecutRequestIntent.ReadClipScope(brief, ["Intro", "Main"]).Failed).Should().BeTrue();

    [Fact]
    public void Forced_timeout_fails_closed_for_the_other_entry_points()
    {
        Forced(nameof(RecutRequestIntent.LocatingPhrasesAllNamed), () => RecutRequestIntent.LocatingPhrasesAllNamed("cut the silences in Intro", ["Intro"])).Should().BeFalse();
        Forced(nameof(RecutRequestIntent.HasException), () => RecutRequestIntent.HasException("cut the silences")).Should().BeTrue();
        Forced(nameof(RecutRequestIntent.NegatesSpeech), () => RecutRequestIntent.NegatesSpeech("cut the silences")).Should().BeTrue();
        Forced(nameof(RecutRequestIntent.Edges), () => RecutRequestIntent.Edges("at the start")).Should().Be((false, false));
    }

    [Fact]
    public void The_linear_fallbacks_agree_with_the_full_read_on_every_plain_request()
    {
        string[] plain = ["cut all the silences", "remove the silences", "get rid of the pauses", "taglia i silenzi", "togli le pause", "cut the ums", "remove the fillers",
            "cut all the spoken words", "tutto il parlato taglialo", "mute the intro", "trim the intro"];
        foreach (string brief in plain)
        {
            RecutTarget? target = RecutRequestIntent.Classify(brief).Target;
            Forced(nameof(RecutRequestIntent.Classify), () => RecutRequestIntent.Classify(brief)).Should().Be(RecutRequestIntent.Classify(brief), brief);
            Forced(nameof(RecutRequestIntent.IsUnscoped), () => RecutRequestIntent.IsUnscoped(brief, target)).Should().Be(RecutRequestIntent.IsUnscoped(brief, target), brief);
        }
    }

    [Fact]
    public void NonBacktracking_patterns_match_exactly_what_the_backtracking_engine_matched_on_the_existing_corpus()
    {
        List<string> corpus = [];
        foreach (Type t in new[] { typeof(RecutScopeRegressionTests), typeof(RecutFailClosedRegressionTests) })
        {
            foreach (MethodInfo m in t.GetMethods())
            {
                foreach (InlineDataAttribute d in m.GetCustomAttributes<InlineDataAttribute>())
                {
                    corpus.AddRange(d.GetData(m).SelectMany(row => row).OfType<string>());
                }
            }
        }

        corpus = corpus.Distinct().ToList();
        corpus.Count.Should().BeGreaterThan(100);
        List<Regex> linear = typeof(RecutRequestIntent).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(f => f.FieldType == typeof(Regex)).Select(f => (Regex)f.GetValue(null)!).Where(r => r.Options.HasFlag(RegexOptions.NonBacktracking)).ToList();
        linear.Count.Should().BeGreaterThan(20);
        foreach (Regex nb in linear)
        {
            Regex bt = new(nb.ToString(), nb.Options & ~RegexOptions.NonBacktracking, TimeSpan.FromSeconds(10));
            foreach (string brief in corpus)
            {
                string[] want = bt.Matches(brief).Select(m => $"{m.Index}:{m.Length}").ToArray();
                string[] got = nb.Matches(brief).Select(m => $"{m.Index}:{m.Length}").ToArray();
                got.Should().Equal(want, $"{nb} on \"{brief}\"");
            }
        }
    }
}
