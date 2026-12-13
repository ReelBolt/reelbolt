namespace ReelBolt.Shared.Editing.Silence;

/// <summary>
/// Refusal raised when one source's gap catalogue carries more than <see cref="SilenceTrimmer.MaxGapsPerSource"/>
/// gaps. The catalogue is refused whole; it is never truncated.
/// </summary>
public sealed class SilenceGapLimitExceededException : ArgumentException
{
    public SilenceGapLimitExceededException(SilenceGapSource catalogue, int count, int limit)
        : base($"A silence gap catalogue may carry at most {limit} gaps per source; the {catalogue} catalogue carried {count}.")
    {
        Catalogue = catalogue;
        Count = count;
        Limit = limit;
    }

    /// <summary>Which catalogue broke the bound.</summary>
    public SilenceGapSource Catalogue { get; }

    /// <summary>How many gaps the refused catalogue carried.</summary>
    public int Count { get; }

    /// <summary>The per-source bound that was exceeded.</summary>
    public int Limit { get; }
}
