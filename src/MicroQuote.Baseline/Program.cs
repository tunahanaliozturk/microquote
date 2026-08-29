using MicroQuote.Baseline;

WebApplication app = MicroQuoteBaselineHost.Build(args);
await app.RunAsync();
