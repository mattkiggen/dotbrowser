using DotBrowser.Core.Browser;
using DotBrowser.Core.JavaScript;
using DotBrowser.Protocols.Http;
using Xunit;

namespace DotBrowser.Tests;

public class SpaSupportTests
{
    [Fact]
    public async Task CssStyleSheet_DynamicInsertDeleteAndReplaceSync_UpdatesComputedStylesAndRender()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        page.SetViewport(200, 120);
        await page.SetContentAsync("""
            <!DOCTYPE html>
            <html>
              <head></head>
              <body style="margin:0; background:#ffffff;">
                <div id="target" class="box" style="width:100px; height:60px;">Styled</div>
              </body>
            </html>
            """);

        // Create <style>, append to head, check sheet identity & document.styleSheets
        var setup = page.Evaluate("""
            const styleEl = document.createElement('style');
            document.head.appendChild(styleEl);
            const sheet = styleEl.sheet;
            const sameSheet = styleEl.sheet === sheet;
            const listedIdx = Array.from(document.styleSheets).findIndex(s => s.ownerNode === styleEl);
            const ownerMatches = listedIdx >= 0 && document.styleSheets[listedIdx].ownerNode === styleEl;
            const isCssSheet = sheet.type === 'text/css' && sheet.href === null && sheet.disabled === false;

            const insertedIdx = sheet.insertRule('.box { color: rgb(255, 0, 0); background-color: rgb(0, 128, 0); }', 0);
            const rulesLen = sheet.cssRules.length;
            const cssText = sheet.cssRules[0].cssText;
            const parentMatches = sheet.cssRules[0].parentStyleSheet === sheet;

            const target = document.getElementById('target');
            const cs1 = window.getComputedStyle(target);
            const color1 = cs1.getPropertyValue('color');
            const bg1 = cs1.backgroundColor;

            // Save references for subsequent checks
            window.__testSheet = sheet;
            window.__testTarget = target;

            JSON.stringify({ sameSheet, ownerMatches, isCssSheet, insertedIdx, rulesLen, cssText, parentMatches, color1, bg1 });
            """).ToJsString();

        Assert.Contains("\"sameSheet\":true", setup);
        Assert.Contains("\"ownerMatches\":true", setup);
        Assert.Contains("\"isCssSheet\":true", setup);
        Assert.Contains("\"insertedIdx\":0", setup);
        Assert.Contains("\"rulesLen\":1", setup);
        Assert.Contains("\"parentMatches\":true", setup);
        Assert.Contains(".box", setup);
        Assert.Contains("rgb(255, 0, 0)", setup);
        Assert.Contains("rgb(0, 128, 0)", setup);

        // Verify the dynamically inserted background color actually renders into pixels!
        var tree = page.RenderLayout();
        var rect = tree.GetBoundingRect(page.Document.QuerySelector("#target")!);
        var img = DotBrowser.Core.Rendering.SoftwareRasterizer.Render(tree, 200, 120);
        int px = ((int)(rect.Y + 10) * 200 + (int)(rect.X + 10)) * 4;
        Assert.Equal(0, img.RgbaPixels[px]);
        Assert.Equal(128, img.RgbaPixels[px + 1]);
        Assert.Equal(0, img.RgbaPixels[px + 2]);

        // deleteRule(0) clears the style
        var afterDelete = page.Evaluate("""
            window.__testSheet.deleteRule(0);
            const cs2 = window.getComputedStyle(window.__testTarget);
            window.__testSheet.cssRules.length + '|' + cs2.getPropertyValue('color');
            """).ToJsString();
        Assert.StartsWith("0|", afterDelete);
        Assert.DoesNotContain("rgb(255, 0, 0)", afterDelete);

        // replaceSync updates the style again
        var afterReplace = page.Evaluate("""
            window.__testSheet.replaceSync('.box { color: rgb(0, 0, 255); }');
            const cs3 = window.getComputedStyle(window.__testTarget);
            window.__testSheet.cssRules.length + '|' + cs3.getPropertyValue('color');
            """).ToJsString();
        Assert.Equal("1|rgb(0, 0, 255)", afterReplace);

