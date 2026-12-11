using BifrostQL.Core.Modules.Chat;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.E2E.Host;

/// <summary>
/// bifrostui as the desktop E2E suite runs it: the product's own command line and host, with
/// <see cref="ScriptedChatModel"/> registered as the chat model. Registering a model is what
/// enables the chat here (no api key); <c>--expose</c> still never serves it.
/// </summary>
internal static class E2EHostProgram
{
    public static Task<int> Main(string[] args) =>
        BifrostUiApp.RunAsync(args, services => services.AddSingleton<IChatCompletionService, ScriptedChatModel>());
}
