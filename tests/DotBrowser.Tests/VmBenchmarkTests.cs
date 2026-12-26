using System.Diagnostics;
using DotBrowser.Core.JavaScript;
using Xunit;
using Xunit.Abstractions;

namespace DotBrowser.Tests;

public class VmBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public VmBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private (string Result, double Ms) RunBench(string name, string script, bool useVm)
    {
        // Warmup once
        var warmRt = new JsRuntime(maxSteps: 50_000_000) { UseBytecodeVm = useVm };
        var warmRes = warmRt.Evaluate(script).ToJsString();

        var sw = Stopwatch.StartNew();
        var rt = new JsRuntime(maxSteps: 50_000_000) { UseBytecodeVm = useVm };
        var res = rt.Evaluate(script).ToJsString();
        sw.Stop();

        Assert.Equal(warmRes, res);
        return (res, sw.Elapsed.TotalMilliseconds);
    }

    private void AssertFasterAndReport(string name, string script)
    {
        var (astRes, astMs) = RunBench(name, script, useVm: false);
        var (vmRes, vmMs) = RunBench(name, script, useVm: true);
        var speedup = vmMs > 0 ? astMs / vmMs : double.PositiveInfinity;

        _output.WriteLine($"[BENCH] {name,-42} AST: {astMs,8:F2} ms | VM: {vmMs,8:F2} ms | Speedup: {speedup,6:F2}x | Result: {vmRes}");

        Assert.Equal(astRes, vmRes);
        Assert.True(vmMs < astMs, $"{name}: expected VM ({vmMs:F2} ms) < AST ({astMs:F2} ms)");
    }

    [Fact]
    public void Benchmark_TightNumericLoop_100k()
    {
        AssertFasterAndReport("Tight numeric loop (100k)", """
            let sum = 0;
            for (let i = 0; i < 100000; i++) {
              sum = sum + (i * 3 - 1);
            }
            sum
            """);
    }

    [Fact]
    public void Benchmark_RecursiveFib24()
    {
        AssertFasterAndReport("Recursive fib(24)", """
            function fib(n) {
              if (n <= 1) return n;
              return fib(n - 1) + fib(n - 2);
            }
            fib(24)
            """);
    }

    [Fact]
    public void Benchmark_MonomorphicAndPolymorphicProperties_100k()
    {
        AssertFasterAndReport("Mono+Poly property R/W (100k ops)", """
            const a = { x: 1, y: 2 };
            const b = { x: 3, z: 4, y: 5 };
            let s = 0;
            for (let i = 0; i < 25000; i++) {
              a.x = a.x + 1;
              b.x = b.x + 1;
              s += a.x + b.x;
            }
            s
            """);
    }

    [Fact]
    public void Benchmark_ObjectCreationAndMethodCalls_20k()
    {
        AssertFasterAndReport("Object create + method calls (20k)", """
            class Point {
              constructor(x, y) { this.x = x; this.y = y; }
              mag2() { return this.x * this.x + this.y * this.y; }
            }
            let total = 0;
            for (let i = 0; i < 20000; i++) {
              const p = new Point(i % 17, i % 13);
              total += p.mag2();
            }
            total
            """);
    }

    [Fact]
    public void Benchmark_ArrayIndexSum_50k()
    {
        AssertFasterAndReport("Array index sum (50k elements)", """
            const arr = [];
            for (let i = 0; i < 50000; i++) {
              arr.push(i);
            }
            let sum = 0;
            for (let i = 0; i < 50000; i++) {
              sum += arr[i];
            }
            sum
            """);
    }
}
