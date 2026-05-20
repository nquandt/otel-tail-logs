using BenchmarkDotNet.Running;

namespace OtelTailLogs.MicroBenchmarks;

internal static class Program
{
    internal static void Main(string[] args)
        => BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
