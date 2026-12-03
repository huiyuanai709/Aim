namespace Aim;

/// <summary>
/// The chat endpoint returned a body that is not a usable chat completion.
/// The message includes the HTTP status, content type, and a redacted snippet.
/// </summary>
internal sealed class ApiResponseException : Exception
{
    public ApiResponseException(string message, bool empty = false)
        : base(message)
    {
        Empty = empty;
    }

    /// <summary>
    /// The HTTP body was empty. Review treats this as a retryable empty model turn.
    /// </summary>
    public bool Empty { get; }
}
