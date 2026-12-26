using System.Text.Json;
using System.Text.Json.Nodes;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;

namespace DotBrowser.Protocols.Mcp;

public sealed class McpServer : IDisposable
{
    private readonly BrowserContext _context;
    private readonly bool _ownsContext;
    private BrowserPage _activePage;

    public McpServer(BrowserContext? context = null, BrowserOptions? options = null)
    {
        if (context is not null)
        {
            _context = context;
            _ownsContext = false;
        }
        else
        {
            _context = new BrowserContext(options);
            _ownsContext = true;
        }

        _activePage = _context.Pages.Count > 0 ? _context.Pages[0] : _context.NewPage();
    }

    public BrowserContext Context => _context;
    public BrowserPage ActivePage => _activePage;

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var hasId = root.TryGetProperty("id", out var idEl);
                var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
                JsonElement? @params = root.TryGetProperty("params", out var pEl) ? pEl : null;

                // Notifications (no id) get no response.
                if (!hasId || method == "notifications/initialized" || method.StartsWith("notifications/", StringComparison.Ordinal))
                {
                    continue;
                }

                var idNode = JsonNode.Parse(idEl.GetRawText());
                var response = await HandleRequestAsync(idNode, method, @params, ct).ConfigureAwait(false);
                if (response is not null)
                {
                    await output.WriteLineAsync(response.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (JsonException ex)
            {
                var err = BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}");
                await output.WriteLineAsync(err.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[dotbrowser mcp] error: {ex.Message}");
            }
            finally
            {
                doc?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_ownsContext)
        {
            _context.Dispose();
        }
    }

    private async Task<JsonObject?> HandleRequestAsync(
        JsonNode? id,
        string method,
        JsonElement? @params,
        CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
            {
                var protocolVersion = "2024-11-05";
                if (@params.HasValue && @params.Value.ValueKind == JsonValueKind.Object &&
                    @params.Value.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                {
                    protocolVersion = pv.GetString() ?? protocolVersion;
                }

                return BuildResultResponse(id, new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "dotbrowser",
                        ["version"] = "1.0.0"
                    }
                });
            }

            case "ping":
                return BuildResultResponse(id, new JsonObject());

            case "tools/list":
                return BuildResultResponse(id, new JsonObject { ["tools"] = BuildToolDefinitions() });

            case "tools/call":
                return await HandleToolCallAsync(id, @params, ct).ConfigureAwait(false);

            default:
                return BuildErrorResponse(id, -32601, $"Method not found: {method}");
        }
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonNode? id, JsonElement? @params, CancellationToken ct)
    {
        if (!@params.HasValue || @params.Value.ValueKind != JsonValueKind.Object)
            return BuildErrorResponse(id, -32602, "Invalid params for tools/call.");

        var p = @params.Value;
        var name = p.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
        var args = p.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
            ? aEl
            : default;

        try
        {
            var result = await ExecuteToolAsync(name, args, ct).ConfigureAwait(false);
            return BuildResultResponse(id, result);
        }
        catch (Exception ex)
        {
            return BuildResultResponse(id, ToolError(ex.Message));
        }
    }

    private async Task<JsonObject> ExecuteToolAsync(string name, JsonElement args, CancellationToken ct)
    {
        EnsureActivePage();

        switch (name)
        {
            case "browser_navigate":
            {
                var url = GetString(args, "url") ?? throw new ArgumentException("Missing 'url' argument.");
                await _activePage.NavigateAsync(url, ct).ConfigureAwait(false);
                return ToolText($"Navigated to {_activePage.Url}\nTitle: {_activePage.Title}\nStatus: {_activePage.StatusCode}");
            }

            case "browser_snapshot":
            {
                var interactive = GetBool(args, "interactive");
                var snap = _activePage.GetAccessibilitySnapshot(interactive);
                return ToolText(snap.TextTree);
            }

            case "browser_markdown":
                return ToolText(_activePage.ToMarkdown());

            case "browser_html":
            {
                var selector = GetString(args, "selector");
                if (!string.IsNullOrWhiteSpace(selector))
                {
                    var el = _activePage.ResolveTarget(selector);
                    if (el is null) return ToolError($"Element not found: {selector}");
                    return ToolText(el.OuterHtml);
                }
                return ToolText(_activePage.GetHtml());
            }

            case "browser_text":
            {
                var selector = GetString(args, "selector");
                if (!string.IsNullOrWhiteSpace(selector))
                {
                    var el = _activePage.ResolveTarget(selector);
                    if (el is null) return ToolError($"Element not found: {selector}");
                    return ToolText(HtmlSerializer.GetVisibleText(el));
                }
                return ToolText(_activePage.GetText());
            }

            case "browser_links":
            {
                var links = _activePage.GetLinks();
                var arr = new JsonArray();
                foreach (var l in links)
                {
                    arr.Add((JsonNode?)new JsonObject
                    {
                        ["text"] = l.Text,
                        ["href"] = l.Href
                    });
                }
                return ToolText(FormatIndented(arr));
            }

            case "browser_click":
            {
                var target = GetString(args, "target") ?? GetString(args, "ref") ?? GetString(args, "selector")
                    ?? throw new ArgumentException("Missing 'target' argument.");
                await _activePage.ClickAsync(target, ct).ConfigureAwait(false);
                return ToolText($"Clicked {target}. Current URL: {_activePage.Url}");
            }

            case "browser_fill":
            {
                var target = GetString(args, "target") ?? GetString(args, "ref") ?? GetString(args, "selector")
                    ?? throw new ArgumentException("Missing 'target' argument.");
                var value = GetString(args, "value") ?? "";
                await _activePage.FillAsync(target, value, ct).ConfigureAwait(false);
                return ToolText($"Filled {target} with value ({value.Length} chars).");
            }

            case "browser_select":
            {
                var target = GetString(args, "target") ?? GetString(args, "ref") ?? GetString(args, "selector")
                    ?? throw new ArgumentException("Missing 'target' argument.");
                var value = GetString(args, "value") ?? throw new ArgumentException("Missing 'value' argument.");
                await _activePage.SelectOptionAsync(target, value, ct).ConfigureAwait(false);
                return ToolText($"Selected '{value}' on {target}.");
            }

            case "browser_eval":
            {
                var script = GetString(args, "script") ?? throw new ArgumentException("Missing 'script' argument.");
                var val = _activePage.Evaluate(script);
                if (val.Kind is JsValueKind.Object or JsValueKind.Array)
                {
                    var node = JsValueToJsonNode(val, []);
                    return ToolText(node is not null ? node.ToJsonString() : val.ToJsString());
                }
                return ToolText(val.ToJsString());
            }

            case "browser_screenshot":
            {
                var fullPage = GetBool(args, "fullPage");
                var path = GetString(args, "path");
                var png = _activePage.ScreenshotPng(fullPage);
                var content = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["type"] = "image",
                        ["data"] = Convert.ToBase64String(png),
                        ["mimeType"] = "image/png"
                    }
                };
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await File.WriteAllBytesAsync(path, png, ct).ConfigureAwait(false);
                    content.Add((JsonNode?)new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = $"Saved screenshot ({png.Length} bytes) to {path}"
                    });
                }
                return new JsonObject
                {
                    ["content"] = content,
                    ["isError"] = false
                };
            }

            case "browser_pdf":
            {
                var path = GetString(args, "path");
                var pdf = _activePage.PrintPdf();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    await File.WriteAllBytesAsync(path, pdf, ct).ConfigureAwait(false);
                    return ToolText($"Saved PDF ({pdf.Length} bytes) to {path}");
                }
                return ToolText($"Generated PDF ({pdf.Length} bytes).\nbase64:{Convert.ToBase64String(pdf)}");
            }

            case "browser_extract":
            {
                string specJson;
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("spec", out var specEl))
                {
                    specJson = specEl.ValueKind == JsonValueKind.String
                        ? specEl.GetString() ?? "{}"
                        : specEl.GetRawText();
                }
                else
                {
                    throw new ArgumentException("Missing 'spec' argument.");
                }
                var extracted = _activePage.Extract(specJson);
                return ToolText(extracted);
            }

            case "browser_back":
                await _activePage.GoBackAsync(ct).ConfigureAwait(false);
                return ToolText($"Navigated back to {_activePage.Url}");

            case "browser_forward":
                await _activePage.GoForwardAsync(ct).ConfigureAwait(false);
                return ToolText($"Navigated forward to {_activePage.Url}");

            case "browser_reload":
                await _activePage.ReloadAsync(ct).ConfigureAwait(false);
                return ToolText($"Reloaded {_activePage.Url}");

            case "browser_tabs":
            {
                var action = (GetString(args, "action") ?? "list").ToLowerInvariant();
                switch (action)
                {
                    case "new":
                    {
                        var page = _context.NewPage();
                        _activePage = page;
                        var url = GetString(args, "url");
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            await page.NavigateAsync(url, ct).ConfigureAwait(false);
                        }
                        return ToolText($"Opened tab {page.Id} ({page.Url})");
                    }

                    case "switch":
                    {
                        var tabId = GetString(args, "tabId") ?? GetString(args, "id")
                            ?? throw new ArgumentException("Missing 'tabId' argument.");
                        var page = _context.GetPage(tabId);
                        if (page is null) return ToolError($"Tab not found: {tabId}");
                        _activePage = page;
                        return ToolText($"Switched to tab {page.Id} ({page.Url})");
                    }

                    case "close":
                    {
                        var tabId = GetString(args, "tabId") ?? GetString(args, "id") ?? _activePage.Id;
                        if (!_context.ClosePage(tabId)) return ToolError($"Tab not found: {tabId}");
                        EnsureActivePage();
                        return ToolText($"Closed tab {tabId}. Active tab: {_activePage.Id}");
                    }

                    case "list":
                    default:
                    {
                        var arr = new JsonArray();
                        foreach (var p in _context.Pages)
                        {
                            arr.Add((JsonNode?)new JsonObject
                            {
                                ["id"] = p.Id,
                                ["url"] = p.Url,
                                ["title"] = p.Title,
                                ["active"] = p.Id == _activePage.Id
                            });
                        }
                        return ToolText(FormatIndented(arr));
                    }
                }
            }

            case "browser_console":
            {
                var arr = new JsonArray();
                foreach (var entry in _activePage.ConsoleLogs)
                {
                    arr.Add((JsonNode?)new JsonObject
                    {
                        ["level"] = entry.Level,
                        ["text"] = entry.Text,
                        ["timestamp"] = entry.Timestamp.ToString("O")
                    });
                }
                return ToolText(FormatIndented(arr));
            }

            default:
                return ToolError($"Unknown tool: {name}");
        }
    }

    private void EnsureActivePage()
    {
        if (_context.Pages.Count == 0)
        {
            _activePage = _context.NewPage();
        }
        else if (_context.GetPage(_activePage.Id) is null)
        {
            _activePage = _context.Pages[0];
        }
    }

    private static JsonArray BuildToolDefinitions() => new(
        ToolDef("browser_navigate", "Navigate the active tab to a URL (http, https, file, data, about).",
            Props(("url", "string", "Target URL to navigate to.")), ["url"]),
        ToolDef("browser_snapshot", "Capture the accessibility tree snapshot with interactive @eN element refs.",
            Props(("interactive", "boolean", "If true, include only interactive elements.")), []),
        ToolDef("browser_markdown", "Convert the current page to clean GitHub-Flavored Markdown.",
            new JsonObject(), []),
        ToolDef("browser_html", "Get the HTML of the current page or a specific element.",
            Props(("selector", "string", "Optional CSS selector or @eN ref.")), []),
        ToolDef("browser_text", "Get visible text of the current page or a specific element.",
            Props(("selector", "string", "Optional CSS selector or @eN ref.")), []),
        ToolDef("browser_links", "Extract all hyperlinks on the current page as JSON.",
            new JsonObject(), []),
        ToolDef("browser_click", "Click an element by @eN ref or CSS selector.",
            Props(("target", "string", "Element @eN ref or CSS selector.")), ["target"]),
        ToolDef("browser_fill", "Fill an input or textarea element with text.",
            Props(("target", "string", "Element @eN ref or CSS selector."), ("value", "string", "Text value to enter.")), ["target", "value"]),
        ToolDef("browser_select", "Select an option in a <select> element by value or label.",
            Props(("target", "string", "Element @eN ref or CSS selector."), ("value", "string", "Option value or label.")), ["target", "value"]),
        ToolDef("browser_eval", "Evaluate JavaScript in the current page context.",
            Props(("script", "string", "JavaScript expression or statements to evaluate.")), ["script"]),
        ToolDef("browser_screenshot", "Render the current page to a PNG image (returned as MCP image block).",
            Props(("fullPage", "boolean", "Capture the full scrollable page."), ("path", "string", "Optional file path to save the PNG.")), []),
        ToolDef("browser_pdf", "Render the current page to a PDF document.",
            Props(("path", "string", "Optional file path to save the PDF.")), []),
        ToolDef("browser_extract", "Extract structured JSON data using a DotBrowser extraction spec.",
            Props(("spec", "object", "JSON extraction specification mapping field names to selectors or spec objects.")), ["spec"]),
        ToolDef("browser_back", "Navigate back in session history.",
            new JsonObject(), []),
        ToolDef("browser_forward", "Navigate forward in session history.",
            new JsonObject(), []),
        ToolDef("browser_reload", "Reload the current page.",
            new JsonObject(), []),
        ToolDef("browser_tabs", "List, open, switch, or close browser tabs.",
            Props(("action", "string", "Action: list, new, switch, or close."), ("tabId", "string", "Tab ID for switch/close."), ("url", "string", "Optional URL for new tab.")), []),
        ToolDef("browser_console", "Retrieve console log messages recorded on the active page.",
            Props(("clear", "boolean", "Optional flag reserved for clearing logs.")), [])
    );

    private static JsonObject ToolDef(string name, string description, JsonObject properties, string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0)
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add((JsonNode?)JsonValue.Create(r));
            schema["required"] = reqArr;
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema
        };
    }

    private static JsonObject Props(params (string Name, string Type, string Description)[] items)
    {
        var obj = new JsonObject();
        foreach (var (name, type, desc) in items)
        {
            obj[name] = new JsonObject
            {
                ["type"] = type,
                ["description"] = desc
            };
        }
        return obj;
    }

    private static JsonObject ToolText(string text) => new()
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = text
        }),
        ["isError"] = false
    };

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = message
        }),
        ["isError"] = true
    };

    private static JsonObject BuildResultResponse(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject BuildErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    private static string FormatIndented(JsonNode node)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            node.WriteTo(writer);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonNode? JsValueToJsonNode(JsValue val, HashSet<JsObject> visited)
    {
        switch (val.Kind)
        {
            case JsValueKind.Undefined:
            case JsValueKind.Null:
            case JsValueKind.Function:
            case JsValueKind.NativeFunction:
                return null;
            case JsValueKind.Boolean:
                return JsonValue.Create(val.BooleanValue);
            case JsValueKind.Number:
                return double.IsFinite(val.NumberValue) ? JsonValue.Create(val.NumberValue) : null;
            case JsValueKind.String:
                return JsonValue.Create(val.StringValue ?? string.Empty);
            case JsValueKind.Array:
                if (val.ArrayValue is not { } arr || !visited.Add(arr)) return null;
                try
                {
                    var jsonArr = new JsonArray();
                    foreach (var item in arr.Items) jsonArr.Add(JsValueToJsonNode(item, visited));
                    return jsonArr;
                }
                finally { visited.Remove(arr); }
            case JsValueKind.Object:
                if (val.ObjectValue is not { } jsObj || !visited.Add(jsObj)) return null;
                try
                {
                    var jsonObj = new JsonObject();
                    foreach (var key in jsObj.OwnEnumerableKeys())
                    {
                        var prop = jsObj.GetProperty(key);
                        if (prop.Kind is JsValueKind.Undefined or JsValueKind.Function or JsValueKind.NativeFunction) continue;
                        jsonObj[key] = JsValueToJsonNode(prop, visited);
                    }
                    return jsonObj;
                }
                finally { visited.Remove(jsObj); }
            default:
                return null;
        }
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement el, string prop, bool defaultValue = false)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return defaultValue;
    }
}
