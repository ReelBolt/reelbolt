using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local;

/// <summary>
/// The <c>text</c> kind on the local engine. Reading the words burned into the picture needs a Vision model the local engine does not
/// run, so no row of this kind is ever made here: the answer is the named code <see cref="OnScreenTextCodes.NotAvailableLocallyCode"/>.
/// </summary>
public sealed class LocalTextScreeningKindReader : ILocalScreeningKindReader
{
    public string Kind => MediaAnalysisKinds.Text;

    public AnalysisAnswer Read(LocalScreeningReadContext context)
    {
        AnalysisRequest query = context.Query;
        if (!MediaRef.TryParse(query.MediaRef, out Guid fileId) || context.Store.ListFiles(context.ProjectId).All(f => f.Id != fileId))
            return new AnalysisAnswer(query.MediaRef, Kind, AnalysisStatus.NotFound, "No media of this project matches that reference.");
        return new AnalysisAnswer(
            query.MediaRef, Kind, AnalysisStatus.NotAvailableLocally, OnScreenTextCodes.NotAvailableLocallyNote,
            Code: OnScreenTextCodes.NotAvailableLocallyCode);
    }
}
