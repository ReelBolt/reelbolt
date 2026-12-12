using ReelBolt.WorkflowEngine.Services.Voiceover;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using HdrToneMap = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.HdrToneMap;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Silence;
using CameraProfileStage = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.CameraProfileStage;
using FfmpegCameraProfileCapability = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.FfmpegCameraProfileCapability;
using TimelinePrimitives = ReelBolt.Shared.Editing.TimelinePrimitives;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

public partial class RunTimelinePlanner
{
    /// <summary>Process-lifetime cache of whether the ffmpeg build on PATH has the drawtext filter (needs libfreetype) — probed once, never per-step.</summary>
    private static bool? _drawtextAvailableCache;

    private static readonly SemaphoreSlim DrawtextProbeLock = new(1, 1);

    /// <summary>Test-only hook: resets the process-lifetime drawtext-availability cache so each test case gets its own fresh probe against its own mocked <see cref="IVideoToolRunner"/>. Also resets the libass (<c>ass</c> filter) cache — both answer "can this build draw text", and every caller that resets one needs the other fresh too.</summary>
    internal static void ResetDrawtextAvailabilityCacheForTests()
    {
        _drawtextAvailableCache = null;
        _assAvailableCache = null;
    }

    /// <summary>Process-lifetime cache of whether the ffmpeg build on PATH has the libass <c>ass</c> filter — the burned-caption renderer (see docs/voiceover.md "Captions"). Probed once, mirroring <see cref="_drawtextAvailableCache"/>; only ever probed when captions are enabled.</summary>
    private static bool? _assAvailableCache;

    private static readonly SemaphoreSlim AssProbeLock = new(1, 1);

    /// <summary>Matches the <c>ass</c> filter as a whole word in <c>ffmpeg -filters</c> output (never "bass"/"pass"/"lowpass").</summary>
    private static readonly Regex AssFilterPattern = new(@"(?<![\w-])ass(?![\w-])", RegexOptions.Compiled);

    /// <summary>Process-lifetime cache of whether the ffmpeg build on PATH's <c>amix</c> filter exposes a <c>normalize</c> option — probed once, mirroring <see cref="_drawtextAvailableCache"/> exactly. Without <c>normalize=0</c>, <c>amix</c> silently halves the dialogue level, so this is a hard requirement for music, not cosmetic.</summary>
    private static bool? _amixNormalizeAvailableCache;

    private static readonly SemaphoreSlim AmixProbeLock = new(1, 1);

    /// <summary>Test-only hook, mirroring <see cref="ResetDrawtextAvailabilityCacheForTests"/>.</summary>
    internal static void ResetAmixNormalizeCacheForTests() => _amixNormalizeAvailableCache = null;

    /// <summary>Process-lifetime cache of whether the ffmpeg build on PATH exposes both the <c>xfade</c> and <c>acrossfade</c> filters — probed once, mirroring <see cref="_drawtextAvailableCache"/>/<see cref="_amixNormalizeAvailableCache"/> exactly. Only ever probed when <see cref="RunTimelineStepConfig.TransitionPolicy"/> is not <see cref="VideoTransitionPolicy.Off"/> — the default (transitions-off) path pays no probe overhead at all.</summary>
    private static bool? _xfadeAvailableCache;

    private static readonly SemaphoreSlim XfadeProbeLock = new(1, 1);

    /// <summary>Test-only hook, mirroring <see cref="ResetDrawtextAvailabilityCacheForTests"/>.</summary>
    internal static void ResetXfadeAvailabilityCacheForTests() => _xfadeAvailableCache = null;

    /// <summary>Process-lifetime cache of whether the ffmpeg build on PATH exposes the <c>colorbalance</c>/<c>colorlevels</c>/<c>eq</c>/<c>hue</c> filters the colour-grade chain composes (see docs/video-editing.md "Color grading") — probed once, mirroring the drawtext/amix/xfade caches exactly. Only ever probed when <see cref="RunTimelineStepConfig.EnableColorGrade"/> is on.</summary>
    private static bool? _colorGradeFiltersAvailableCache;

    private static readonly SemaphoreSlim ColorGradeProbeLock = new(1, 1);

    /// <summary>Test-only hook, mirroring <see cref="ResetDrawtextAvailabilityCacheForTests"/>.</summary>
    internal static void ResetColorGradeFiltersCacheForTests() => _colorGradeFiltersAvailableCache = null;

    private async Task<bool> IsColorGradeFiltersAvailableAsync(CancellationToken ct)
    {
        if (_colorGradeFiltersAvailableCache.HasValue)
            return _colorGradeFiltersAvailableCache.Value;

        await ColorGradeProbeLock.WaitAsync(ct);
        try
        {
            if (_colorGradeFiltersAvailableCache.HasValue)
                return _colorGradeFiltersAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-filters" }, TimeSpan.FromSeconds(15), ct);
                // "eq" is matched space-padded — as ffmpeg's -filters table renders every filter
                // name — since a bare Contains("eq") would match unrelated names (e.g. "areq"-
                // style false positives on future builds); the longer names are unambiguous.
                _colorGradeFiltersAvailableCache = result.Succeeded &&
                    result.StdOut.Contains("colorbalance", StringComparison.Ordinal) &&
                    result.StdOut.Contains("colorlevels", StringComparison.Ordinal) &&
                    result.StdOut.Contains("hue", StringComparison.Ordinal) &&
                    result.StdOut.Contains(" eq ", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: color-grade filter availability probe failed; treating as unavailable.");
                _colorGradeFiltersAvailableCache = false;
            }

            return _colorGradeFiltersAvailableCache.Value;
        }
        finally
        {
            ColorGradeProbeLock.Release();
        }
    }

