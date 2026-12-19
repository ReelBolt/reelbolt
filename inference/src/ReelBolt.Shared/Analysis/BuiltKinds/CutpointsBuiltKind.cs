using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

/// <summary>The <c>cutpoints</c> kind has a producer in the workflow engine.</summary>
public sealed class CutpointsBuiltKind : IBuiltScreeningKind
{
    public string Kind => MediaAnalysisKinds.Cutpoints;
}
