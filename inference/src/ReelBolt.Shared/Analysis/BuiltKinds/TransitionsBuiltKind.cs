using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

public sealed class TransitionsBuiltKind : IBuiltScreeningKind
{
    public string Kind => MediaAnalysisKinds.Transitions;
}
