using System.Text;
using System.Text.Json;
using DotBrowser.Protocols.WebDriver;
using Xunit;

namespace DotBrowser.Tests;

public class WebDriverProtocolTests
{
    private static StringContent JsonBody(string json) =>
        new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task WebDriverServer_SupportsFullW3CSessionLifecycleAndCommands()
    {
        await using var server = new WebDriverServer(host: "127.0.0.1", port: 0);
        await server.StartAsync();
        Assert.True(server.Port > 0);

        using var http = new HttpClient { BaseAddress = new Uri($"http://{server.Host}:{server.Port}") };

        // GET /status
        var statusText = await http.GetStringAsync("/status");
        using var statusDoc = JsonDocument.Parse(statusText);
        Assert.True(statusDoc.RootElement.GetProperty("value").GetProperty("ready").GetBoolean());

        // POST /session
        var createResp = await http.PostAsync("/session", JsonBody("{\"capabilities\":{}}"));
        createResp.EnsureSuccessStatusCode();
        using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        var sid = createDoc.RootElement.GetProperty("value").GetProperty("sessionId").GetString()!;
        Assert.False(string.IsNullOrEmpty(sid));

        // POST /session/{sid}/url
        var html = "<html><head><title>WD Page</title></head><body><input id='name' type='text'><button id='go' onclick=\"document.getElementById('out').textContent = 'Hi ' + document.getElementById('name').value;\">Go</button><p id='out' class='msg'>init</p><p class='msg'>second</p></body></html>";
        var dataUrl = "data:text/html," + Uri.EscapeDataString(html);
        var navResp = await http.PostAsync($"/session/{sid}/url", JsonBody($"{{\"url\":\"{dataUrl}\"}}"));
        navResp.EnsureSuccessStatusCode();

        // GET url, title, source
        using var urlDoc = JsonDocument.Parse(await http.GetStringAsync($"/session/{sid}/url"));
        Assert.StartsWith("data:text/html", urlDoc.RootElement.GetProperty("value").GetString());

        using var titleDoc = JsonDocument.Parse(await http.GetStringAsync($"/session/{sid}/title"));
        Assert.Equal("WD Page", titleDoc.RootElement.GetProperty("value").GetString());

        using var sourceDoc = JsonDocument.Parse(await http.GetStringAsync($"/session/{sid}/source"));
        Assert.Contains("WD Page", sourceDoc.RootElement.GetProperty("value").GetString());

        // Find element & send keys
        var findInputResp = await http.PostAsync($"/session/{sid}/element", JsonBody("{\"using\":\"css selector\",\"value\":\"#name\"}"));
        findInputResp.EnsureSuccessStatusCode();
        using var inputElDoc = JsonDocument.Parse(await findInputResp.Content.ReadAsStringAsync());
        var inputId = inputElDoc.RootElement.GetProperty("value").GetProperty("element-6066-11e4-a52e-4f735466cecf").GetString()!;

        var sendKeysResp = await http.PostAsync($"/session/{sid}/element/{inputId}/value", JsonBody("{\"text\":\"Alice\"}"));
        sendKeysResp.EnsureSuccessStatusCode();

        // Find button & click
        var findBtnResp = await http.PostAsync($"/session/{sid}/element", JsonBody("{\"using\":\"id\",\"value\":\"go\"}"));
        findBtnResp.EnsureSuccessStatusCode();
        using var btnElDoc = JsonDocument.Parse(await findBtnResp.Content.ReadAsStringAsync());
        var btnId = btnElDoc.RootElement.GetProperty("value").GetProperty("element-6066-11e4-a52e-4f735466cecf").GetString()!;

        var clickResp = await http.PostAsync($"/session/{sid}/element/{btnId}/click", JsonBody("{}"));
        clickResp.EnsureSuccessStatusCode();

        // Find multiple elements
        var findAllResp = await http.PostAsync($"/session/{sid}/elements", JsonBody("{\"using\":\"css selector\",\"value\":\".msg\"}"));
        findAllResp.EnsureSuccessStatusCode();
        using var allDoc = JsonDocument.Parse(await findAllResp.Content.ReadAsStringAsync());
        Assert.Equal(2, allDoc.RootElement.GetProperty("value").GetArrayLength());

        // Execute sync
        var execResp = await http.PostAsync($"/session/{sid}/execute/sync", JsonBody("{\"script\":\"return document.getElementById('out').textContent;\",\"args\":[]}"));
        execResp.EnsureSuccessStatusCode();
        using var execDoc = JsonDocument.Parse(await execResp.Content.ReadAsStringAsync());
        Assert.Equal("Hi Alice", execDoc.RootElement.GetProperty("value").GetString());

        // Screenshot
        using var shotDoc = JsonDocument.Parse(await http.GetStringAsync($"/session/{sid}/screenshot"));
        var pngBytes = Convert.FromBase64String(shotDoc.RootElement.GetProperty("value").GetString()!);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes.Take(8).ToArray());

        // DELETE /session/{sid}
        var delResp = await http.DeleteAsync($"/session/{sid}");
        delResp.EnsureSuccessStatusCode();
    }
}
