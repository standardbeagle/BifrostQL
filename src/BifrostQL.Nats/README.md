# BifrostQL.Nats

Puts BifrostQL's change events on NATS, through JetStream.

```csharp
builder.Services.AddBifrostNats();
builder.Services.AddBifrostQL(options => options.BindStandardConfig(builder.Configuration));
```

Set the server in `Cdc:NatsUrl`, for example `nats://127.0.0.1:4222`. A JetStream stream has to
capture the subjects (`bifrostql.<schema>.<table>.<op>`); an event counts as delivered once the
stream has stored it.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/cdc-events/>
