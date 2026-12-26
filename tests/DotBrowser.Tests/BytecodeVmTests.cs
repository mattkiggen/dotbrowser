using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using Xunit;

namespace DotBrowser.Tests;

public class BytecodeVmTests
{
    private static string EvalJson(string script, bool useVm, bool drain = false)
    {
        var rt = new JsRuntime { UseBytecodeVm = useVm };
        var value = rt.Evaluate(script);
        if (drain)
            rt.DrainMicrotasksAndTimers();
        return rt.ToJsonString(value);
    }

    private static void AssertParity(string script, string? expectedJson = null)
    {
        var vmResult = EvalJson(script, useVm: true);
        var astResult = EvalJson(script, useVm: false);
        Assert.Equal(astResult, vmResult);
        if (expectedJson is not null)
            Assert.Equal(expectedJson, vmResult);
    }

    [Fact]
    public void Parity_ClosuresAndForLetPerIterationCapture()
    {
        AssertParity("""
            function makeCounter(start) {
              let n = start;
              return {
                inc(d = 1) { n += d; return n; },
                get() { return n; }
              };
            }
            const c = makeCounter(10);
            const fns = [];
            for (let i = 0; i < 5; i++) {
              fns.push(() => i * i);
            }
            [c.inc(), c.inc(4), c.get(), ...fns.map(f => f())]
            """, "[11,15,15,0,1,4,9,16]");
    }

    [Fact]
    public void Parity_NestedTryCatchFinally()
    {
        AssertParity("""
            const log = [];
            function f(throwInner) {
              try {
                log.push("try1");
                try {
                  log.push("try2");
                  if (throwInner) throw new Error("boom");
                  return "ok";
                } catch (e) {
                  log.push("catch2:" + e.message);
                  throw new Error("rethrow");
                } finally {
                  log.push("fin2");
                }
              } catch (e) {
                log.push("catch1:" + e.message);
                return "recovered";
              } finally {
                log.push("fin1");
              }
            }
            [f(false), f(true), log]
            """);
    }

    [Fact]
    public void Parity_LabeledBreakContinueAndSwitch()
    {
        AssertParity("""
            let acc = 0;
            outer: for (let i = 0; i < 5; i++) {
              for (let j = 0; j < 5; j++) {
                if (j === 2 && i === 1) continue outer;
                if (i === 3 && j === 1) break outer;
                switch ((i + j) % 3) {
                  case 0: acc += 1; break;
                  case 1: acc += 2; break;
                  default: acc += 10; break;
                }
              }
            }
            acc
            """);
    }

    [Fact]
    public void Parity_DestructuringSpreadRestAndDefaults()
    {
        AssertParity("""
            function combine({ a = 1, b: [x, y = 20] }, ...rest) {
              return { a, x, y, sum: rest.reduce((p, q) => p + q, 0) };
            }
            const base = [10, 20];
            combine({ b: [5] }, ...base, 30)
            """, "{\"a\":1,\"x\":5,\"y\":20,\"sum\":60}");
    }

    [Fact]
    public void Parity_ClassesInheritanceAndSuper()
    {
        AssertParity("""
            class Shape {
              constructor(color) { this.color = color; }
              describe() { return "shape:" + this.color; }
            }
            class Rect extends Shape {
              constructor(color, w, h) {
                super(color);
                this.w = w;
                this.h = h;
              }
              area() { return this.w * this.h; }
              describe() { return super.describe() + ":" + this.area(); }
            }
            const r = new Rect("red", 3, 4);
            [r instanceof Shape, r instanceof Rect, r.describe()]
            """, "[true,true,\"shape:red:12\"]");
    }

    [Fact]
    public void Parity_AsyncAwaitAndRejectedPromises()
    {
        const string script = """
            var result = "";
            async function addLater(a, b) {
              const x = await Promise.resolve(a);
              const y = await new Promise(res => setTimeout(() => res(b), 5));
              return x + y;
            }
            async function run() {
              const sum = await addLater(19, 23);
              let err = "";
              try {
                await Promise.reject(new Error("fail-async"));
              } catch (e) {
                err = e.message;
              }
              result = sum + ":" + err;
            }
            run();
            """;

        var vmRt = new JsRuntime { UseBytecodeVm = true };
        vmRt.Evaluate(script);
        vmRt.DrainMicrotasksAndTimers();

        var astRt = new JsRuntime { UseBytecodeVm = false };
        astRt.Evaluate(script);
        astRt.DrainMicrotasksAndTimers();

        Assert.Equal("42:fail-async", vmRt.Evaluate("result").ToJsString());
        Assert.Equal(astRt.Evaluate("result").ToJsString(), vmRt.Evaluate("result").ToJsString());
    }

