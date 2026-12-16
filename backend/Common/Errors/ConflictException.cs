namespace TecnmInventario.Api.Common.Errors;

/// <summary>
/// Ya existe algo que hace innecesaria la operación (ej. un ticket abierto sobre el mismo problema).
/// HTTP 409 con el mensaje tal cual, porque le dice al usuario qué hacer.
/// </summary>
public class ConflictException : Exception
{
    public ConflictException(string message) : base(message)
    {
    }
}
