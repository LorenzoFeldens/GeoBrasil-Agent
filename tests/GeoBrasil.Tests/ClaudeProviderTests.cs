using System.Net;
using System.Text;
using System.Text.Json;
using Anthropic;
using GeoBrasil.Core;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;

namespace GeoBrasil.Tests;

/// <summary>
/// Drives the real Claude path (Anthropic SDK → IChatClient → Agent Framework) against a fake Messages API,
/// checking the request shape we send and that a tool_use round trip works end to end.
/// </summary>
public class ClaudeProviderTests
{
    [Fact]
    public async Task Claude_agent_sends_tools_and_fallbacks_and_runs_the_tool_loop()
    {
        var api = new FakeMessagesApi();
        var anthropic = new AnthropicClient
        {
            ApiKey = "test-key",
            BaseUrl = "https://api.anthropic.test",
            HttpClient = new HttpClient(api),
            MaxRetries = 0,
        };

        var publicApis = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, """{"localidade":"São Paulo","uf":"SP","ibge":"3550308","bairro":"Bela Vista"}"""),
        }, out _);
        var calls = new List<string>();
        var tools = new TerritoryTools(new CepClient(publicApis), new IbgeClient(publicApis), (t, i) => calls.Add($"{t}:{i}"));

        var model = ModelFactory.CreateClaude("claude-opus-5-5", anthropic);
        var agent = ModelFactory.BuildAgent(model, tools);

        var response = await agent.RunAsync("Onde fica o CEP 01310-100?", await agent.CreateSessionAsync());

        Assert.Equal("São Paulo, SP.", response.Text);
        Assert.Equal(["LookupCep:01310-100"], calls);
        Assert.Equal(2, api.Requests.Count);

        var first = api.Requests[0];
        Assert.Equal("claude-opus-5-5", first.GetProperty("model").GetString());
        Assert.Equal("default", first.GetProperty("fallbacks").GetString());
        Assert.Contains("GeoBrasil Agent", first.GetProperty("system").ToString());
        Assert.Contains(first.GetProperty("tools").EnumerateArray(), t => t.GetProperty("name").GetString() == "lookup_cep");
        Assert.Contains("server-side-fallback-2026-07-01", api.BetaHeaders[0]);

        // Second request carries the tool result back to Claude.
        Assert.Contains("tool_result", api.Requests[1].GetProperty("messages").ToString());
        Assert.Contains("3550308", api.Requests[1].GetProperty("messages").ToString());
    }

    private sealed class FakeMessagesApi : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];
        public List<string> BetaHeaders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/v1/messages", request.RequestUri!.AbsolutePath);
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone());
            BetaHeaders.Add(request.Headers.TryGetValues("anthropic-beta", out var v) ? string.Join(",", v) : "");

            var body = Requests.Count == 1
                ? """
                  {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5",
                   "content":[{"type":"tool_use","id":"toolu_1","name":"lookup_cep","input":{"cep":"01310-100"}}],
                   "stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
                  """
                : """
                  {"id":"msg_2","type":"message","role":"assistant","model":"claude-opus-5-5",
                   "content":[{"type":"text","text":"São Paulo, SP."}],
                   "stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":20,"output_tokens":5}}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
