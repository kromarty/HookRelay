namespace HookRelay.Infrastructure.Security;

public sealed class SsrfBlockedException : Exception
{
    public SsrfBlockedException()
    {
    }

    public SsrfBlockedException(string message)
        : base(message)
    {
    }

    public SsrfBlockedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

