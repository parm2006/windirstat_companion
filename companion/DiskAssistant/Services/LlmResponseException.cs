namespace DiskAssistant.Services;

public sealed class LlmResponseException : Exception
{
    public LlmResponseException(string message)
        : base(message)
    {
    }

    public LlmResponseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
