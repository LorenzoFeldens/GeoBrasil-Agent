using System.Text.Json;
using GeoBrasil.Core.Charts;
using GeoBrasil.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace GeoBrasil.Web;

/// <summary>
/// Runs one user turn through the agent and turns the stream of agent updates into server-sent events:
/// <c>text</c> (a delta of the answer), <c>tool</c> (a tool the agent called), <c>chart</c> (a validated chart spec),
/// <c>error</c> and <c>done</c>. Everything sent is also recorded in the conversation transcript.
/// </summary>
public sealed class ChatStreamer(AIAgent agent, ILogger<ChatStreamer> logger)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task StreamAsync(Conversation conversation, string userText, Func<string, object, Task> send, CancellationToken ct)
    {
        conversation.Messages.Add(new TranscriptMessage("user", [new Segment { Kind = "text", Text = userText }], DateTimeOffset.UtcNow));
        var assistant = new TranscriptMessage("assistant", [], DateTimeOffset.UtcNow);
        conversation.Messages.Add(assistant);

        var toolNames = new Dictionary<string, string>();
        try
        {
            await foreach (var update in agent.RunStreamingAsync(userText, conversation.Session, cancellationToken: ct))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent { Text.Length: > 0 } text:
                            AppendText(assistant, text.Text);
                            await send("text", new { delta = text.Text });
                            break;

                        case FunctionCallContent call:
                            toolNames[call.CallId] = call.Name;
                            if (call.Name is TerritoryTools.RenderChartName or TerritoryTools.ShowMapName) break; // the visual is the result
                            var args = Summarize(call.Arguments);
                            assistant.Segments.Add(new Segment { Kind = "tool", Tool = call.Name, Args = args });
                            await send("tool", new { tool = call.Name, args });
                            logger.LogInformation("Tool {Tool}({Args})", call.Name, args);
                            break;

                        case FunctionResultContent result
                            when toolNames.GetValueOrDefault(result.CallId) == TerritoryTools.RenderChartName:
                            if (Read<ChartResult>(result) is { Displayed: true, Chart: { } chart })
                            {
                                assistant.Segments.Add(new Segment { Kind = "chart", Chart = chart });
                                await send("chart", chart);
                            }
                            break;

                        case FunctionResultContent result
                            when toolNames.GetValueOrDefault(result.CallId) == TerritoryTools.ShowMapName:
                            if (Read<MapResult>(result) is { Displayed: true, Map: { } map })
                            {
                                assistant.Segments.Add(new Segment { Kind = "map", Map = map });
                                await send("map", map);
                            }
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The browser went away (closed tab or pressed stop); keep what was produced so far.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Agent run failed");
            var message = ex.GetType().Name.Contains("Unauthorized")
                ? "O modelo recusou a chave de API. Confira ANTHROPIC_API_KEY (ou OPENAI_API_KEY com LLM_PROVIDER=openai) e reinicie o servidor."
                : $"{ex.GetType().Name}: {ex.Message}";
            assistant.Segments.Add(new Segment { Kind = "error", Text = message });
            await send("error", new { message });
        }
    }

    private static void AppendText(TranscriptMessage message, string delta)
    {
        if (message.Segments.LastOrDefault() is { Kind: "text" } last)
            last.Text += delta;
        else
            message.Segments.Add(new Segment { Kind = "text", Text = delta });
    }

    private static string Summarize(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return "";
        var json = JsonSerializer.Serialize(arguments, Json);
        return json.Length > 240 ? json[..240] + "…" : json;
    }

    /// <summary>Visual tools return a result record; depending on the pipeline it arrives as the object or as JSON.</summary>
    private static T? Read<T>(FunctionResultContent result) where T : class
    {
        try
        {
            return result.Result switch
            {
                T typed => typed,
                JsonElement json => json.Deserialize<T>(Json),
                string text => JsonSerializer.Deserialize<T>(text, Json),
                null => null,
                var other => JsonSerializer.SerializeToElement(other, Json).Deserialize<T>(Json),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