    [Fact]
    public void Parity_ProxyTrapsAndSymbols()
    {
        AssertParity("""
            const sym = Symbol("k");
            const target = { a: 2, [sym]: 9 };
            const p = new Proxy(target, {
              get(t, prop) {
                if (prop === "a") return t.a * 10;
                return Reflect.get(t, prop);
              },
              set(t, prop, val) {
                t[prop] = val + 1;
                return true;
              }
            });
            p.b = 4;
            [p.a, target.b, p[sym], Reflect.has(p, "a")]
            """, "[20,5,9,true]");
    }

    [Fact]
    public void InlineCaches_HandleMonomorphicPolymorphicMegamorphicAndProtoInvalidation()
    {
        // >4 distinct shapes exercises monomorphic -> polymorphic -> megamorphic transitions
        // Prototype mutation tests ProtoVersion invalidation!
        AssertParity("""
            function readX(o) { return o.x; }
            function writeX(o, v) { o.x = v; }

            // Monomorphic
            const m1 = { x: 1 };
            const m2 = { x: 2 };
            let total = 0;
            for (let i = 0; i < 10; i++) {
              total += readX(m1) + readX(m2);
              writeX(m1, m1.x + 1);
            }

            // Polymorphic + Megamorphic (6 distinct shapes)
            const objs = [
              { x: 1, a: 0 },
              { x: 2, b: 0 },
              { x: 3, c: 0 },
              { x: 4, d: 0 },
              { x: 5, e: 0 },
              { x: 6, f: 0 }
            ];
            let mega = 0;
            for (let i = 0; i < objs.length; i++) {
              mega += readX(objs[i]);
              writeX(objs[i], objs[i].x + 10);
              mega += readX(objs[i]);
            }

            // Prototype invalidation
            function Box() {}
            Box.prototype.val = 10;
            const b = new Box();
            const getVal = (obj) => obj.val;
            const before1 = getVal(b);
            const before2 = getVal(b);
            Box.prototype.val = 99;
            const after = getVal(b);

            [total, mega, before1, before2, after]
            """);
    }

    [Fact]
    public void Vm_EnforcesMaxStepsGuardOnInfiniteLoop()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        Assert.ThrowsAny<Exception>(() => rt.Evaluate("while (true) {}"));
    }

    [Fact]
    public void Parity_DomBindingsMutationAndEvents()
    {
        static string RunDomTest(bool useVm)
        {
            var doc = HtmlParser.Parse("<html><body><ul id='list'></ul><button id='btn'>Go</button></body></html>");
            var rt = new JsRuntime { UseBytecodeVm = useVm };
            DomBindings.Attach(rt, doc, new JsHostCallbacks());
            rt.Evaluate("""
                const list = document.getElementById('list');
                for (let i = 0; i < 3; i++) {
                  const li = document.createElement('li');
                  li.textContent = 'item-' + i;
                  list.appendChild(li);
                }
                var clicks = 0;
                const btn = document.getElementById('btn');
                btn.addEventListener('click', () => { clicks++; });
                """);
            DomBindings.DispatchDomEvent(rt, doc.QuerySelector("#btn")!, "click");
            return rt.Evaluate("list.children.length + ':' + list.children[2].textContent + ':' + clicks").ToJsString();
        }

        var vm = RunDomTest(true);
        var ast = RunDomTest(false);
        Assert.Equal("3:item-2:1", vm);
        Assert.Equal(ast, vm);
    }

    [Fact]
    public void Parity_ScriptTopLevelVarAndLetPersistAcrossEvaluateCalls()
    {
        static string RunMulti(bool useVm)
        {
            var rt = new JsRuntime { UseBytecodeVm = useVm };
            rt.Evaluate("var g = 10; let l = 20;");
            return rt.Evaluate("g += 5; l += 7; g + ':' + l").ToJsString();
        }

        Assert.Equal("15:27", RunMulti(true));
        Assert.Equal(RunMulti(false), RunMulti(true));
    }
}
