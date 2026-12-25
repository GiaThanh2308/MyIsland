namespace MyIsland.Modules.Remote.Core;

public static class RemoteErrorCodes
{
    public const string BadRequest = "bad_request";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string Gone = "gone";
    public const string PreconditionFailed = "precondition_failed";
    public const string PayloadTooLarge = "payload_too_large";
    public const string RangeNotSatisfiable = "range_not_satisfiable";
    public const string Unprocessable = "unprocessable";
    public const string RateLimited = "rate_limited";
    public const string DesktopOffline = "desktop_offline";
    public const string InsufficientStorage = "insufficient_storage";

    public static int StatusOf(string code) => code switch
    {
        BadRequest => 400,
        Unauthorized => 401,
        Forbidden => 403,
        NotFound => 404,
        Conflict => 409,
        Gone => 410,
        PreconditionFailed => 412,
        PayloadTooLarge => 413,
        RangeNotSatisfiable => 416,
        Unprocessable => 422,
        RateLimited => 429,
        DesktopOffline => 503,
        InsufficientStorage => 507,
        _ => 500,
    };

    public static RemoteErrorEnvelope Envelope(
        string code,
        string message,
        int? retryAfterSeconds = null,
        Dictionary<string, object?>? details = null) =>
        new(
            RemoteJson.SchemaVersion,
            new RemoteErrorBody(code, message, retryAfterSeconds, details ?? new Dictionary<string, object?>()));
}

public sealed class RemoteApiException(
    string code,
    string message,
    int? retryAfterSeconds = null,
    Dictionary<string, object?>? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = RemoteErrorCodes.StatusOf(code);
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
    public Dictionary<string, object?> Details { get; } = details ?? new Dictionary<string, object?>();

    public RemoteErrorEnvelope ToEnvelope() =>
        RemoteErrorCodes.Envelope(Code, Message, RetryAfterSeconds, Details);
}
