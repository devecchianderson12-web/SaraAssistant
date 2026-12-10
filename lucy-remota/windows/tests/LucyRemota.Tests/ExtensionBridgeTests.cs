using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using LucyRemota.Core.Link;
using Xunit;

namespace LucyRemota.Tests;

/// <summary>El puente con la extensión de Chrome: sólo la extensión de Lucy se conecta y contesta órdenes.</summary>
public class ExtensionBridgeTests
{
    static async Task<ClientWebSocket> Connect(int port, string origin)
    {
        var c = new ClientWebSocket();
        c.Options.SetRequestHeader("Origin", origin);
        await c.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/lucy"), CancellationToken.None);
        return c;
    }

    static async Task<JsonObject> Receive(ClientWebSocket c)
    {
        var buf = new byte[65536];
        var r = await c.ReceiveAsync(buf, new CancellationTokenSource(5000).Token);
        return JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!.AsObject();
    }

    static Task Send(ClientWebSocket c, JsonObject m) =>
        c.SendAsync(Encoding.UTF8.GetBytes(m.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    [Fact]
    public async Task la_extension_de_lucy_recibe_ordenes_y_contesta()
    {
        await using var bridge = new ExtensionBridge();
        bridge.Start([0]);
        using var ext = await Connect(bridge.Port, $"chrome-extension://{ExtensionBridge.ExtensionId}");
        await Send(ext, new JsonObject { ["type"] = "hello", ["version"] = "1.0.0", ["ua"] = "Mozilla/5.0 Chrome/131" });
        Assert.True(await bridge.WaitConnectedAsync(TimeSpan.FromSeconds(3)));

        var call = bridge.CallAsync(new JsonObject { ["type"] = "play", ["videoId"] = "abcdefghijk" }, TimeSpan.FromSeconds(5));
        var order = await Receive(ext);
        Assert.Equal("play", order["type"]!.GetValue<string>());
        Assert.Equal("abcdefghijk", order["videoId"]!.GetValue<string>());
        await Send(ext, new JsonObject { ["id"] = order["id"]!.GetValue<int>(), ["ok"] = true, ["how"] = "tab", ["playing"] = true });
        var answer = await call;
        Assert.NotNull(answer);
        Assert.True(answer!["ok"]!.GetValue<bool>());
        Assert.Equal("tab", answer["how"]!.GetValue<string>());
        Assert.False(bridge.IsEdge);
    }

    [Fact]
    public async Task una_pagina_web_u_otra_extension_no_se_puede_conectar()
    {
        await using var bridge = new ExtensionBridge();
        bridge.Start([0]);
        foreach (var origin in new[] { "https://evil.example", "chrome-extension://otraextensionxxxxxxxxxxxxxxxxxxx", "null" })
            await Assert.ThrowsAnyAsync<WebSocketException>(() => Connect(bridge.Port, origin));
        Assert.False(bridge.Connected);
    }

    [Fact]
    public async Task sin_respuesta_a_tiempo_devuelve_null()
    {
        await using var bridge = new ExtensionBridge();
        bridge.Start([0]);
        using var ext = await Connect(bridge.Port, $"chrome-extension://{ExtensionBridge.ExtensionId}");
        Assert.True(await bridge.WaitConnectedAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(await bridge.CallAsync(new JsonObject { ["type"] = "play", ["videoId"] = "abcdefghijk" }, TimeSpan.FromMilliseconds(300)));
    }
}
