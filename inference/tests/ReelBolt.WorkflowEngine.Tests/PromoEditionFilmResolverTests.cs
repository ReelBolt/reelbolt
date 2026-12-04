using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Review;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Executes <see cref="ReviewFilmResolver"/> on the real shape of every promo timeline edition: the film the shadow takes at the
/// review step is the Author's render, never a generated plate (VideoGenerate output).
/// </summary>
public class PromoEditionFilmResolverTests
{
    private static readonly Guid ProjectId = Guid.NewGuid();

    private sealed record Shape(List<WorkflowStep> Steps, WorkflowStep Review, int AuthorOrder, List<int> PlateOrders);

    private static Shape Build(string editionKey)
    {
        WorkflowTemplateDefinition edition = WorkflowTemplateCatalog.GetEditionByKey(editionKey)!;
        List<WorkflowStep> steps = edition.Steps.Select((s, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = i + 1,
            StepType = s.StepType,
            LoopTargetStepOrder = s.LoopTargetStepOrder
        }).ToList();
        WorkflowStep review = Assert.Single(steps, s => s.StepType == StepType.ReviewLoop);
        int author = edition.Steps.ToList().FindIndex(s => s.AgentType == AgentType.AuthorAgent) + 1;
        Assert.True(author > 0);
        List<int> plates = steps.Where(s => s.StepType == StepType.VideoGenerate).Select(s => s.StepOrder).ToList();
        return new Shape(steps, review, author, plates);
    }

    private static string Mp4(string name) => $"projects/{ProjectId:D}/{name}.mp4";

    private static StepExecutionContext Context(Shape shape, List<StepOutputHistoryEntry> history) => new()
    {
        Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
        Step = shape.Review,
        AllSteps = shape.Steps,
        AccumulatedOutput = "{}",
        StepOutputHistory = history,
        CurrentStepIndex = history.Count - 1,
        IterationCount = 0,
        CorrelationId = "test",
        CancellationToken = CancellationToken.None
    };

    private static List<StepOutputHistoryEntry> Plates(Shape shape) =>
        shape.PlateOrders.Select(o => new StepOutputHistoryEntry(o, "Plate", "{}", OutputStorageKey: Mp4($"plate{o}"))).ToList();

    public static TheoryData<string> AllPromoKeys() => new()
    {
        TimelineRenderEditions.PromoKey,
        TimelineRenderEditions.QuickWinPromoKey,
        TimelineRenderEditions.QuickWinPromoDsKey,
        TimelineRenderEditions.QuickWinPromoPlatesKey,
        TimelineRenderEditions.QuickWinPromoPlatesDsKey
    };

    public static TheoryData<string> PlatesKeys() => new()
    {
        TimelineRenderEditions.QuickWinPromoPlatesKey,
        TimelineRenderEditions.QuickWinPromoPlatesDsKey
    };

    [Theory]
    [MemberData(nameof(AllPromoKeys))]
    public void The_film_is_the_authors_render_even_when_every_plate_is_playable(string editionKey)
    {
        Shape shape = Build(editionKey);
        string authorKey = Mp4("author");
        List<StepOutputHistoryEntry> history = Plates(shape);
        history.Add(new StepOutputHistoryEntry(shape.AuthorOrder, "Author", "{}", OutputStorageKey: authorKey));

        VisualCheckSource? film = ReviewFilmResolver.Resolve(Context(shape, history));

        Assert.NotNull(film);
        Assert.Equal(shape.AuthorOrder, film!.StepOrder);
        Assert.Equal(authorKey, film.StorageKey);
    }

    [Theory]
    [MemberData(nameof(AllPromoKeys))]
    public void A_plate_is_never_taken_as_the_film_when_the_author_has_no_playable_output(string editionKey)
    {
        Shape shape = Build(editionKey);
        foreach (string? authorKey in new string?[] { null, $"projects/{ProjectId:D}/author.json" })
        {
            List<StepOutputHistoryEntry> history = Plates(shape);
            history.Add(new StepOutputHistoryEntry(shape.AuthorOrder, "Author", "{}", OutputStorageKey: authorKey));

            Assert.Null(ReviewFilmResolver.Resolve(Context(shape, history)));
        }
    }

    [Theory]
    [MemberData(nameof(PlatesKeys))]
    public void After_a_loop_back_the_fresh_author_render_wins_over_the_stale_one_and_the_plates(string editionKey)
    {
        Shape shape = Build(editionKey);
        Assert.NotEmpty(shape.PlateOrders);
        string fresh = Mp4("author-fresh");
        List<StepOutputHistoryEntry> history = Plates(shape);
        history.Add(new StepOutputHistoryEntry(shape.AuthorOrder, "Author", "{}", OutputStorageKey: Mp4("author-stale")));
        history.Add(new StepOutputHistoryEntry(shape.AuthorOrder, "Author", "{}", OutputStorageKey: fresh));

        VisualCheckSource? film = ReviewFilmResolver.Resolve(Context(shape, history));

        Assert.NotNull(film);
        Assert.Equal(shape.AuthorOrder, film!.StepOrder);
        Assert.Equal(fresh, film.StorageKey);
    }
}
