using System.Net;
using System.Runtime.CompilerServices;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace GeoBrasil.Tests;

/// <summary>
/// Runs the real Agent Framework loop with a scripted model instead of an LLM, proving that the tools are exposed with
/// usable schemas and that the agent executes the model's tool calls and feeds the results back.
/// </summary>
public class AgentWiringTests
{
    [Fact]
    public void Exposes_all_tools_with_snake_case_names_and_descriptions()
    {
        var tools = new TerritoryTools(new CepClient(new HttpClient()), new IbgeClient(new HttpClient())).AsAITools();

        Assert.Equal(
            ["lookup_cep", "get_municipality_profile", "get_socioeconomic_indicators", "list_immediate_region_municipalities",
             "search_municipality", "rank_municipalities", "get_indicator_history"],
            tools.Select(t => t.Name));
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));

        var indicators = (AIFunction)tools.Single(t => t.Name == "get_socioeconomic_indicators");
        Assert.Contains("\"array\"", indicators.JsonSchema.ToString());

        // The ranking tool lists the indicator keys the model may use.
        Assert.Contains("population_census", tools.Single(t => t.Name == "rank_municipalities").Description);
    }

    [Fact]
    public void Chart_tool_is_only_exposed_when_the_ui_can_draw_charts()
    {
        var territory = new TerritoryTools(new CepClient(new HttpClient()), new IbgeClient(new HttpClient()));

        Assert.DoesNotContain(territory.AsAITools(), t => t.Name == "render_chart");
        var chart = (AIFunction)territory.AsAITools(includeCharts: true).Single(t => t.Name == "render_chart");
        Assert.Contains("horizontal_bar", chart.Description);
        Assert.Contains("\"series\"", chart.JsonSchema.ToString());
    }

    [Fact]
    public async Task Agent_executes_tool_calls_requested_by_the_model()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, """{"localidade":"São Paulo","uf":"SP","ibge":"3550308","bairro":"Bela Vista"}"""),
        }, out var handler);
        var calls = new List<string>();
        var tools = new TerritoryTools(new CepClient(http), new IbgeClient(http), (tool, input) => calls.Add($"{tool}:{input}"));

        var model = new ScriptedChatClient();
        AIAgent agent = model.AsAIAgent(instructions: "test", tools: tools.AsAITools());

        var response = await agent.RunAsync("Onde fica o CEP 01310-100?", await agent.CreateSessionAsync());

        Assert.Equal(["LookupCep:01310-100"], calls);
        Assert.Contains(handler.Requests, u => u.StartsWith("https://viacep.com.br/ws/01310100/"));
        Assert.Contains("3550308", model.ToolResultSeen); // the tool output went back to the model
        Assert.Equal("Fica em São Paulo (SP), bairro Bela Vista.", response.Text);
    }

    /// <summary>First turn: asks for lookup_cep. Second turn (after seeing the tool result): answers.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        public string? ToolResultSeen { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var toolResult = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            if (toolResult is null)
            {
                Assert.Contains(options!.Tools!, t => t.Name == "lookup_cep");
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call_1", "lookup_cep", new Dictionary<string, object?> { ["cep"] = "01310-100" })])));
            }

            ToolResultSeen = System.Text.Json.JsonSerializer.Serialize(toolResult.Result);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fica em São Paulo (SP), bairro Bela Vista.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