        // replace() returns a Promise resolving to the sheet
        page.Evaluate("""
            window.__replaceOk = false;
            window.__testSheet.replace('.box { color: rgb(10, 20, 30); }').then(s => {
              window.__replaceOk = (s === window.__testSheet);
            });
            """);
        Assert.Equal("true", page.Evaluate("String(window.__replaceOk)").ToJsString());
        Assert.Equal("rgb(10, 20, 30)", page.Evaluate("window.getComputedStyle(window.__testTarget).getPropertyValue('color')").ToJsString());
    }

    [Fact]
    public void CssStyleSheet_ConstructableAdoptedConstantsAndBoundsChecks()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var result = page.Evaluate("""
            const constructed = new CSSStyleSheet();
            const ownerIsNull = constructed.ownerNode === null;
            const consts = CSSRule.STYLE_RULE === 1 && CSSRule.MEDIA_RULE === 4 && CSSRule.KEYFRAMES_RULE === 7 && CSSRule.KEYFRAME_RULE === 8;
            document.adoptedStyleSheets = [constructed];
            const adoptedCount = document.adoptedStyleSheets.length;

            let insertOutOfBounds = false;
            try { constructed.insertRule('.a { color: red; }', 5); } catch (e) { insertOutOfBounds = true; }

            let insertNegative = false;
            try { constructed.insertRule('.a { color: red; }', -1); } catch (e) { insertNegative = true; }

            let deleteOutOfBounds = false;
            try { constructed.deleteRule(0); } catch (e) { deleteOutOfBounds = true; }

            [ownerIsNull, consts, adoptedCount === 1, insertOutOfBounds, insertNegative, deleteOutOfBounds].join('|');
            """).ToJsString();

        Assert.Equal("true|true|true|true|true|true", result);
    }

    [Fact]
    public void ErrorStack_AlwaysString_AndRuntimeTypeErrorInstanceof()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const e1 = new Error('x');
            const e2 = new TypeError('y');
            function boom() {
              const undef = undefined;
              return undef.nope;
            }
            let caught = null;
            try {
              boom();
            } catch (e) {
              caught = e;
            }
            const stacksAreStrings =
              typeof e1.stack === 'string' && e1.stack.trim().length > 0 &&
              typeof e2.stack === 'string' && e2.stack.trim().length > 0 &&
              typeof caught.stack === 'string' && caught.stack.trim().length > 0;
            const stackMentionsBoom = caught.stack.includes('boom');
            const instanceofOk = (caught instanceof TypeError) && (caught instanceof Error);
            const isErrorOk = Error.isError(e1) && Error.isError(caught) && !Error.isError({});
            [stacksAreStrings, stackMentionsBoom, instanceofOk, isErrorOk].join('|');
            """).ToJsString();

        Assert.Equal("true|true|true|true", result);
    }

    [Fact]
    public void OptionalChaining_ShortCircuitsSameChain_ButThrowsOutsideParens()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const e = null;
            const c1 = e?.params.categorySlug === undefined;
            const c2 = e?.a[0].b() === undefined;
            const c3 = ({ params: { categorySlug: 'fps' } })?.params.categorySlug === 'fps';
            let threwAfterParens = false;
            let threwTypeError = false;
            try {
              const bad = (e?.params).categorySlug;
            } catch (err) {
              threwAfterParens = true;
              threwTypeError = err instanceof TypeError;
            }
            [c1, c2, c3, threwAfterParens, threwTypeError].join('|');
            """).ToJsString();

        Assert.Equal("true|true|true|true|true", result);
    }

    [Fact]
    public void TaggedTemplates_PassCookedRawPreserveThisAndSupportStringRaw()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            function tag(strings, ...vals) {
              return {
                cooked: strings.join('|'),
                raw: strings.raw.join('|'),
                vals: vals.join(','),
                hasRaw: Array.isArray(strings.raw)
              };
            }
            const t1 = tag`a\n${1}b${2}c`;
            const obj = {
              prefix: 'styled:',
              div(strings, ...vals) {
                return this.prefix + strings[0] + vals[0];
              }
            };
            const t2 = obj.div`color:${'red'}`;
            const rawStr = String.raw`hello\n${42}!`;
            [t1.hasRaw, t1.raw, t1.vals, t1.cooked.includes('\n'), t2, rawStr].join('::');
            """).ToJsString();

        Assert.Equal(@"true::a\n|b|c::1,2::true::styled:color:red::hello\n42!", result);
    }

    [Fact]
    public void CryptoSubtleDigest_Sha256MatchesExpectedHex()
    {
        var rt = new JsRuntime();
        rt.Evaluate("""
            globalThis.__hash = '';
            crypto.subtle.digest('SHA-256', new TextEncoder().encode('abc')).then(buf => {
              const bytes = new Uint8Array(buf);
              let hex = '';
              for (let i = 0; i < bytes.length; i++) {
                hex += bytes[i].toString(16).padStart(2, '0');
              }
              globalThis.__hash = bytes.length + ':' + hex;
            });
            """);
        // crypto.subtle.digest uses a microtask; drain before checking
        rt.DrainMicrotasksAndTimers();
        var hash = rt.Evaluate("globalThis.__hash").ToJsString();
        Assert.Equal("32:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
    }

    [Fact]
    public void Parser_SupportsEs2020PlusSyntaxAndGeneratorsAndPrivateFields()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            <!-- html comment in script
            const numStr = 1..toString();

            class WithStatic {
              #secret = 41;
              static value = 0;
              static { WithStatic.value = 99; }
              getSecret() { return this.#secret + 1; }
            }
            const inst = new WithStatic();

            function* base(n) {
              for (let i = 0; i < n; i++) yield i;
            }
            function* range(n) {
              yield* base(n);
            }
            const collected = [];
            for (const x of range(3)) collected.push(x);

            function* naturals() {
              let i = 1;
              while (true) yield i++;
            }
            const gen = naturals();
            const firstTwo = gen.next().value + ',' + gen.next().value;

            function* echo() {
              const a = yield 10;
              return a * 2;
            }
            const eg = echo();
            const e1 = eg.next().value;
            const e2 = eg.next(7).value;

            let optCatch = false;
            try { throw new Error('x'); } catch { optCatch = true; }

            const yield = 55;
            [numStr, WithStatic.value, inst.getSecret(), collected.join(''), firstTwo, e1 + ':' + e2, optCatch, yield].join('|');
            """).ToJsString();

        Assert.Equal("1|99|42|012|1,2|10:14|true|55", result);

        // for await..of
        var asyncRt = new JsRuntime();
        asyncRt.Evaluate("""
            globalThis.__asyncSum = 0;
            async function runForAwait() {
              const items = [Promise.resolve(10), Promise.resolve(20), 12];
              let s = 0;
              for await (const v of items) s += v;
              globalThis.__asyncSum = s;
            }
            runForAwait();
            """);
        asyncRt.DrainMicrotasksAndTimers();
        Assert.Equal("42", asyncRt.Evaluate("globalThis.__asyncSum").ToJsString());
    }

    [Fact]
    public async Task WebApis_SupportPerformanceBlobMessageChannelMatchMediaCssSupportsDomParserAndShadow()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.SetContentAsync("<!DOCTYPE html><html><head></head><body><div id='host'><span id='child'>hi</span></div></body></html>");

        var res = page.Evaluate("""
            performance.mark('m1');
            performance.mark('m2');
            performance.measure('span', 'm1', 'm2');
            const perfOk = performance.getEntriesByName('m1').length >= 1 && performance.getEntriesByName('span').length >= 1;

            const blob = new Blob(['hello'], { type: 'text/plain' });
            const file = new File(['abc'], 'a.txt', { type: 'text/plain' });
            const burl = URL.createObjectURL(blob);
            const urlOk = typeof burl === 'string' && burl.startsWith('blob:') && file.name === 'a.txt';
            URL.revokeObjectURL(burl);

            const mc = new MessageChannel();
            globalThis.__mcMsg = '';
            mc.port1.onmessage = (ev) => { globalThis.__mcMsg = ev.data; };
            mc.port2.postMessage('pong');

            globalThis.__qm = false;
            queueMicrotask(() => { globalThis.__qm = true; });

            const mm = window.matchMedia('(min-width: 100px)');
            const cssOk = window.CSS.supports('display', 'flex');

            const parsed = new DOMParser().parseFromString('<p id="dp">Parsed</p>', 'text/html');
            const dpText = parsed.getElementById('dp').textContent;

            const host = document.getElementById('host');
            const child = document.getElementById('child');
            host.insertAdjacentHTML('beforeend', '<em id="adj">ok</em>');
            const containsOk = host.contains(child) && child.isConnected;

            const nsEl = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            const sr = host.attachShadow({ mode: 'open' });

            const docOk =
              document.visibilityState === 'visible' &&
              document.defaultView === window &&
              document.scrollingElement !== null &&
              typeof document.domain === 'string' &&
              window.top === window &&
              window.parent === window &&
              typeof window.isSecureContext === 'boolean' &&
              typeof window.origin === 'string';

            [perfOk, urlOk, mm.matches, cssOk, dpText, containsOk, host.querySelector('#adj').textContent, nsEl.tagName.toLowerCase(), Boolean(sr), docOk].join('|');
            """).ToJsString();

        Assert.Equal("true|true|true|true|Parsed|true|ok|svg|true|true", res);
        Assert.Equal("pong", page.Evaluate("globalThis.__mcMsg").ToJsString());
        Assert.Equal("true", page.Evaluate("String(globalThis.__qm)").ToJsString());
    }

    [Fact]
    public async Task BrowserPage_DynamicSpaLoading_SkipsNomoduleSetsCurrentScriptAndLoadsDynamicChunk()
    {
        await using var server = new RawHttpServer("127.0.0.1", 0, async (ctx, ct) =>
        {
            if (ctx.Request.Path == "/")
            {
                await ctx.SendTextAsync(200, """
                    <!DOCTYPE html>
                    <html>
                      <body>
                        <div id="root">boot</div>
                        <script nomodule>document.getElementById('root').textContent = 'NOMODULE';</script>
                        <script id="main" src="/main.js"></script>
                      </body>
                    </html>
                    """, "text/html; charset=utf-8", ct);
                return;
            }
            if (ctx.Request.Path == "/main.js")
            {
                await ctx.SendTextAsync(200, """
                    globalThis.__curId = document.currentScript ? document.currentScript.id : '';
                    const s = document.createElement('script');
                    s.src = '/chunk.js';
                    s.onload = () => {
                      const ch = new MessageChannel();
                      ch.port1.onmessage = (e) => {
                        document.getElementById('root').textContent = e.data;
                      };
                      ch.port2.postMessage('chunk:' + globalThis.__chunkLoaded + ':cur=' + globalThis.__curId);
                    };
                    document.body.appendChild(s);
                    """, "application/javascript", ct);
                return;
            }
            if (ctx.Request.Path == "/chunk.js")
            {
                await ctx.SendTextAsync(200, "globalThis.__chunkLoaded = 'yes';", "application/javascript", ct);
                return;
            }
            await ctx.SendTextAsync(404, "not found", "text/plain", ct);
        });
        server.Start();

        using var bctx = new BrowserContext();
        var page = bctx.NewPage();
        await page.NavigateAsync($"http://127.0.0.1:{server.Port}/");

        Assert.Equal("chunk:yes:cur=main", page.Evaluate("document.getElementById('root').textContent").ToJsString());
    }

    [Fact]
    public void ReservedKeywordDestructuring_WorksForAliasedForms_AndRejectsShorthand()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const src = { continue: 1, default: 2, class: 3, extra: 4 };
            const { continue: c, default: d, class: k, ...rest } = src;

            function take({ return: r, for: f }) { return r + ':' + f; }
            const pRes = take({ return: 'R', for: 'F' });

            let a1 = 0, a2 = 0;
            ({ if: a1, else: a2 } = { if: 7, else: 8 });

            [c, d, k, rest.extra, pRes, a1, a2].join('|');
            """).ToJsString();

        Assert.Equal("1|2|3|4|R:F|7|8", result);
        Assert.ThrowsAny<Exception>(() => rt.Evaluate("const { continue } = { continue: 1 };"));
    }

    [Fact]
    public void NativeFunctions_InheritFunctionPrototype_WhileObjectCreateNullStaysNull()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var result = page.Evaluate("""
            const fn = window.CSS.supports;
            const bound = fn.bind(window.CSS);
            const boundOk = bound('display', 'block');
            const sliced = Array.prototype.slice.call([10, 20, 30], 1).join(',');
            const applied = Array.prototype.slice.apply([1, 2, 3, 4], [2]).join(',');
            const protoOk =
              (fn instanceof Function) &&
              Object.getPrototypeOf(fn) === Function.prototype &&
              Reflect.getPrototypeOf(fn) === Function.prototype &&
              ('bind' in fn);
            const nullObj = Object.create(null);
            const nullProtoOk = Object.getPrototypeOf(nullObj) === null;
            [boundOk, sliced, applied, protoOk, nullProtoOk].join('|');
            """).ToJsString();

        Assert.Equal("true|20,30|3,4|true|true", result);
    }

    [Fact]
    public void BytecodeVm_HoistedClosuresConstMutationAndForLetCapture()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        var result = rt.Evaluate("""
            const mutual = isEven(6) + ':' + isOdd(5);
            function isEven(n) { return n === 0 ? true : isOdd(n - 1); }
            function isOdd(n) { return n === 0 ? false : isEven(n - 1); }

            function outer() {
              return inner();
              function inner() {
                return () => laterConst + laterLet + new LaterClass().v;
              }
            }
            const laterConst = 10;
            let laterLet = 20;
            class LaterClass { constructor() { this.v = 12; } }
            const captured = outer()();

            let constThrew = false;
            try {
              const x = 1;
              x = 2;
            } catch (e) {
              constThrew = e instanceof TypeError;
            }

            const fns = [];
            for (let i = 0; i < 3; i++) {
              fns.push(() => i);
            }
            const loopVals = fns.map(f => f()).join(',');

            [mutual, captured, constThrew, loopVals].join('|');
            """).ToJsString();

        Assert.Equal("true:true|42|true|0,1,2", result);
    }

    [Fact]
    public void IntlBuiltIns_AndEnrichedTypeErrorMessages_Work()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const nf = new Intl.NumberFormat('en-US').format(1234.5);
            const dtf = typeof new Intl.DateTimeFormat('en-US').format(new Date(Date.UTC(2025, 0, 15)));
            const pr = new Intl.PluralRules('en-US').select(1);
            const rtf = typeof new Intl.RelativeTimeFormat('en-US').format(-1, 'day');
            const cmp = new Intl.Collator('en-US').compare('a', 'b');
            const lf = new Intl.ListFormat('en-US').format(['a', 'b']);
            const dn = typeof new Intl.DisplayNames(['en'], { type: 'region' }).of('US');
            const seg = [...new Intl.Segmenter('en').segment('hi')].length;
            const canon = Intl.getCanonicalLocales('en_us').length >= 0;
            const sv = Array.isArray(Intl.supportedValuesOf('calendar'));
            const sl = Array.isArray(Intl.NumberFormat.supportedLocalesOf(['en-US']));

            let readErr = '';
            try { const o = undefined; o.foo; } catch (e) { readErr = e.message; }
            let callErr = '';
            try { const missingFn = undefined; missingFn(); } catch (e) { callErr = e.message; }

            [Boolean(nf), dtf === 'string', Boolean(pr), rtf === 'string', cmp < 0, Boolean(lf), dn === 'string', seg >= 1, canon, sv, sl, readErr.includes("reading 'foo'"), callErr.includes('not a function')].join('|');
            """).ToJsString();

        Assert.Equal(string.Join('|', Enumerable.Repeat("true", 13)), result);
    }

    [Fact]
    public void Es6ObjectAndMathBuiltIns_Work()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            const proto = { p: 1 };
            const obj = Object.create(proto);
            const sym = Symbol('s');
            Object.defineProperties(obj, {
              a: { value: 10, enumerable: true, writable: true, configurable: true },
              h: { value: 20, enumerable: false, writable: true, configurable: true },
              [sym]: { value: 30, enumerable: true, configurable: true }
            });

            const objCheck = [
              obj.propertyIsEnumerable('a') === true,
              obj.propertyIsEnumerable('h') === false,
              proto.isPrototypeOf(obj) === true,
              Object.getOwnPropertyNames(obj).includes('h'),
              Object.getOwnPropertySymbols(obj).includes(sym),
              Object.getOwnPropertyDescriptors(obj).a.value === 10
            ].join(',');

            const mathOk =
              Math.imul(3, 4) === 12 &&
              Math.clz32(1) === 31 &&
              Math.fround(1.5) === 1.5 &&
              Math.hypot(3, 4) === 5 &&
              Math.sinh(0) === 0 &&
              Math.cosh(0) === 1 &&
              Math.log1p(0) === 0 &&
              Math.expm1(0) === 0;

            [objCheck, mathOk].join('|');
            """).ToJsString();

        Assert.Equal("true,true,true,true,true,true|true", result);
    }

    [Fact]
    public void NamedFunctionExpressionShadowing_AndCanvas2dContext_Work()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var result = page.Evaluate("""
            function walkOuter(e) {
              const out = [];
              !function e(node) {
                out.push(node.v);
                (node.c || []).forEach(n => e(n));
              }(e);
              return out.join(',');
            }
            const treeWalk = walkOuter({ v: 1, c: [{ v: 2 }, { v: 3 }] });

            function shadowParam(shadowParam) { return shadowParam * 2; }
            const pShadow = shadowParam(21);

            const path = new Path2D();
            path.moveTo(0, 0);
            path.lineTo(10, 10);
            const canvas = document.createElement('canvas');
            const c2d = canvas.getContext('2d');
            const c2dOk =
              (c2d instanceof CanvasRenderingContext2D) &&
              typeof c2d.measureText('hello').width === 'number';

            [treeWalk, pShadow, c2dOk].join('|');
            """).ToJsString();

        Assert.Equal("1,2,3|42|true", result);
    }

    [Fact]
    public void ObjectDefineProperty_PreservesPartialDescriptors()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            function Sub() {}
            const origProto = Sub.prototype;
            Object.defineProperty(Sub, 'prototype', { writable: false });
            const protoPreserved = Sub.prototype === origProto;

            const o = { x: 42 };
            Object.defineProperty(o, 'x', { enumerable: false });
            const xd = Object.getOwnPropertyDescriptor(o, 'x');
            const valPreserved = xd.value === 42 && xd.writable === true && xd.enumerable === false;

            let backing = 5;
            Object.defineProperty(o, 'acc', {
              get() { return backing; },
              configurable: true
            });
            Object.defineProperty(o, 'acc', {
              set(v) { backing = v; }
            });
            o.acc = 99;
            const accPreserved = o.acc === 99;

            [protoPreserved, valPreserved, accPreserved].join('|');
            """).ToJsString();

        Assert.Equal("true|true|true", result);
    }

    [Fact]
    public void DateBuiltIns_AndHtmlElementAndImage_Work()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var result = page.Evaluate("""
            const utc = Date.UTC(2024, 0, 1);
            const leap = new Date(2024, 1, 1);
            leap.setMonth(leap.getMonth() + 1, 0);
            const nonLeap = new Date(2023, 1, 1);
            nonLeap.setMonth(nonLeap.getMonth() + 1, 0);
            const rollover = new Date(2025, 0, 1);
            rollover.setDate(32);
            const cloned = new Date(rollover);
            const invalid = new Date(NaN);
            const dateStr = Date();

            const img = new Image(10, 20);
            const checks = [
              !Number.isNaN(utc),
              leap.getDate() === 29,
              nonLeap.getDate() === 28,
              rollover.getMonth() === 1,
              rollover.getDate() === 1,
              cloned.getTime() === rollover.getTime(),
              Number.isNaN(invalid.getTime()),
              typeof dateStr === 'string',
              window.document !== undefined,
              typeof HTMLElement === 'function',
              img.getAttribute('width') === '10' && img.getAttribute('height') === '20'
            ];

            checks.join(',');
            """).ToJsString();

        Assert.Equal(string.Join(',', Enumerable.Repeat("true", 11)), result);
    }

    [Fact]
    public void NamedClassExpressionShadowing_StaticBlock_AndEscapeUnescape_Work()
    {
        var rt = new JsRuntime();
        var result = rt.Evaluate("""
            function webpackModule(e) {
              const Exported = class e {
                constructor(v) { this.v = v instanceof e ? v.v : v; }
                static build(v) { return new e(v); }
              };
              return Exported;
            }
            const Cls = webpackModule(123);
            const a = Cls.build(7);
            const b = new Cls(a);

            class Counter {
              static init = 0;
              static { Counter.init = 10; }
            }

            const esc = escape('a b');
            const unesc = unescape(esc);
            [a.v, b.v, Counter.init, unesc].join('|');
            """).ToJsString();

        Assert.Equal("7|7|10|a b", result);
    }

    [Fact]
    public void DeepRecursion_MessageChannelMacrotask_AndLongTimerGuard_Work()
    {
        // 700-frame recursion succeeds (MaxFrames raised to 4096), while true infinite recursion still throws RangeError
        var rt = new JsRuntime { UseBytecodeVm = true };
        var depthRes = rt.Evaluate("""
            function rec(n) {
              if (n <= 0) return 0;
              return 1 + rec(n - 1);
            }
            rec(700);
            """).ToNumber();
        Assert.Equal(700, depthRes);

        var infRt = new JsRuntime { UseBytecodeVm = true };
        Assert.Equal("true", infRt.Evaluate("""
            let caught = false;
            try {
              function inf() { return inf(); }
              inf();
            } catch (e) {
              caught = e instanceof RangeError;
            }
            String(caught);
            """).ToJsString());

        // MessageChannel.postMessage runs as a macrotask after Promise.then and queueMicrotask
        var mcRt = new JsRuntime { UseBytecodeVm = true };
        mcRt.Evaluate("""
            globalThis.__order = [];
            const ch = new MessageChannel();
            ch.port1.onmessage = () => globalThis.__order.push('mc');
            Promise.resolve().then(() => globalThis.__order.push('promise'));
            queueMicrotask(() => globalThis.__order.push('micro'));
            ch.port2.postMessage('go');
            globalThis.__order.push('sync');
            """);
        mcRt.DrainMicrotasksAndTimers();
        Assert.Equal("sync,promise,micro,mc", mcRt.Evaluate("globalThis.__order.join(',')").ToJsString());

        // Long setTimeout(120000) does NOT fire during default 250ms DrainMicrotasksAndTimers, while 0ms and 50ms DO fire
        var timerRt = new JsRuntime { UseBytecodeVm = true };
        timerRt.Evaluate("""
            globalThis.__timers = [];
            setTimeout(() => globalThis.__timers.push('t120s'), 120000);
            setTimeout(() => globalThis.__timers.push('t50'), 50);
            setTimeout(() => globalThis.__timers.push('t0'), 0);
            """);
        timerRt.DrainMicrotasksAndTimers();
        Assert.Equal("t0,t50", timerRt.Evaluate("globalThis.__timers.join(',')").ToJsString());
    }

    [Fact]
    public async Task BrowserPage_ParallelDynamicChunks_PreserveOrderFireOnloadAndApplyStyles()
    {
        await using var server = new RawHttpServer("127.0.0.1", 0, async (ctx, ct) =>
        {
            switch (ctx.Request.Path)
            {
                case "/":
                    await ctx.SendTextAsync(200, """
                        <!DOCTYPE html>
                        <html>
                          <head></head>
                          <body>
                            <div id="badge" class="dyn">pending</div>
                            <script>
                              globalThis.__seq = [];
                              globalThis.__loads = 0;

                              const s1 = document.createElement('script');
                              s1.src = '/c1.js';
                              s1.onload = () => { globalThis.__loads++; globalThis.__seq.push('load1'); };

                              const s2 = document.createElement('script');
                              s2.src = '/c2.js';
                              s2.onload = () => { globalThis.__loads++; globalThis.__seq.push('load2'); };

                              const link = document.createElement('link');
                              link.rel = 'stylesheet';
                              link.href = '/dyn.css';
                              link.onload = () => { globalThis.__loads++; globalThis.__seq.push('loadCss'); };

                              document.head.appendChild(link);
                              document.head.appendChild(s1);
                              document.head.appendChild(s2);
                            </script>
                          </body>
                        </html>
                        """, "text/html; charset=utf-8", ct);
                    break;
                case "/c1.js":
                    await Task.Delay(30, ct); // intentionally slower than c2 to verify execution order is preserved
                    await ctx.SendTextAsync(200, "globalThis.__seq.push('exec1');", "application/javascript", ct);
                    break;
                case "/c2.js":
                    await ctx.SendTextAsync(200, "globalThis.__seq.push('exec2');", "application/javascript", ct);
                    break;
                case "/dyn.css":
                    await ctx.SendTextAsync(200, ".dyn { color: rgb(145, 70, 255); }", "text/css", ct);
                    break;
                default:
                    await ctx.SendTextAsync(404, "not found", "text/plain", ct);
                    break;
            }
        });
        server.Start();

        using var bctx = new BrowserContext();
        var page = bctx.NewPage();
        await page.NavigateAsync($"http://127.0.0.1:{server.Port}/");

        var summary = page.Evaluate("""
            const color = window.getComputedStyle(document.getElementById('badge')).getPropertyValue('color');
            const exec1 = globalThis.__seq.indexOf('exec1');
            const exec2 = globalThis.__seq.indexOf('exec2');
            [globalThis.__loads, exec1 >= 0 && exec2 > exec1, color].join('|');
            """).ToJsString();

        Assert.Equal("3|true|rgb(145, 70, 255)", summary);
    }

    [Fact]
    public async Task FlexboxNavbar_NoPillOverlapInsideViewportAndVerticallyCentered()
    {
        const int viewportWidth = 1280;
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        page.SetViewport(viewportWidth, 720);
        await page.SetContentAsync("""
            <!DOCTYPE html>
            <html>
              <body style="margin:0;">
                <nav style="display:flex; justify-content:space-between; align-items:center; height:50px; padding:0 12px; box-sizing:border-box; width:100%;">
                  <div style="display:flex; align-items:center;">
                    <a id="browse" href="/directory" style="white-space:nowrap; font-size:14px;">Browse</a>
                  </div>
                  <div style="display:flex; flex-grow:1; justify-content:center; padding:0 16px;">
                    <input id="search" type="text" placeholder="Search" style="width:320px; height:32px;">
                  </div>
                  <div style="display:flex; align-items:center; gap:8px;">
                    <button id="login" style="white-space:nowrap; padding:6px 12px;">Log In</button>
                    <button id="signup" style="white-space:nowrap; padding:6px 12px;">Sign Up</button>
                  </div>
                </nav>
              </body>
            </html>
            """);

        var tree = page.RenderLayout();
        var browseRect = tree.GetBoundingRect(page.Document.QuerySelector("#browse")!);
        var loginRect = tree.GetBoundingRect(page.Document.QuerySelector("#login")!);
        var signupRect = tree.GetBoundingRect(page.Document.QuerySelector("#signup")!);

        Assert.True(loginRect.X + loginRect.Width <= signupRect.X + 0.5f, $"Log In ({loginRect.X + loginRect.Width}) overlapped Sign Up ({signupRect.X})");
        Assert.True(signupRect.X + signupRect.Width <= viewportWidth, $"Sign Up right ({signupRect.X + signupRect.Width}) clipped viewport ({viewportWidth})");
        Assert.True(browseRect.Y > 5f, $"Browse should be vertically centered inside 50px bar, got Y={browseRect.Y}");
    }

    [Fact]
    public async Task ElementPrototype_ScrollGeometryPointerCaptureAndAnimateApis_Work()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.SetContentAsync("<!DOCTYPE html><html><body><div id='sc' style='width:200px; height:100px;'>Box</div></body></html>");

        var result = page.Evaluate("""
            const el = document.getElementById('sc');
            el.scrollTo(10, 20);
            const s1 = el.scrollLeft + ':' + el.scrollTop;
            el.scrollTo({ left: 5, top: 30, behavior: 'smooth' });
            const s2 = el.scrollLeft + ':' + el.scrollTop;
            el.scrollBy({ top: 15 });
            const s3 = el.scrollLeft + ':' + el.scrollTop;

            const rectsLen = el.getClientRects().length;
            el.setPointerCapture(1);
            const hasCap = el.hasPointerCapture(1);
            el.releasePointerCapture(1);

            const anim = el.animate([], 100);
            const animOk = anim.playState === 'finished' && typeof anim.cancel === 'function' && typeof anim.finished.then === 'function';
            const dimsOk = typeof el.clientWidth === 'number' && typeof el.offsetHeight === 'number';

            [s1, s2, s3, rectsLen, hasCap, animOk, dimsOk].join('|');
            """).ToJsString();

        Assert.Equal("10:20|5:30|5:45|1|false|true|true", result);
    }

    [Fact]
    public async Task PercentageHeightInsideAutoHeightWrapper_StaysWithin50pxNavbar()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        page.SetViewport(1280, 720);
        await page.SetContentAsync("""
            <!DOCTYPE html>
            <html>
              <body style="margin:0;">
                <div style="height:100%;">
                  <nav style="display:flex; align-items:center; justify-content:space-between; height:50px;">
                    <div style="display:flex; align-items:center;">
                      <div id="browseWrap" style="height:100%; display:flex; align-items:center;">
                        <a id="browse" href="/dir">Browse</a>
                      </div>
                    </div>
                    <div style="display:flex; align-items:center; flex-grow:1; justify-content:center;">
                      <div id="searchWrap" style="height:100%; display:flex; align-items:center;">
                        <input id="search" type="text" placeholder="Search" style="height:32px; width:240px;">
                      </div>
                    </div>
                    <div style="display:flex; align-items:center; gap:8px;">
                      <button id="login" style="height:30px;">Log In</button>
                      <button id="signup" style="height:30px;">Sign Up</button>
                    </div>
                  </nav>
                </div>
              </body>
            </html>
            """);

        var tree = page.RenderLayout();
        var browseRect = tree.GetBoundingRect(page.Document.QuerySelector("#browse")!);
        var browseWrapRect = tree.GetBoundingRect(page.Document.QuerySelector("#browseWrap")!);
        var searchRect = tree.GetBoundingRect(page.Document.QuerySelector("#search")!);

        Assert.True(browseWrapRect.Height <= 50.5f, $"Expected browseWrap height <= 50px, got {browseWrapRect.Height}");
        Assert.True(browseRect.Y >= 0f && browseRect.Y + browseRect.Height <= 50.5f, $"Expected Browse inside 0..50px navbar, got Y={browseRect.Y}, H={browseRect.Height}");
        Assert.True(searchRect.Y >= 0f && searchRect.Y + searchRect.Height <= 50.5f, $"Expected Search inside 0..50px navbar, got Y={searchRect.Y}, H={searchRect.Height}");
    }

    [Fact]
    public void PerTurnMaxSteps_AllowsSequentialTurnsNearLimit_WhileRejectingRunawayLoop()
    {
        // With MaxSteps = 1000, 3 sequential microtasks/timers each doing 600 loop iterations
        // (1800 total > 1000) MUST succeed because StepCount resets per turn.
        var rt = new JsRuntime(maxSteps: 1000) { UseBytecodeVm = true };
        rt.Evaluate("""
            globalThis.__turns = 0;
            function burn() {
              let s = 0;
              for (let i = 0; i < 600; i++) s += i;
              globalThis.__turns += s > 0 ? 1 : 0;
            }
            Promise.resolve().then(burn);
            Promise.resolve().then(burn);
            setTimeout(burn, 0);
            """);
        rt.DrainMicrotasksAndTimers();
        Assert.Equal("3", rt.Evaluate("globalThis.__turns").ToJsString());

        // A single runaway loop MUST still throw once it exceeds MaxSteps.
        var infRt = new JsRuntime(maxSteps: 1000) { UseBytecodeVm = true };
        Assert.ThrowsAny<Exception>(() => infRt.Evaluate("while (true) {}"));
    }

    [Fact]
    public void Lexer_SupportsUtf16SurrogateEscapesAndRegexAfterControlHeaders()
    {
        var rt = new JsRuntime();

        var res = rt.Evaluate("""
            const lone = "\uD800";
            const pair = "\uD83D\uDE00";
            const astral = "\u{1F600}";
            const braceSurrogate = "\u{D800}";
            const fromCp = String.fromCodePoint(0xD800, 0x1F600);

            let forHit = 0;
            for (let n = 0; n < 2; n++) /^ *-+: *$/.test(" ---: ") && forHit++;

            let ifHit = false;
            if (true) ifHit = /abc/.test("abc");

            let ifHeaderRegex = false;
            if (true) /abc/.test("abc") && (ifHeaderRegex = true);

            let blockRegex = false;
            if (true) { let x = 1; } /abc/.test("abc") && (blockRegex = true);

            const div1 = (10 + 2) / 3;
            const div2 = ((x) => x)(12) / 4;

            JSON.stringify({
                loneCode: lone.charCodeAt(0),
                pairEq: pair === astral,
                braceSurrCode: braceSurrogate.charCodeAt(0),
                fromCpLen: fromCp.length,
                forHit,
                ifHit,
                ifHeaderRegex,
                blockRegex,
                div1,
                div2,
            });
            """);

        Assert.Equal("{\"loneCode\":55296,\"pairEq\":true,\"braceSurrCode\":55296,\"fromCpLen\":3,\"forHit\":2,\"ifHit\":true,\"ifHeaderRegex\":true,\"blockRegex\":true,\"div1\":4,\"div2\":3}", res.ToJsString());
    }

    [Fact]
    public void NumberToExponential_AndXhrOverrideMimeType_Work()
    {
        var rt = new JsRuntime();

        var res = rt.Evaluate("""
            let rangeErr = "";
            try { (1).toExponential(Infinity); } catch (e) { rangeErr = e.name; }
            JSON.stringify({
                a: (12345).toExponential(3),
                b: (-69e-12).toExponential(4),
                c: (25).toExponential(0),
                d: (1).toExponential(),
                inf: (Infinity).toExponential(Infinity),
                rangeErr,
                xhrMime: typeof new XMLHttpRequest().overrideMimeType,
                numVal: (42).valueOf(),
            });
            """);

        Assert.Equal("{\"a\":\"1.235e+4\",\"b\":\"-6.9000e-11\",\"c\":\"3e+1\",\"d\":\"1e+0\",\"inf\":\"Infinity\",\"rangeErr\":\"RangeError\",\"xhrMime\":\"function\",\"numVal\":42}", res.ToJsString());
    }

    [Fact]
    public void PrimitiveWrappers_ThisValidation_IsRegExpAndCodePointAt_Work()
    {
        var rt = new JsRuntime();

        var res = rt.Evaluate("""
            function errName(fn) {
                try { fn(); return "NO_THROW"; } catch (e) { return e.name; }
            }
            const r = /./;
            r[Symbol.match] = false;
            const boxedStr = new String("abc");
            const boxedNum = new Number(42);
            const boxedBool = new Boolean(false);

            JSON.stringify({
                strToStrObj: errName(() => String.prototype.toString.call({})),
                strValOfObj: errName(() => String.prototype.valueOf.call({})),
                strToStrPrim: String.prototype.toString.call("hi"),
                strToStrProto: String.prototype.toString.call(String.prototype),
                boxedStrVal: boxedStr.toString(),
                boxedStrLen: boxedStr.length,
                boxedStrIdx: boxedStr[1],
                numValOfObj: errName(() => Number.prototype.valueOf.call({})),
                boxedNumExp: boxedNum.toExponential(1),
                boolValOfObj: errName(() => Boolean.prototype.valueOf.call({})),
                boxedBoolVal: boxedBool.valueOf(),
                boxedBoolStr: boxedBool.toString(),
                endsWithRegExp: errName(() => "/./".endsWith(/./)),
                endsWithNonRegExp: "/./".endsWith(r),
                loneCodePoint: "\uD800".codePointAt(0),
            });
            """);

        Assert.Equal(
            "{\"strToStrObj\":\"TypeError\",\"strValOfObj\":\"TypeError\",\"strToStrPrim\":\"hi\",\"strToStrProto\":\"\",\"boxedStrVal\":\"abc\",\"boxedStrLen\":3,\"boxedStrIdx\":\"b\",\"numValOfObj\":\"TypeError\",\"boxedNumExp\":\"4.2e+1\",\"boolValOfObj\":\"TypeError\",\"boxedBoolVal\":false,\"boxedBoolStr\":\"false\",\"endsWithRegExp\":\"TypeError\",\"endsWithNonRegExp\":true,\"loneCodePoint\":55296}",
            res.ToJsString());
    }

    [Fact]
    public void DomException_ObjectBoxing_StringIterator_AndArrayDescriptors_Work()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var res = page.Evaluate("""
            const de = new DOMException("m", "DataCloneError");
            const a = new Array(2);
            Object.defineProperty(a, 0, { value: "x", writable: true, enumerable: true, configurable: true });
            const d0 = Object.getOwnPropertyDescriptor(a, "0");
            const dLen = Object.getOwnPropertyDescriptor(a, "length");

            JSON.stringify({
                domExFn: typeof DOMException,
                domExProto: typeof DOMException.prototype,
                domExCode: de.code,
                domExInst: de instanceof DOMException && de instanceof Error,
                objStrLen: Object("abc").length,
                objStrIdx: Object("abc")[1],
                objStrInst: Object("abc") instanceof String,
                objNum: Object(42).valueOf(),
                objBool: Object(false).valueOf(),
                objKeysStr: Object.keys("hi").join(","),
                arrFromStr: Array.from("ab").join(","),
                spreadSurrogate: [..."a\uD83D\uDE00b"].length,
                arrDefVal: a[0],
                arrDesc0: d0 && d0.value,
                arrDescLen: dLen && dLen.value,
            });
            """);

        Assert.Equal(
            "{\"domExFn\":\"function\",\"domExProto\":\"object\",\"domExCode\":25,\"domExInst\":true,\"objStrLen\":3,\"objStrIdx\":\"b\",\"objStrInst\":true,\"objNum\":42,\"objBool\":false,\"objKeysStr\":\"0,1\",\"arrFromStr\":\"a,b\",\"spreadSurrogate\":3,\"arrDefVal\":\"x\",\"arrDesc0\":\"x\",\"arrDescLen\":2}",
            res.ToJsString());
    }

    [Fact]
    public async Task NodeIsEqualNodeAndIsSameNode_AndCryptoGetRandomValuesArrayBufferView_Work()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.SetContentAsync("<!DOCTYPE html><html><body><div id='a' class='x'>hi</div><div id='b' class='x'>diff</div></body></html>");

        var res = page.Evaluate("""
            const a = document.getElementById('a');
            const aClone = a.cloneNode(true);
            const b = document.getElementById('b');

            const u8 = new Uint8Array(16);
            crypto.getRandomValues(u8);

            const ab = new ArrayBuffer(16);
            const viewBytes = new Uint8Array(ab);
            const fakeView = { buffer: ab, byteOffset: 4, byteLength: 8 };
            const ret = crypto.getRandomValues(fakeView);
            const headZero = viewBytes[0] === 0 && viewBytes[1] === 0 && viewBytes[2] === 0 && viewBytes[3] === 0;
            const tailZero = viewBytes[12] === 0 && viewBytes[13] === 0 && viewBytes[14] === 0 && viewBytes[15] === 0;

            const polyU8 = { buffer: {}, length: 8, BYTES_PER_ELEMENT: 1 };
            const polyU8Ret = crypto.getRandomValues(polyU8);
            let polyU8Ok = polyU8Ret === polyU8;
            for (let i = 0; i < 8; i++) {
                if (typeof polyU8[i] !== 'number' || !Number.isFinite(polyU8[i]) || polyU8[i] < 0 || polyU8[i] > 255) polyU8Ok = false;
            }

            const polyU32 = { buffer: {}, length: 4, BYTES_PER_ELEMENT: 4 };
            const polyU32Ret = crypto.getRandomValues(polyU32);
            let polyU32Ok = polyU32Ret === polyU32;
            for (let i = 0; i < 4; i++) {
                if (typeof polyU32[i] !== 'number' || !Number.isFinite(polyU32[i]) || polyU32[i] < 0 || polyU32[i] > 4294967295) polyU32Ok = false;
            }

            let nonViewErr = '';
            try { crypto.getRandomValues({}); } catch (e) { nonViewErr = e.name; }

            JSON.stringify({
                eqClone: a.isEqualNode(aClone),
                sameClone: a.isSameNode(aClone),
                sameSelf: a.isSameNode(a),
                eqDiff: a.isEqualNode(b),
                eqNull: a.isEqualNode(null),
                u8Len: u8.length,
                retSame: ret === fakeView,
                headZero,
                tailZero,
                polyU8Ok,
                polyU32Ok,
                nonViewErr,
            });
            """);

        Assert.Equal(
            "{\"eqClone\":true,\"sameClone\":false,\"sameSelf\":true,\"eqDiff\":false,\"eqNull\":false,\"u8Len\":16,\"retSame\":true,\"headZero\":true,\"tailZero\":true,\"polyU8Ok\":true,\"polyU32Ok\":true,\"nonViewErr\":\"TypeError\"}",
            res.ToJsString());
    }

    [Fact]
    public void AsyncAwait_SuspendsOnPendingPromise_HandlesTryCatchFinallyAndNestedAsync()
    {
        var rt = new JsRuntime { UseBytecodeVm = true };
        rt.Evaluate("""
            globalThis.__events = [];
            let resolveOuter;
            const pending = new Promise(r => { resolveOuter = r; });

            async function waitManual() {
                globalThis.__events.push('before');
                const v = await pending;
                globalThis.__events.push('after:' + v);
                return v;
            }

            async function inner() {
                await new Promise(r => setTimeout(r, 5));
                return 'inner-ok';
            }

            async function outer() {
                const a = await inner();
                const thenableVal = await { then(ok) { setTimeout(() => ok(99), 5); } };
                let caught = '';
                let ranFinally = false;
                try {
                    await new Promise((_, rej) => setTimeout(() => rej('boom'), 5));
                } catch (e) {
                    caught = String(e);
                } finally {
                    ranFinally = true;
                }
                const manualVal = await waitManual();
                globalThis.__result = JSON.stringify({ a, thenableVal, caught, ranFinally, manualVal });
            }

            outer();
            globalThis.__syncDone = globalThis.__events.includes('after:hello');
            setTimeout(() => resolveOuter('hello'), 10);
            """);

        Assert.Equal("false", rt.Evaluate("String(globalThis.__syncDone)").ToJsString());
        rt.DrainMicrotasksAndTimers();
        Assert.Equal(
            "{\"a\":\"inner-ok\",\"thenableVal\":99,\"caught\":\"boom\",\"ranFinally\":true,\"manualVal\":\"hello\"}",
            rt.Evaluate("globalThis.__result").ToJsString());
        Assert.Equal("before,after:hello", rt.Evaluate("globalThis.__events.join(',')").ToJsString());
    }

    [Fact]
    public void DomElementInterfaces_AreRegisteredOnWindow()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        var res = page.Evaluate("""
            JSON.stringify({
                scriptInst: document.createElement('script') instanceof HTMLScriptElement,
                linkInst: document.createElement('link') instanceof HTMLLinkElement,
                svgType: typeof SVGElement,
                shadowType: typeof ShadowRoot,
            });
            """);

        Assert.Equal("{\"scriptInst\":true,\"linkInst\":true,\"svgType\":\"function\",\"shadowType\":\"function\"}", res.ToJsString());
    }
}
