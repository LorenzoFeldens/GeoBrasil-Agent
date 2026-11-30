using System.Net;
using System.Runtime.CompilerServices;
using GeoBrasil.Core;
using GeoBrasil.Core.Charts;
using GeoBrasil.Core.Clients;
using GeoBrasil.Core.Tools;
using GeoBrasil.Web;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeoBrasil.Tests;

public class ChartSpecTests
{
    private static ChartSpec Spec(string type, string[] labels, params double[][] series) =>
        new(type, "Título", labels, series.Select((d, i) => new ChartSeries($"S{i}", d)).ToArray());

    [Theory]
    [InlineData("bar")]
    [InlineData("horizontal_bar")]
    [InlineData("line")]
    [InlineData("area")]
    [InlineData("pie")]
    [InlineData("doughnut")]
    [InlineData("radar")]
    public void Valid_single_series_specs_pass(string type) =>
        Assert.Empty(Spec(type, ["A", "B", "C"], [1, 2, 3]).Validate());

    [Fact]
    public void Rejects_unknown_type_and_mismatched_lengths()
    {
        Assert.Contains(Spec("scatter3d", ["A"], [1]).Validate(), e => e.Contains("Unknown chart type"));
        Assert.Contains(Spec("bar", ["A", "B"], [1]).Validate(), e => e.Contains("has 1 values but there are 2 labels"));
        Assert.Contains(Spec("line", ["A"], [double.NaN]).Validate(), e => e.Contains("finite"));
    }

    [Fact]
    public void Enforces_rules_of_each_form()
    {
        Assert.Contains(Spec("pie", ["A", "B"], [1, 2], [3, 4]).Validate(), e => e.Contains("exactly one series"));
        Assert.Contains(Spec("pie", Enumerable.Range(1, 9).Select(i => $"L{i}").ToArray(), Enumerable.Repeat(1.0, 9).ToArray()).Validate(),
            e => e.Contains("at most 8 slices"));
        Assert.Contains(Spec("doughnut", ["A", "B"], [1, -2]).Validate(), e => e.Contains("negative"));
        Assert.Contains(Spec("radar", ["A", "B"], [1, 2]).Validate(), e => e.Contains("at least 3 labels"));
        Assert.Contains(Spec("stacked_bar", ["A"], [1]).Validate(), e => e.Contains("at least 2 series"));
    }
}

/// <summary>
/// The web pipeline: a scripted model calls lookup_cep, then render_chart, then answers. The streamer must emit
/// tool → chart → text events and record the same segments in the transcript (used to redraw after a reload).
/// </summary>
public class ChatStreamerTests
{
    [Fact]
    public async Task Streams_tool_chart_and_text_events_and_records_the_transcript()
    {
        var http = FakeHttp.Client(new()
        {
            ["https://viacep.com.br/"] = (HttpStatusCode.OK, """{"localidade":"Porto Alegre","uf":"RS","ibge":"4314902"}"""),
        }, out _);
        var tools = new TerritoryTools(new CepClient(http), new IbgeClient(http));
        var model = new ModelSetup(new ScriptedModel(), "Test", "scripted", new ChatOptions());
        var agent = ModelFactory.BuildAgent(model, tools, includeCharts: true);

        var conversation = new Conversation("c1", await agent.CreateSessionAsync());
        var events = new List<(string Name, object Data)>();
        var streamer = new ChatStreamer(agent, NullLogger<ChatStreamer>.Instance);

        await streamer.StreamAsync(conversation, "gráfico de população", (name, data) => { events.Add((name, data)); return Task.CompletedTask; }, default);

        Assert.Equal(["tool", "chart", "text", "text"], events.Select(e => e.Name)); // text arrives as deltas
        var chart = Assert.IsType<ChartSpec>(events[1].Data);
        Assert.Equal("horizontal_bar", chart.Type);
        Assert.Equal([1332845d, 463501d], chart.Series[0].Data);

        Assert.Equal(["user", "assistant"], conversation.Messages.Select(m => m.Role));
        Assert.Equal(["tool", "chart", "text"], conversation.Messages[1].Segments.Select(s => s.Kind));
        Assert.Equal("Porto Alegre lidera.", conversation.Messages[1].Segments[2].Text);
    }

    [Fact]
    public async Task Invalid_chart_specs_are_not_sent_to_the_page()
    {
        var tools = new TerritoryTools(new CepClient(new HttpClient()), new IbgeClient(new HttpClient()));
        var model = new ModelSetup(new ScriptedModel(skipLookup: true, badChart: true), "Test", "scripted", new ChatOptions());
        var agent = ModelFactory.BuildAgent(model, tools, includeCharts: true);
        var conversation = new Conversation("c2", await agent.CreateSessionAsync());
        var events = new List<string>();

        await new ChatStreamer(agent, NullLogger<ChatStreamer>.Instance)
            .StreamAsync(conversation, "x", (name, _) => { events.Add(name); return Task.CompletedTask; }, default);

        Assert.DoesNotContain("chart", events);
        Assert.All(events, e => Assert.Equal("text", e));
    }

    /// <summary>Round 1: lookup_cep. Round 2: render_chart. Round 3: final text.</summary>
    private sealed class ScriptedModel(bool skipLookup = false, bool badChart = false) : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            var toolResults = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count();
            var round = toolResults + (skipLookup ? 1 : 0);

            if (round == 0)
            {
                yield return Call("call_1", "lookup_cep", new() { ["cep"] = "90010-000" });
            }
            else if (round == 1)
            {
                yield return Call("call_2", "render_chart", new()
                {
                    ["type"] = "horizontal_bar",
                    ["title"] = "População (Censo 2022)",
                    ["labels"] = new[] { "Porto Alegre", "Caxias do Sul" },
                    ["series"] = new[] { new { label = "População", data = badChart ? new[] { 1.0 } : new[] { 1332845.0, 463501.0 } } },
                    ["unit"] = "pessoas",
                });
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Porto Alegre ");
                yield return new ChatResponseUpdate(ChatRole.Assistant, "lidera.");
            }
        }

        private static ChatResponseUpdate Call(string id, string name, Dictionary<string, object?> args) =>
            new(ChatRole.Assistant, [new FunctionCallContent(id, name, args)]);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            await GetStreamingResponseAsync(messages, options, ct).ToChatResponseAsync(ct);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