    /// <summary>
    /// Probes whether the ffmpeg build's <c>amix</c> filter exposes a <c>normalize</c> option,
    /// caching the result for the process lifetime — mirrors <see cref="IsDrawtextAvailableAsync"/>
    /// exactly. Without <c>normalize=0</c>, <c>amix</c> silently halves every input's level
    /// (including the dialogue track), so a missing option must degrade ALL music rather than
    /// risk quietly reducing dialogue loudness.
    /// </summary>
    private async Task<bool> IsAmixNormalizeAvailableAsync(CancellationToken ct)
    {
        if (_amixNormalizeAvailableCache.HasValue)
            return _amixNormalizeAvailableCache.Value;

        await AmixProbeLock.WaitAsync(ct);
        try
        {
            if (_amixNormalizeAvailableCache.HasValue)
                return _amixNormalizeAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-h", "filter=amix" }, TimeSpan.FromSeconds(15), ct);
                _amixNormalizeAvailableCache = result.Succeeded &&
                    result.StdOut.Contains("normalize", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: amix normalize-option availability probe failed; treating as unavailable.");
                _amixNormalizeAvailableCache = false;
            }

            return _amixNormalizeAvailableCache.Value;
        }
        finally
        {
            AmixProbeLock.Release();
        }
    }

    /// <summary>
    /// Probes whether the ffmpeg build on <see cref="VideoEditingOptions.FfmpegPath"/> exposes
    /// BOTH the <c>xfade</c> and <c>acrossfade</c> filters — every overlapping seam treatment
    /// (<see cref="SeamTreatment.SoftCut"/>/<see cref="SeamTreatment.Dissolve"/>/
    /// <see cref="SeamTreatment.DipToBlack"/>/<see cref="SeamTreatment.WhipBlur"/>) needs both.
    /// Caches the result for the process lifetime, mirrors <see cref="IsDrawtextAvailableAsync"/>
    /// exactly. Never throws — any failure to probe is treated as "unavailable", which
    /// <see cref="SeamTransitionPlanner.Plan"/> handles by demoting every such seam to
    /// <see cref="SeamTreatment.DipCut"/> instead.
    /// </summary>
    private async Task<bool> IsXfadeAvailableAsync(CancellationToken ct)
    {
        if (_xfadeAvailableCache.HasValue)
            return _xfadeAvailableCache.Value;

        await XfadeProbeLock.WaitAsync(ct);
        try
        {
            if (_xfadeAvailableCache.HasValue)
                return _xfadeAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-filters" }, TimeSpan.FromSeconds(15), ct);
                _xfadeAvailableCache = result.Succeeded &&
                    result.StdOut.Contains("xfade", StringComparison.Ordinal) &&
                    result.StdOut.Contains("acrossfade", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: xfade/acrossfade availability probe failed; treating as unavailable.");
                _xfadeAvailableCache = false;
            }

            return _xfadeAvailableCache.Value;
        }
        finally
        {
            XfadeProbeLock.Release();
        }
    }

    /// <summary>
    /// Probes whether the ffmpeg build on <see cref="VideoEditingOptions.FfmpegPath"/> exposes the
    /// drawtext filter (needs libfreetype/a font package — see the WorkflowEngine Dockerfile),
    /// caching the result for the process lifetime so this never runs more than once. Never throws
    /// — any failure to probe is treated as "unavailable", the same graceful-degradation outcome
    /// as drawtext genuinely being absent.
    /// </summary>
    /// <summary>
    /// Probes whether the ffmpeg build on <see cref="VideoEditingOptions.FfmpegPath"/> has the
    /// libass <c>ass</c> filter — burned captions' renderer (see docs/voiceover.md "Captions").
    /// Cached for the process lifetime and never throws, exactly like
    /// <see cref="IsDrawtextAvailableAsync"/>; a failed probe reads as "unavailable", which
    /// degrades captions to the drawtext renderer rather than failing anything.
    /// </summary>
    private async Task<bool> IsAssAvailableAsync(CancellationToken ct)
    {
        if (_assAvailableCache.HasValue)
            return _assAvailableCache.Value;

        await AssProbeLock.WaitAsync(ct);
        try
        {
            if (_assAvailableCache.HasValue)
                return _assAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-filters" }, TimeSpan.FromSeconds(15), ct);
                _assAvailableCache = result.Succeeded && AssFilterPattern.IsMatch(result.StdOut);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: libass (ass filter) availability probe failed; treating as unavailable.");
                _assAvailableCache = false;
            }

            return _assAvailableCache.Value;
        }
        finally
        {
            AssProbeLock.Release();
        }
    }

    private async Task<bool> IsDrawtextAvailableAsync(CancellationToken ct)
    {
        if (_drawtextAvailableCache.HasValue)
            return _drawtextAvailableCache.Value;

        await DrawtextProbeLock.WaitAsync(ct);
        try
        {
            if (_drawtextAvailableCache.HasValue)
                return _drawtextAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-filters" }, TimeSpan.FromSeconds(15), ct);
                _drawtextAvailableCache = result.Succeeded &&
                    result.StdOut.Contains("drawtext", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: drawtext availability probe failed; treating as unavailable.");
                _drawtextAvailableCache = false;
            }

            return _drawtextAvailableCache.Value;
        }
        finally
        {
            DrawtextProbeLock.Release();
        }
    }
}
