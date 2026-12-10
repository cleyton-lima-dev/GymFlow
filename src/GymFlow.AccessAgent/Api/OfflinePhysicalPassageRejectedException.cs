namespace GymFlow.AccessAgent.Api;

internal sealed class OfflinePhysicalPassageRejectedException()
    : Exception("A API recusou definitivamente a confirmação de uma passagem offline.")
{
    internal const string ErrorCode = "OFFLINE_PASSAGE_NOT_ELIGIBLE";
}
