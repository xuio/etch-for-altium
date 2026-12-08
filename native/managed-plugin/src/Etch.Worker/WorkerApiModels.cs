namespace Etch.Plugin;

internal sealed class ApiException(int httpStatus, string code, string message, object? details = null, Exception? inner = null) : Exception(message, inner)
{
    internal int HttpStatus { get; } = httpStatus;
    internal string Code { get; } = code;
    internal object? Details { get; } = details;
}

internal sealed record ApiError(string Code, string Message, object? Details = null);
