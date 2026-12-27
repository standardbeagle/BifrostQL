# BifrostQL.Grpc

A gRPC front door for a BifrostQL server. Services, messages and field numbers come from the
database schema at start, so there is no `.proto` file to write.

```csharp
builder.Services.AddBifrostQL(options => options.BindStandardConfig(builder.Configuration));
builder.Services.AddBifrostGrpc(options => options.Port = 5005);

var app = builder.Build();
app.UseBifrostQL();
await app.MapBifrostGrpcAsync();
```

Both calls are in the namespace `BifrostQL.Server.Grpc`. The listener binds to loopback until
`BindAddress` says otherwise.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/grpc/>
