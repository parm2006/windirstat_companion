namespace DiskAssistant.Services;

public sealed class LlmTimeoutException : Exception
{
    public LlmTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
