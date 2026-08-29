using MicroQuote.Api;

WebApplication app = MicroQuoteApiHost.Build(args);
await app.RunAsync();
