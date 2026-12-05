using System.Text.Json;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;
using LocalWirePair = WhatsApp.Api.Tests.UsyncAndNotificationOrchestrationTests.LocalWirePair;

namespace WhatsApp.Api.Tests;

[TestClass]
public sealed class MexClientTests
{
    [TestMethod]
    public async Task ExecuteAsync_SelectsSummaryErrorFirst_AndPopulatesMetadata()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var mex = new MexClient(wire.Iq);

        Task<MexExecutionResponse> task = mex.ExecuteAsync(MexStanzas.FetchNewsletter, new { id = "123" });
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("result", """
                {
                  "errors": [
                    { "message": "Field error", "extensions": { "error_code": 400, "is_retryable": true } },
                    { "message": "Summary failure", "extensions": { "error_code": 429, "is_summary": true, "is_retryable": false } }
                  ]
                }
                """)
        }));

        MexException ex = await Assert.ThrowsExceptionAsync<MexException>(() => task);
        Assert.AreEqual(MexStanzas.FetchNewsletter.Name, ex.OperationName);
        Assert.AreEqual(429, ex.ErrorCode);
        Assert.AreEqual(false, ex.IsRetryable);
        Assert.AreEqual("Summary failure", ex.PrimaryError?.Message);
        StringAssert.Contains(ex.Message, "Summary failure");
        Assert.AreEqual(2, ex.Errors.Count);
    }

    [TestMethod]
    public async Task ExecuteAsync_SelectsFirstCodedError_WhenNoSummaryError()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var mex = new MexClient(wire.Iq);

        Task<MexExecutionResponse> task = mex.ExecuteAsync(MexStanzas.FetchNewsletter, new { id = "123" });
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("result", """
                {
                  "errors": [
                    { "message": "Uncoded warning" },
                    { "message": "Rate limited", "extensions": { "error_code": 429, "is_retryable": true } }
                  ]
                }
                """)
        }));

        MexException ex = await Assert.ThrowsExceptionAsync<MexException>(() => task);
        Assert.AreEqual(429, ex.ErrorCode);
        Assert.AreEqual(true, ex.IsRetryable);
        Assert.AreEqual("Rate limited", ex.PrimaryError?.Message);
    }

    [TestMethod]
    public async Task ExecuteAsync_DefaultsErrorCodeTo500_WhenNoErrorCodePresent()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var mex = new MexClient(wire.Iq);

        Task<MexExecutionResponse> task = mex.ExecuteAsync(MexStanzas.FetchNewsletter, new { id = "123" });
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("result", """{"errors":[{"message":"Internal failure"}]}""")
        }));

        MexException ex = await Assert.ThrowsExceptionAsync<MexException>(() => task);
        Assert.AreEqual(500, ex.ErrorCode);
        Assert.AreEqual("Internal failure", ex.PrimaryError?.Message);
    }

    [TestMethod]
    public async Task ExecuteAsync_ThrowsMexException_WhenDataIsMissingOrNull()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var mex = new MexClient(wire.Iq);

        Task<MexExecutionResponse> task = mex.ExecuteAsync(MexStanzas.FetchNewsletter, new { id = "123" });
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("result", """{"data":null}""")
        }));

        MexException ex = await Assert.ThrowsExceptionAsync<MexException>(() => task);
        StringAssert.Contains(ex.Message, "missing 'data'");
    }

    [TestMethod]
    public async Task ExecuteAsync_ThrowsMexException_WhenPayloadIsJsonArray()
    {
        await using var wire = new LocalWirePair();
        await using var router = new StanzaRouter(wire.Socket, wire.Iq, new StanzaHandlers());
        var mex = new MexClient(wire.Iq);

        Task<MexExecutionResponse> task = mex.ExecuteAsync(MexStanzas.FetchNewsletter, new { id = "123" });
        Node req = await wire.ReadClientNodeAsync();

        wire.SendServerNode(new Node("iq", new Dictionary<string, NodeValue>
        {
            ["id"] = req.GetAttr("id")!,
            ["type"] = "result"
        }, new[]
        {
            new Node("result", """[{"data":{}}]""")
        }));

        await Assert.ThrowsExceptionAsync<MexException>(() => task);
    }

    [TestMethod]
    public void TryGetString_ExtractsNestedStringOrReturnsNull()
    {
        using JsonDocument doc = JsonDocument.Parse("""{"outer":{"inner":"hello","num":42}}""");
        Assert.AreEqual("hello", MexClient.TryGetString(doc.RootElement, "outer", "inner"));
        Assert.IsNull(MexClient.TryGetString(doc.RootElement, "outer", "num"));
        Assert.IsNull(MexClient.TryGetString(doc.RootElement, "missing", "inner"));
        Assert.IsNull(MexClient.TryGetString(null, "outer", "inner"));
    }
}
