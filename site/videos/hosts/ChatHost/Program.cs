using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(options =>
    options.BindStandardConfig(builder.Configuration));

var app = builder.Build();
app.UseBifrostQL();
app.UseBifrostChat(chat =>
    chat.SystemPrompt = "You answer questions about the shop in a sentence or two.");
app.MapStageTools();
try
{
    await app.RunAsync();
    return 0;
}
catch (Exception e)
{
    // A refused start, such as a tool file that names a missing column, is an answer, not a crash.
    Console.Error.WriteLine(e.Message);
    return 1;
}
