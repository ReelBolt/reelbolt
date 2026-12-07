namespace ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

public sealed record PublicRecipeCardView(
    string Id, string Category, string Language, string CostBadge, IReadOnlyList<string> StepTypes,
    string AuthorLabel, int Copies, double? Rating, int RatingCount, string Community);

public sealed record PublicRecipeListView(
    string UntrustedNote, int Count, IReadOnlyList<PublicRecipeCardView> Recipes, string? NextCursor);

public sealed record PublicRecipeStepView(int Order, string Type, string Label, IReadOnlyList<string> Limits);

public sealed record PublicRecipePromptView(int StepOrder, string Field, string Text);

public sealed record PublicRecipeSlotView(string Kind, int StepOrder, string Label);

public sealed record PublicRecipeInputView(string Key, string Label, string Kind);

public sealed record PublicRecipeDetailView(
    string UntrustedNote, string Id, string Category, string Language, string CostBadge, string CostNote,
    string AuthorLabel, int Copies, double? Rating, int RatingCount, int Version, IReadOnlyList<string> StepTypes,
    string Community, IReadOnlyList<PublicRecipeStepView> Steps, IReadOnlyList<PublicRecipePromptView> Prompts,
    IReadOnlyList<PublicRecipeSlotView> OpenSlots, IReadOnlyList<PublicRecipeInputView> Inputs);

public sealed record PublicMarketplaceCopyRequest(Guid? RecipeId, string? Name);

public sealed record PublicMarketplaceNeedView(string Need, string Message, string Action, int? StepOrder);

public sealed record PublicMarketplaceCopyView(
    string UntrustedNote, string WorkflowId, string WorkflowName, bool AlreadyCopied,
    IReadOnlyList<PublicMarketplaceNeedView> Needs);
