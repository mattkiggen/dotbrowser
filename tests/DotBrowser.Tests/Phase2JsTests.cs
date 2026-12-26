using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using Xunit;

namespace DotBrowser.Tests;

public class Phase2JsTests
{
    private static (JsRuntime Runtime, DomDocument Doc, Dictionary<string, string> LocalStorage) CreateRuntime(string html = "<html><body></body></html>")
    {
        var doc = HtmlParser.Parse(html);
        var styles = StyleResolver.ComputeStyles(doc, [], 800, 600);
        var local = new Dictionary<string, string>();
        var session = new Dictionary<string, string>();
        var rt = new JsRuntime();
        DomBindings.Attach(rt, doc, new JsHostCallbacks
        {
            GetComputedStyleProperty = (el, prop) =>
                styles.TryGetValue(el, out var st) ? st.GetCssPropertyValue(prop) : "",
            GetStorageBucket = (_, isSession) => isSession ? session : local
        });
        return (rt, doc, local);
    }

    [Fact]
    public void AsyncAwait_HandlesPendingTimersAndRejectedTryCatch()
    {
        var rt = new JsRuntime();
        rt.Evaluate("""
            var out = "";
            async function delayValue(v) {
              await new Promise(resolve => setTimeout(() => resolve(v), 5));
              return v * 2;
            }
            async function run() {
              const x = await delayValue(21);
              let caught = "";
              try {
                await Promise.reject(new Error("boom"));
              } catch (e) {
                caught = e.message;
              }
              out = x + ":" + caught;
            }
            run();
            """);
        rt.DrainMicrotasksAndTimers();
        Assert.Equal("42:boom", rt.Evaluate("out").ToJsString());
    }

    [Fact]
    public void BuiltIns_SupportSymbolProxyReflectWeakMapWeakSetTypedArraysAndTextEncoding()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const sym = Symbol.for("dot.k");
            const same = Symbol.keyFor(sym) === "dot.k";
            const target = { a: 1 };
            const proxy = new Proxy(target, {
              get(t, p) { return p === "b" ? 99 : Reflect.get(t, p); }
            });
            const wm = new WeakMap();
            wm.set(target, "secret");
            const ws = new WeakSet();
            ws.add(target);
            const enc = new TextEncoder().encode("Hi");
            const dec = new TextDecoder().decode(enc);
            const f64 = new Float64Array([1.5, 2.5]);
            const i32 = new Int32Array([7, 8]);
            [same, proxy.a, proxy.b, wm.get(target), ws.has(target), dec, f64[1], i32[0]].join("|");
            """);
        Assert.Equal("true|1|99|secret|true|Hi|2.5|7", result.ToJsString());
    }

    [Fact]
    public void WebApis_SupportAbortControllerCryptoPerformanceAndStructuredClone()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const ac = new AbortController();
            const before = ac.signal.aborted;
            ac.abort("stop");
            const after = ac.signal.aborted;
            const uuid = crypto.randomUUID();
            const buf = new Uint8Array(4);
            crypto.getRandomValues(buf);
            const t0 = performance.now();
            const orig = { nested: [1, 2] };
            const copy = structuredClone(orig);
            copy.nested.push(3);
            [before, after, uuid.length === 36, typeof t0 === "number", orig.nested.length, copy.nested.length].join("|");
            """);
        Assert.Equal("false|true|true|true|2|3", result.ToJsString());
    }

    [Fact]
    public void DomApis_SupportMutationObserverGetComputedStyleDocumentWriteIframeAndPersistentStorage()
    {
        var (rt, doc, local) = CreateRuntime("<html><body><div id='box' style='color:#ff0000;'></div><iframe id='fr'></iframe></body></html>");
        var iframeDoc = HtmlParser.Parse("<html><body><p id='inner'>Inside Frame</p></body></html>");
        doc.QuerySelector("#fr")!.ContentDocument = iframeDoc;

        rt.Evaluate("""
            var mutations = 0;
            const box = document.getElementById('box');
            const mo = new MutationObserver((records) => { mutations += records.length; });
            mo.observe(box, { childList: true, attributes: true });
            box.setAttribute('data-x', '1');
            const s = document.createElement('span');
            box.appendChild(s);
            document.write('<p id="written">Wrote</p>');
            localStorage.setItem('persisted', 'yes');
            """);
        rt.DrainMicrotasksAndTimers();

        Assert.True(rt.Evaluate("mutations").ToNumber() >= 2);
        Assert.Equal("Wrote", doc.QuerySelector("#written")!.TextContent);
        Assert.Equal("Inside Frame", rt.Evaluate("document.getElementById('fr').contentDocument.getElementById('inner').textContent").ToJsString());
        Assert.Contains("255", rt.Evaluate("window.getComputedStyle(document.getElementById('box')).getPropertyValue('color')").ToJsString());
        Assert.Equal("yes", local["persisted"]);
    }
}
