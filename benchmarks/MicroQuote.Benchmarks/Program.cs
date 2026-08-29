using BenchmarkDotNet.Running;
using MicroQuote.Benchmarks;

// Reproduces every allocation number in the README:
//   dotnet run -c Release --project benchmarks/MicroQuote.Benchmarks
BenchmarkSwitcher.FromAssembly(typeof(QuotePathBenchmarks).Assembly).Run(args);
