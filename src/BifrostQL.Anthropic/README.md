# BifrostQL.Anthropic

Claude as the model behind BifrostQL's chat endpoints (`UseBifrostChat`).

```csharp
builder.Services.AddBifrostAnthropic();
builder.Services.AddBifrostQL(options => options.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseBifrostQL();
app.UseBifrostChat();
```

Set the API key in `BifrostQL:Chat:ApiKey` or the `ANTHROPIC_API_KEY` environment variable.
`BifrostQL:Chat` also takes `Model`, `MaxTokens` and `BaseUrl`.

An app that brings its own model registers an `IChatCompletionService` and does not need this
package.

Guide: <https://standardbeagle.github.io/BifrostQL/guides/llm-chat/>
