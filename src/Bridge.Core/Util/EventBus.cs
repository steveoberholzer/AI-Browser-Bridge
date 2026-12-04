using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Bridge.Core.Contracts;
using Bridge.Core.Models;

namespace Bridge.Core.Util;

/// <summary>In-process event bus with a bounded replay buffer for SSE reconnection (Last-Event-ID).</summary>
public sealed class EventBus(IClock clock, int replayCapacity = 2000) : IEventBus
{
    private readonly RingBuffer<BridgeEvent> _replay = new(replayCapacity);
    private readonly object _gate = new();
    private readonly List<(string AgentId, Channel<BridgeEvent> Channel)> _subscribers = [];
    private long _sequence;

    public event EventHandler<BridgeEvent>? Published;

    public BridgeEvent Publish(string type, object? data, string? agentId = null)
    {
        BridgeEvent evt;
        List<(string, Channel<BridgeEvent>)> subs;
        lock (_gate)
        {
            evt = new BridgeEvent { Sequence = ++_sequence, Type = type, TimestampUtc = clock.UtcNow, AgentId = agentId, Data = data };
            _replay.Add(evt);
            subs = [.. _subscribers];
        }
        foreach (var (subAgent, channel) in subs)
            if (evt.AgentId is null || evt.AgentId == subAgent)
                channel.Writer.TryWrite(evt); // bounded, drop-oldest: slow consumers cannot block the bridge
        Published?.Invoke(this, evt);
        return evt;
    }

    public bool TryReplay(long afterSequence, string agentId, out IReadOnlyList<BridgeEvent> events)
    {
        var all = _replay.Snapshot();
        events = all.Where(e => e.Sequence > afterSequence && (e.AgentId is null || e.AgentId == agentId)).ToList();
        var oldest = all.Count > 0 ? all[0].Sequence : _sequence + 1;
        return afterSequence + 1 >= oldest || all.Count < _replay.Capacity;
    }

    public (ChannelReader<BridgeEvent> Reader, IDisposable Registration) Subscribe(string agentId)
    {
        var channel = Channel.CreateBounded<BridgeEvent>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
        var entry = (agentId, channel);
        lock (_gate) _subscribers.Add(entry);
        return (channel.Reader, new Registration(() => { lock (_gate) _subscribers.Remove(entry); channel.Writer.TryComplete(); }));
    }

    public async IAsyncEnumerable<BridgeEvent> SubscribeAsync(string agentId, [EnumeratorCancellation] CancellationToken ct)
    {
        var (reader, registration) = Subscribe(agentId);
        using (registration)
            await foreach (var e in reader.ReadAllAsync(ct)) yield return e;
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) dispose(); }
    }

    public int SubscriberCount(string agentId) { lock (_gate) return _subscribers.Count(s => s.AgentId == agentId); }
}

public static class EventTypes
{
    public const string ActionUpdated = "action.updated";
    public const string ApprovalRequested = "approval.requested";
    public const string ApprovalDecided = "approval.decided";
    public const string DiscussionMessage = "discussion.message";
    public const string OperatorMessage = "operator.message";
    public const string QuestionAnswered = "question.answered";
    public const string QuestionUpdated = "question.updated";
    public const string ModeChanged = "mode.changed";
    public const string EmergencyStop = "emergency.stop";
    public const string EmergencyResume = "emergency.resume";
    public const string LeaseGranted = "lease.granted";
    public const string LeaseRevoked = "lease.revoked";
    public const string LeaseExtended = "lease.extended";
    public const string ProfileChanged = "profile.changed";
    public const string TabUpdated = "tab.updated";
    public const string TaskUpdated = "task.updated";
    public const string KnowledgeUpdated = "knowledge.updated";
    public const string RecordingUpdated = "recording.updated";
    public const string Heartbeat = "heartbeat";
}
