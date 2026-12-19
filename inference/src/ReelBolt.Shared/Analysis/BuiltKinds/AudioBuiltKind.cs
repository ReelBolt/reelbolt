using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Analysis;

public sealed class AudioBuiltKind : IBuiltScreeningKind
{
    public string Kind => MediaAnalysisKinds.Audio;
}
