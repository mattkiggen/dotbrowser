using System.Runtime.CompilerServices;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using Xunit;

namespace DotBrowser.Tests;

public class MemoryPerformanceTests
{
    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void JsShape_MaxFastPropertiesIs64_And250PropertyObjectWorksCorrectly()
    {
        Assert.Equal(64, JsShape.MaxFastProperties);
        Assert.Equal(1, JsShape.Empty.ShapeId);

        // Verify building a 64-property shape chain produces sequential slots 0..63
        var shape = JsShape.Empty;
        for (int i = 0; i < JsShape.MaxFastProperties; i++)
        {
            shape = shape.GetOrAddTransition($"__cap_test_{i}_{Guid.NewGuid():N}", out int slot);
            Assert.Equal(i, slot);
        }
        Assert.Equal(64, shape.SlotCount);

        // Verify plain JS objects with 250 properties (well past MaxFastProperties = 64)
        // switch cleanly to dictionary mode without losing reads, writes, deletes, or enumeration.
        var rt = new JsRuntime { UseBytecodeVm = true };
        var result = rt.Evaluate("""
            const big = {};
            for (let i = 0; i < 250; i++) {
              big['k' + i] = i;
            }
            const lenBefore = Object.keys(big).length;
            let sumBefore = 0;
            for (let i = 0; i < 250; i++) {
              sumBefore += big['k' + i];
            }
            big.k0 = 1000;
            big.k63 = 2000;
            big.k64 = 3000;
            big.k249 = 4000;
            delete big.k100;
            delete big.k200;
            const lenAfter = Object.keys(big).length;
            const checks =
              big.k0 === 1000 &&
              big.k63 === 2000 &&
              big.k64 === 3000 &&
              big.k249 === 4000 &&
              !('k100' in big) &&
              !('k200' in big) &&
              big.k101 === 101;
            [lenBefore, sumBefore, lenAfter, checks].join('|');
            """).ToJsString();

        // sum(0..249) = 249 * 250 / 2 = 31125
        Assert.Equal("250|31125|248|true", result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<JsShape> WeakChild, int FirstShapeId) CreateTransientShape(string uniqueKey)
    {
        var child = JsShape.Empty.GetOrAddTransition(uniqueKey, out _);
        return (new WeakReference<JsShape>(child), child.ShapeId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<JsObject> RunTransientRuntimeWithUniqueShapes()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        var marker = rt.Evaluate("""
            const created = [];
            for (let i = 0; i < 300; i++) {
              const o = {};
              o['transient_' + i] = i;
              created.push(o);
            }
            created[0]
            """).AsObject!;
        return new WeakReference<JsObject>(marker);
    }

    [Fact]
    public void JsShape_WeakTransitions_ReclaimDeadShapesAndTransientRuntimes()
    {
        var uniqueKey = $"__weak_shape_{Guid.NewGuid():N}";
        var (weakShape, firstShapeId) = CreateTransientShape(uniqueKey);
        ForceFullGc();
        Assert.False(weakShape.TryGetTarget(out _), "Unreferenced JsShape transition should be reclaimed by GC.");

        // Re-adding the same key allocates a fresh shape (old one was not pinned strongly).
        var recreated = JsShape.Empty.GetOrAddTransition(uniqueKey, out int slot);
        Assert.Equal(0, slot);
        Assert.NotEqual(firstShapeId, recreated.ShapeId);

        var weakObj = RunTransientRuntimeWithUniqueShapes();
        ForceFullGc();
        Assert.False(weakObj.TryGetTarget(out _), "Objects from a dropped JsRuntime should not be pinned by JsShape.");
    }

    [Fact]
    public void LazyJsFunction_NameLengthPrototype_PreserveFullEs6Semantics()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        var result = rt.Evaluate("""
            function greet(a, b, c = 1) { return a + b; }
            const nameOk = greet.name === 'greet';
            const lenOk = greet.length === 2;

            // Default prototype + constructor + instanceof
            const proto = greet.prototype;
            const protoOk = proto !== undefined && proto.constructor === greet;
            const inst = new greet(1, 2);
            const instOk = inst instanceof greet;

            // Descriptors and own property names
            const dName = Object.getOwnPropertyDescriptor(greet, 'name');
            const dLen = Object.getOwnPropertyDescriptor(greet, 'length');
            const dProto = Object.getOwnPropertyDescriptor(greet, 'prototype');
            const descOk =
              dName.value === 'greet' && dName.writable === false && dName.enumerable === false && dName.configurable === true &&
              dLen.value === 2 && dLen.writable === false && dLen.enumerable === false && dLen.configurable === true &&
              dProto.value === proto && dProto.writable === true && dProto.enumerable === false && dProto.configurable === false;
            const ownNames = Object.getOwnPropertyNames(greet);
            const ownOk = ownNames.includes('name') && ownNames.includes('length') && ownNames.includes('prototype');

            // Custom prototype assignment
            function Custom() {}
            const customProto = { tag: 'custom' };
            Custom.prototype = customProto;
            const customInst = new Custom();
            const customProtoOk = customInst.tag === 'custom' && (customInst instanceof Custom);

            // Non-writable prototype preservation (Babel pattern)
            function Locked() {}
            const lockedProto = Locked.prototype;
            Object.defineProperty(Locked, 'prototype', { writable: false });
            const lockedDesc = Object.getOwnPropertyDescriptor(Locked, 'prototype');
            const lockedOk = Locked.prototype === lockedProto && lockedDesc.writable === false;

            // class extends
            class Base { constructor(x) { this.x = x; } }
            class Sub extends Base { constructor(x, y) { super(x); this.y = y; } }
            const sub = new Sub(3, 4);
            const classOk = (sub instanceof Sub) && (sub instanceof Base) && sub.x === 3 && sub.y === 4;

            // Arrow functions have NO own prototype
            const arrow = (p, q, ...rest) => p + q;
            const arrowOk = !Object.prototype.hasOwnProperty.call(arrow, 'prototype') && arrow.prototype === undefined && arrow.length === 2;

            [nameOk, lenOk, protoOk, instOk, descOk, ownOk, customProtoOk, lockedOk, classOk, arrowOk].join('|');
            """).ToJsString();

        Assert.Equal(string.Join('|', Enumerable.Repeat("true", 10)), result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference<DomDocument>> NavigateFirstPageAndReplaceAsync(BrowserPage page)
    {
        await page.SetContentAsync("""
            <html>
              <body>
                <script>
                  window.__oldBlob = new Array(5000).fill('payload');
                  for (let i = 0; i < 1250; i++) {
                    console.log('msg-' + i);
                  }
                </script>
                <p>Page 1</p>
              </body>
            </html>
            """);
        // Console log ring cap is 1000
        Assert.Equal(1000, page.ConsoleLogs.Count);
        var oldDocRef = new WeakReference<DomDocument>(page.Document);

        await page.SetContentAsync("<html><body><p>Page 2</p></body></html>");
        Assert.Empty(page.ConsoleLogs);
        Assert.Equal("undefined", page.Evaluate("typeof window.__oldBlob").ToJsString());
        return oldDocRef;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<DomDocument> CloseAndCaptureWeakDoc(BrowserContext ctx, BrowserPage page)
    {
        var docRef = new WeakReference<DomDocument>(page.Document);
        ctx.ClosePage(page.Id);
        return docRef;
    }

    [Fact]
    public async Task BrowserPage_NavigationAndClose_ReleaseOldStateAndBoundConsoleLogs()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();

        var oldDocRef = await NavigateFirstPageAndReplaceAsync(page);
        ForceFullGc();
        Assert.False(oldDocRef.TryGetTarget(out _), "Previous DomDocument should be collectible after navigation.");

        var currentDocRef = CloseAndCaptureWeakDoc(ctx, page);
        Assert.Empty(ctx.Pages);
        ForceFullGc();
        Assert.False(currentDocRef.TryGetTarget(out _), "Closed page DomDocument should be collectible.");
    }

    [Fact]
    public void InlineCaches_MonomorphicPolymorphicMegamorphicAndDictionaryMode_ReturnExactValues()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        var result = rt.Evaluate("""
            function readX(o) { return o.x; }
            function writeX(o, v) { o.x = v; }

            // Monomorphic (same shape)
            const mono1 = { x: 1 };
            const mono2 = { x: 2 };
            let monoSum = 0;
            for (let i = 0; i < 20; i++) {
              writeX(mono1, readX(mono1) + 1);
              monoSum += readX(mono1) + readX(mono2);
            }

            // Polymorphic (3 distinct shapes)
            const poly = [
              { x: 10, a: 1 },
              { x: 20, b: 2 },
              { x: 30, c: 3 }
            ];
            let polySum = 0;
            for (let i = 0; i < 30; i++) {
              const o = poly[i % 3];
              writeX(o, readX(o) + 2);
              polySum += readX(o);
            }

            // Megamorphic (6 distinct shapes)
            const mega = [
              { x: 1, m0: 0 },
              { x: 2, m1: 0 },
              { x: 3, m2: 0 },
              { x: 4, m3: 0 },
              { x: 5, m4: 0 },
              { x: 6, m5: 0 }
            ];
            let megaSum = 0;
            for (let i = 0; i < 60; i++) {
              const o = mega[i % 6];
              writeX(o, readX(o) + 3);
              megaSum += readX(o);
            }

            // Dictionary-mode object (>64 properties)
            const dict = { x: 100 };
            for (let i = 0; i < 80; i++) {
              dict['p' + i] = i;
            }
            let dictSum = 0;
            for (let i = 0; i < 10; i++) {
              writeX(dict, readX(dict) + 5);
              dictSum += readX(dict);
            }

            // Mix dictionary-mode and fast-shape objects through the exact same IC site
            const mixedSum = readX(mono1) + readX(poly[0]) + readX(mega[0]) + readX(dict);
            [monoSum, polySum, megaSum, dictSum, mixedSum].join('|');
            """).ToJsString();

        // Compare directly against tree-walker interpreter for guaranteed exact parity
        var astRt = new JsRuntime { UseBytecodeVm = false };
        var expected = astRt.Evaluate("""
            function readX(o) { return o.x; }
            function writeX(o, v) { o.x = v; }
            const mono1 = { x: 1 };
            const mono2 = { x: 2 };
            let monoSum = 0;
            for (let i = 0; i < 20; i++) {
              writeX(mono1, readX(mono1) + 1);
              monoSum += readX(mono1) + readX(mono2);
            }
            const poly = [
              { x: 10, a: 1 },
              { x: 20, b: 2 },
              { x: 30, c: 3 }
            ];
            let polySum = 0;
            for (let i = 0; i < 30; i++) {
              const o = poly[i % 3];
              writeX(o, readX(o) + 2);
              polySum += readX(o);
            }
            const mega = [
              { x: 1, m0: 0 },
              { x: 2, m1: 0 },
              { x: 3, m2: 0 },
              { x: 4, m3: 0 },
              { x: 5, m4: 0 },
              { x: 6, m5: 0 }
            ];
            let megaSum = 0;
            for (let i = 0; i < 60; i++) {
              const o = mega[i % 6];
              writeX(o, readX(o) + 3);
              megaSum += readX(o);
            }
            const dict = { x: 100 };
            for (let i = 0; i < 80; i++) {
              dict['p' + i] = i;
            }
            let dictSum = 0;
            for (let i = 0; i < 10; i++) {
              writeX(dict, readX(dict) + 5);
              dictSum += readX(dict);
            }
            const mixedSum = readX(mono1) + readX(poly[0]) + readX(mega[0]) + readX(dict);
            [monoSum, polySum, megaSum, dictSum, mixedSum].join('|');
            """).ToJsString();

        Assert.Equal(expected, result);
    }
}
