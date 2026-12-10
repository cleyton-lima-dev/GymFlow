namespace GymFlow.Application.Exceptions;

public sealed class OfflinePhysicalPassageNotEligibleException()
    : InvalidOperationException("Um evento offline não pode gerar confirmação automática de presença.")
{
    public const string ErrorCode = "OFFLINE_PASSAGE_NOT_ELIGIBLE";
}
