namespace NzbDrone.Core.Download
{
    public sealed record OfflineHold(OfflineSource source, OfflineScope scope, string receipt_id, long revision, bool @protected, string online_receipt_id);
}
