using BifrostQL.Core.Modules.Chat;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

// The namespace of AddBifrostQL and UseBifrostChat, which an app that calls this imports already.
namespace BifrostQL.Server;

/// <summary>Registers Claude as the model behind the chat endpoints.</summary>
public static class BifrostAnthropicExtensions
{
    /// <summary>
    /// Makes Claude answer the chat endpoints (<c>UseBifrostChat</c>), with the settings of the
    /// <c>BifrostQL:Chat</c> section and <c>ANTHROPIC_API_KEY</c> as the fallback for the key.
    /// Works before or after <c>AddBifrostQL</c>.
    /// <para>TryAdd, so an <see cref="IChatCompletionService"/> the app registered itself wins. A
    /// lazy singleton: the check for a missing key runs when <c>UseBifrostChat</c> resolves it at
    /// startup, and an app that never serves the chat needs no key.</para>
    /// </summary>
    public static IServiceCollection AddBifrostAnthropic(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IChatCompletionService>(sp => new AnthropicChatCompletionService(
            ChatCompletionOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()),
            sp.GetService<ILogger<AnthropicChatCompletionService>>()));
        return services;
    }
}
