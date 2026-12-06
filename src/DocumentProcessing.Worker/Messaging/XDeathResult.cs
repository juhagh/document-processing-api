namespace DocumentProcessing.Worker.Messaging;

public readonly record struct XDeathResult(bool IsMalformed, long Count)
{
    public static XDeathResult Malformed => new(true, 0);
    public static XDeathResult NotRejected => new(false, 0);
    public static XDeathResult Rejected(long count) => new(false, count);
}