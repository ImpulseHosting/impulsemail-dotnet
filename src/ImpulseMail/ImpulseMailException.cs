namespace ImpulseMail;

public sealed class ImpulseMailException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }
    public string Detail { get; }
    public int? RetryAfter { get; }
    public string? RawBody { get; }

    public ImpulseMailException(
        string message,
        int statusCode = 0,
        string errorCode = "unknown_error",
        string detail = "",
        int? retryAfter = null,
        string? rawBody = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Detail = detail;
        RetryAfter = retryAfter;
        RawBody = rawBody;
    }
}
