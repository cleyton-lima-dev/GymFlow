namespace GymFlow.Application.Exceptions;

public sealed class PhysicalAccessCredentialContentionException(Exception innerException)
    : Exception("Credencial em atualização. Tente novamente.", innerException)
{
}
