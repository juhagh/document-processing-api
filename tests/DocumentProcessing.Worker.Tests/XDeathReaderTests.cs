using System.Text;
using DocumentProcessing.Worker.Messaging;

namespace DocumentProcessing.Worker.Tests;

public class XDeathReaderTests
{
    [Fact]
    public void GetRejectedCount_MatchingRejectedEntry_ReturnsRejectedCount()
    {
        var headers = XDeath(
            Entry("test-queue", "rejected", 2L));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.Rejected(2), result);
    }
    
    [Fact]
    public void GetRejectedCount_RetryEntryBeforeRejectedEntry_ReturnsRejectedCount()
    {
        var headers = XDeath(
            Entry("test-queue.retry", "expired", 5L),
            Entry("test-queue", "rejected", 2L));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");

        Assert.Equal(XDeathResult.Rejected(2), result);
    }
    
    [Fact]
    public void GetRejectedCount_NoXDeathHeader_ReturnsNotRejected()
    {
        var headers = new Dictionary<string, object?>
        {
            ["other-header"] = "value"
        };

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.NotRejected, result);
    }
    
    [Fact]
    public void GetRejectedCount_DifferentQueue_ReturnsNotRejected()
    {
        var headers = XDeath(
            Entry("different-queue", "rejected", 2L));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.NotRejected, result);
    }
    
    [Fact]
    public void GetRejectedCount_ExpiredReasonOnSameQueue_ReturnsNotRejected()
    {
        var headers = XDeath(
            Entry("test-queue", "expired", 2L));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");

        Assert.Equal(XDeathResult.NotRejected, result);
    }
    
    [Fact]
    public void GetRejectedCount_NullHeaders_ReturnsNotRejected()
    {
        var result = XDeathReader.GetRejectedCount(null, "test-queue");

        Assert.Equal(XDeathResult.NotRejected, result);
    }
    
    [Fact]
    public void GetRejectedCount_NegativeCount_ReturnsMalformed()
    {
        var headers = XDeath(
            Entry("test-queue", "rejected", -1L));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.Malformed, result);
    }
    
    [Fact]
    public void GetRejectedCount_NullQueueValue_ReturnsMalformed()
    {
        var headers = new Dictionary<string, object?>
        {
            ["x-death"] = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["queue"] = null!,
                    ["reason"] = Encoding.UTF8.GetBytes("rejected"),
                    ["count"] = 2L
                }
            }
        };

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.Malformed, result);
    }

    [Fact]
    public void GetRejectedCount_CountOfWrongType_ReturnsMalformed()
    {
        var headers = XDeath(
            Entry("test-queue", "rejected", "2L"));

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");

        Assert.Equal(XDeathResult.Malformed, result);
    }
    
    [Fact]
    public void GetRejectedCount_XDeathNotAList_ReturnsMalformed()
    {
        var headers = new Dictionary<string, object?>
        {
            ["x-death"] = "invalid-entry"
        };

        var result = XDeathReader.GetRejectedCount(headers, "test-queue");

        Assert.Equal(XDeathResult.Malformed, result);
    }

    [Fact]
    public void GetRejectedCount_EntryNotADictionary_ReturnsMalformed()
    {
        var headers = XDeath("not-a-dictionary");
        
        var result = XDeathReader.GetRejectedCount(headers, "test-queue");
        
        Assert.Equal(XDeathResult.Malformed, result);
    }
    
    private static Dictionary<string, object> Entry(string queue, string reason, object count)
    {
        return new Dictionary<string, object>
        {
            ["queue"] = Encoding.UTF8.GetBytes(queue),
            ["reason"] = Encoding.UTF8.GetBytes(reason),
            ["count"] = count
        };
    }

    private static Dictionary<string, object?> XDeath(params object[] entries)
    {
        return new Dictionary<string, object?>
        {
            ["x-death"] = entries.ToList()
        };
    }
}