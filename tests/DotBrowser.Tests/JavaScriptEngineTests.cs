using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using Xunit;

namespace DotBrowser.Tests;

public class JavaScriptEngineTests
{
    private static (JsRuntime Runtime, DomDocument Doc) CreateDomRuntime(string html)
    {
        var doc = HtmlParser.Parse(html);
        var rt = new JsRuntime();
        DomBindings.Attach(rt, doc, new JsHostCallbacks());
        return (rt, doc);
    }

    [Fact]
    public void Evaluate_SupportsExpressionsClosuresAndDestructuring()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            function makeAdder(base) {
              return (x) => base + x;
            }
            const add10 = makeAdder(10);
            const [a, b] = [1, 2];
            const { m, n } = { m: 3, n: 4 };
            const opt = { nested: { val: 5 } };
            `${add10(a + b + m + n + opt?.nested?.val + (null ?? 7))}`
            """);
        Assert.Equal("32", result.ToJsString());
    }

    [Fact]
    public void Evaluate_SupportsClassesAndInheritance()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            class Animal {
              constructor(name) { this.name = name; }
              speak() { return this.name + " makes a noise"; }
            }
            class Dog extends Animal {
              speak() { return this.name + " barks"; }
            }
            const d = new Dog("Rex");
            d.speak();
            """);
        Assert.Equal("Rex barks", result.ToJsString());
    }

    [Fact]
    public void Evaluate_SupportsBuiltInsJsonRegexMapSet()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const parsed = JSON.parse('{"nums":[1,2,3]}');
            const doubled = parsed.nums.map(x => x * 2).reduce((a, b) => a + b, 0);
            const m = new Map();
            m.set("k", doubled);
            const s = new Set([1, 2, 2, 3]);
            const re = /foo(\d+)/;
            const match = "foo42".match(re);
            JSON.stringify({ sum: m.get("k"), size: s.size, num: match[1] });
            """);
        Assert.Equal("{\"sum\":12,\"size\":3,\"num\":\"42\"}", result.ToJsString());
    }

    [Fact]
    public void Evaluate_SupportsPromisesMicrotasksAndTimers()
    {
        var rt = new JsRuntime();
        rt.Evaluate("""
            var order = [];
            Promise.resolve(1)
              .then(v => { order.push("p" + v); return v + 1; })
              .then(v => order.push("p" + v));
            setTimeout(() => order.push("t1"), 0);
            order.push("sync");
            """);
        rt.DrainMicrotasksAndTimers();
        var result = rt.Evaluate("order.join(',')");
        Assert.Equal("sync,p1,p2,t1", result.ToJsString());
    }

    [Fact]
    public void DomBindings_SupportsDomMutationAndIdentityPreservation()
    {
        var (rt, doc) = CreateDomRuntime("<html><body><div id='root'></div></body></html>");
        var res = rt.Evaluate("""
            const a = document.getElementById('root');
            const b = document.querySelector('#root');
            const child = document.createElement('span');
            child.className = 'badge';
            child.setAttribute('data-role', 'tag');
            child.textContent = 'New';
            a.appendChild(child);
            (a === b) + ':' + a.children.length + ':' + document.querySelector('.badge').getAttribute('data-role');
            """);
        Assert.Equal("true:1:tag", res.ToJsString());
        Assert.Equal("New", doc.QuerySelector(".badge")!.TextContent);
    }

    [Fact]
    public void DomBindings_SupportsEventBubblingAndPreventDefault()
    {
        var (rt, doc) = CreateDomRuntime("<html><body><div id='parent'><button id='btn'>Go</button></div></body></html>");
        rt.Evaluate("""
            var log = [];
            const parent = document.getElementById('parent');
            const btn = document.getElementById('btn');
            parent.addEventListener('click', (e) => log.push('parent:' + e.target.id));
            btn.addEventListener('click', (e) => {
              log.push('btn');
              e.preventDefault();
            });
            """);

        var btn = doc.QuerySelector("#btn")!;
        bool prevented = DomBindings.DispatchDomEvent(rt, btn, "click", bubbles: true, cancelable: true);
        Assert.True(prevented);
        Assert.Equal("btn,parent:btn", rt.Evaluate("log.join(',')").ToJsString());
    }

    [Fact]
    public void DomBindings_SupportsLocalStorage()
    {
        var (rt, _) = CreateDomRuntime("<html><body></body></html>");
        var val = rt.Evaluate("""
            localStorage.setItem('theme', 'dark');
            localStorage.setItem('lang', 'en');
            localStorage.removeItem('lang');
            localStorage.getItem('theme') + ':' + localStorage.length + ':' + (localStorage.getItem('lang') === null);
            """);
        Assert.Equal("dark:1:true", val.ToJsString());
    }

    [Fact]
    public void ToJsonString_SerializesObjectsAndArrays()
    {
        var rt = new JsRuntime();
        var value = rt.Evaluate("({ ok: true, count: 3, items: ['a', 'b'] })");
        var json = rt.ToJsonString(value);
        Assert.Contains("\"ok\":true", json);
        Assert.Contains("\"count\":3", json);
        Assert.Contains("[\"a\",\"b\"]", json);
    }
}
