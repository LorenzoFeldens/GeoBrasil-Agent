using System.Collections.Concurrent;
using GeoBrasil.Core.Charts;
using Microsoft.Agents.AI;

namespace GeoBrasil.Web;

/// <summary>A piece of an assistant message, in the order it was produced: text, a tool call, or a chart.</summary>
public sealed class Segment
{
    public required string Kind { get; init; }     // "text" | "tool" | "chart" | "map" | "error"
    public string? Text { get; set; }
    public string? Tool { get; init; }
    public string? Args { get; init; }
    public ChartSpec? Chart { get; init; }
    public MapSpec? Map { get; init; }
}

public sealed record TranscriptMessage(string Role, List<Segment> Segments, DateTimeOffset At);

/// <summary>
/// One chat: the agent's session (the model-side conversation state) plus a transcript the page can redraw
/// after a reload, including tool calls and charts.
/// </summary>
public sealed class Conversation(string id, AgentSession session)
{
    public string Id { get; } = id;
    public AgentSession Session { get; } = session;
    public List<TranscriptMessage> Messages { get; } = [];
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// In-memory conversations keyed by an id the browser keeps in sessionStorage, so the history survives reloads
/// for as long as the tab (and this server process) lives. Idle conversations expire.
/// </summary>
public sealed class ConversationStore : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromHours(2);
    private readonly ConcurrentDictionary<string, Conversation> _conversations = new();
    private readonly Timer _cleanup;

    public ConversationStore() =>
        _cleanup = new Timer(_ => RemoveIdle(), null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));

    public Conversation? Find(string id)
    {
        if (_conversations.TryGetValue(id, out var conversation))
            conversation.LastUsed = DateTimeOffset.UtcNow;
        return conversation;
    }

    public async Task<Conversation> GetOrCreateAsync(string id, AIAgent agent, CancellationToken ct)
    {
        if (Find(id) is { } existing) return existing;
        var created = new Conversation(id, await agent.CreateSessionAsync(ct));
        return _conversations.GetOrAdd(id, created);
    }

    public bool Remove(string id) => _conversations.TryRemove(id, out _);

    private void RemoveIdle()
    {
        var cutoff = DateTimeOffset.UtcNow - IdleTimeout;
        foreach (var (id, conversation) in _conversations)
            if (conversation.LastUsed < cutoff && conversation.Gate.CurrentCount == 1)
                _conversations.TryRemove(id, out _);
    }

    public void Dispose() => _cleanup.Dispose();
}
