namespace GymFlow.Application.Exceptions;

public sealed class BiometricReplacementConflictException(string code) : Exception("Conflito de credencial biométrica.")
{
    public string Code { get; } = code;
}
