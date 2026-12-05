using WhatsApp.Api;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Storage.Sqlite;
using WhatsApp.Transport;

namespace WhatsApp.Api.Tests;

[TestClass]
public sealed class ApiScaffoldTests
{
    [TestMethod]
    public async Task WhatsAppApiClient_ConstructsAndDisposesCleanly()
    {
        await using var backend = new SqliteBackend(":memory:");
        var transportFactory = new WebSocketTransportFactory();
        using var httpClient = new WhatsAppHttpClient();
        await using var api = new WhatsAppApiClient(backend, transportFactory, httpClient);

        Assert.IsNotNull(api.Events);
    }

    [TestMethod]
    public async Task WhatsAppApiClient_DisposeAsync_IsIdempotent_AndGuardsSubsequentCalls()
    {
        await using var backend = new SqliteBackend(":memory:");
        var transportFactory = new WebSocketTransportFactory();
        using var httpClient = new WhatsAppHttpClient();
        var api = new WhatsAppApiClient(backend, transportFactory, httpClient);

        await api.DisposeAsync();
        await api.DisposeAsync();

        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => api.DisconnectSessionAsync());

        var creds = DeviceCredentials.CreateNew();
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(
            () => api.OpenSessionAsync([new Uri("wss://web.whatsapp.com/ws/chat")], creds));
    }
}
