using Orbis.Stream.Core.Contracts;
using Orbis.Stream.Core.Services;

namespace Orbis.Stream.Core.Pages;

public sealed class MainRecordModel(RecordingService recording) : OrbisPageModel
{
    public RecordingSnapshot State { get; private set; } = null!;

    public void OnGet()
    {
        State = recording.Snapshot();
    }
}
