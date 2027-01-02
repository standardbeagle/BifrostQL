using BifrostQL.Core.Model;
using BifrostQL.Core.Workflows;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer,
    cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IReadOnlyDictionary<string, WorkflowDefinition>>(_ =>
    WorkflowConfigCollector.FromJson(File.ReadAllText(builder.Configuration["Workflows:File"]!)));

var app = builder.Build();
app.UseBifrostQL();
app.UseAuthorization();

// The app's own route: nothing else starts a manual workflow.
app.MapPost("/orders/{id:int}/pay", async (int id, Payment payment, HttpContext http, IWorkflowRunner workflows) =>
{
    var inputs = new Dictionary<string, object?> { ["orderId"] = id, ["amount"] = payment.Amount };
    var user = await http.GetBifrostUserContextAsync();
    var result = await workflows.RunAsync("pay-order", inputs, user, http.RequestAborted);
    return result.Succeeded ? Results.Ok(new { paid = id }) : Results.Conflict(result.Error);
}).RequireAuthorization();

await app.RunAsync();

record Payment(decimal Amount);
