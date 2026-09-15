namespace DiskAssistant.Services;

public sealed class LlmConnectionException : Exception
{
    public LlmConnectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
