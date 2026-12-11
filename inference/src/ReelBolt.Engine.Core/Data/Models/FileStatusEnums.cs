using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// Status of a file's AI-generated summary.
/// </summary>
public enum SummaryStatus
{
    Pending,
    Processing,
    Done,
    Failed
}

/// <summary>
/// Status of semantic/vector indexing for a project file.
/// </summary>
public enum FileIndexingStatus
{
    NotIndexed,
    Pending,
    Processing,
    Indexed,
    Failed
}
