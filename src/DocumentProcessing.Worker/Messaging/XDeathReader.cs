using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DocumentProcessing.Worker.Messaging;

public static class XDeathReader
{
    public static XDeathResult GetRejectedCount(IDictionary<string, object?>? headers, string queueName)
    {
        if (headers is null ||
            !headers.TryGetValue("x-death", out var rawXDeath))
            return XDeathResult.NotRejected;

        if (rawXDeath is not IList<object> xDeathList)
            return XDeathResult.Malformed;

        foreach (var listEntry in xDeathList)
        {
            if (listEntry is not IDictionary<string, object> entry)
            {
                return XDeathResult.Malformed;
            }
            
            if (!entry.TryGetValue("queue", out var rawQueue) ||
                !entry.TryGetValue("reason", out var rawReason) ||
                !entry.TryGetValue("count", out var rawCount))
            {
                return XDeathResult.Malformed;
            }
            
            if (!TryGetString(rawQueue, out string? queue))
                return XDeathResult.Malformed;
            
            if (!TryGetString(rawReason, out string? reason))
                return XDeathResult.Malformed;

            if (!TryGetCount(rawCount, out long count))
                return XDeathResult.Malformed;

            if (queue == queueName && reason == "rejected")
                return XDeathResult.Rejected(count);
        }

        return XDeathResult.NotRejected;
    }

    private static bool TryGetString(object? raw, 
        [NotNullWhen(true)] out string? value)
    {
        value = raw switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => null
        };

        return value is not null;
    }

    private static bool TryGetCount(object? raw, out long count)
    {
        count = raw switch
        {
            long value => value,
            int value => value,
            short value => value,
            byte value => value,
            _ => -1
        };

        return count >= 0;
    }
}