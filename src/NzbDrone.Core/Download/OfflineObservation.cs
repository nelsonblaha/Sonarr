namespace NzbDrone.Core.Download
{
    public sealed record OfflineObservation(string request_id, OfflineHold hold, int active_dispatches, int active_imports, string process_instance);
}
