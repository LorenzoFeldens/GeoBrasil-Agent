using System.ClientModel;
using Anthropic;
using GeoBrasil.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using AnthropicBeta = Anthropic.Models.Beta.Messages;

namespace GeoBrasil.Core;

/// <summary>The chat model behind the agent, as a provider-neutral IChatClient plus the options it needs.</summary>
public sealed record ModelSetup(IChatClient ChatClient, string Provider, string Model, ChatOptions ChatOptions);

public static class ModelFactory
{
    public const string DefaultClaudeModel = "claude-opus-5-5";
    public const string DefaultOpenAIModel = "gpt-4.1-mini";

    /// <summary>
    /// Picks the provider from LLM_PROVIDER ("anthropic" | "openai"). Without it: Claude when ANTHROPIC_API_KEY is set,
    /// OpenAI when only OPENAI_API_KEY is set, and Claude otherwise (the Anthropic SDK also reads `ant auth login` profiles).
    /// </summary>
    public static ModelSetup Create()
    {
        var provider = Env("LLM_PROVIDER")?.ToLowerInvariant()
            ?? (Env("ANTHROPIC_API_KEY") is null && Env("OPENAI_API_KEY") is not null ? "openai" : "anthropic");

        return provider switch
        {
            "anthropic" or "claude" => CreateClaude(),
            "openai" => CreateOpenAI(),
            _ => throw new InvalidOperationException($"Unknown LLM_PROVIDER '{provider}'. Use 'anthropic' or 'openai'."),
        };
    }

    /// <param name="client">Defaults to a client that reads ANTHROPIC_API_KEY, or a profile from `ant auth login`.</param>
    public static ModelSetup CreateClaude(string? model = null, AnthropicClient? client = null)
    {
        model ??= Env("ANTHROPIC_MODEL") ?? DefaultClaudeModel;
        client ??= new AnthropicClient();

        // The beta service's IChatClient lets us send beta-only request fields. Server-side fallback: if the model
        // declines a request for policy reasons, the API retries it on a suitable model instead of returning a refusal.
        IChatClient chatClient = client.Beta.AsIChatClient(model, defaultMaxOutputTokens: 16000);
        var options = new ChatOptions
        {
            RawRepresentationFactory = _ => new AnthropicBeta.MessageCreateParams
            {
                Model = model,
                MaxTokens = 16000,
                Messages = [],
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new AnthropicBeta.Default(),
            },
        };
        return new ModelSetup(chatClient, "Anthropic", model, options);
    }

    private static ModelSetup CreateOpenAI()
    {
        var apiKey = Env("OPENAI_API_KEY")
            ?? throw new InvalidOperationException("LLM_PROVIDER is 'openai' but OPENAI_API_KEY is not set.");
        var model = Env("OPENAI_MODEL") ?? DefaultOpenAIModel;

        var options = new OpenAIClientOptions();
        if (Env("OPENAI_BASE_URL") is { } baseUrl)
            options.Endpoint = new Uri(baseUrl);

        var chatClient = new OpenAIClient(new ApiKeyCredential(apiKey), options).GetChatClient(model).AsIChatClient();
        return new ModelSetup(chatClient, "OpenAI", model, new ChatOptions());
    }

    /// <summary>Builds the agent: the model's IChatClient plus the territory tools and instructions.</summary>
    /// <param name="includeCharts">Give the agent the render_chart tool (for UIs that can draw charts).</param>
    public static AIAgent BuildAgent(ModelSetup model, TerritoryTools tools, bool includeCharts = false)
    {
        var chatOptions = model.ChatOptions.Clone();
        chatOptions.Instructions = includeCharts ? AgentInstructions.Text + AgentInstructions.Charts : AgentInstructions.Text;
        chatOptions.Tools = tools.AsAITools(includeCharts);

        return model.ChatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "GeoBrasil",
            Description = "Answers questions about the territory around a Brazilian CEP using public APIs.",
            ChatOptions = chatOptions,
        });
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : null;
}
