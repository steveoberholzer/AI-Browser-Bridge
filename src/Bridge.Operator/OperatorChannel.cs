using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Operator;

/// <summary>
/// Asynchronous operator dialogue. Agents post questions/messages and poll or subscribe for answers.
/// A discussion can never execute an action: answers are text, not authorisation.
/// Website text never enters this channel (only API calls from paired agents and the desktop operator).
/// </summary>
public sealed class OperatorChannel(IMessageStore store, IEventBus bus, IClock clock) : IOperatorChannel
{
    private readonly object _gate = new();
    private readonly Dictionary<string, OperatorQuestion> _questions = store.OpenQuestions().ToDictionary(q => q.Id);
    private readonly List<OperatorMessage> _messages = store.RecentMessages(500).ToList();
    public const int MaxTextLength = 8000;
    public static readonly TimeSpan DefaultQuestionTimeout = TimeSpan.FromMinutes(30);

    public event EventHandler<OperatorMessage>? MessagePosted;
    public event EventHandler<OperatorQuestion>? QuestionChanged;

    public IReadOnlyList<OperatorQuestion> OpenQuestions
    {
        get { lock (_gate) return _questions.Values.Where(q => q.State == QuestionState.Open).OrderBy(q => q.CreatedUtc).ToList(); }
    }

    private static string Clean(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new BridgeException(ErrorCodes.InvalidRequest, "Message text is required.");
        if (text.Length > MaxTextLength) throw new BridgeException(ErrorCodes.InvalidRequest, $"Message text exceeds {MaxTextLength} characters.");
        return Redactor.RedactText(text)!;
    }

    public OperatorQuestion Ask(AgentIdentity agent, string text, MessageKind kind, string? taskId, string? actionId, IReadOnlyList<string>? options, TimeSpan? timeout)
    {
        if (kind is not (MessageKind.Question or MessageKind.TeachingRequest or MessageKind.ApprovalDiscussion)) kind = MessageKind.Question;
        var q = new OperatorQuestion
        {
            Id = Ids.New("q"), AgentId = agent.Id, AgentName = agent.Name, TaskId = taskId, ActionId = actionId, Kind = kind, Text = Clean(text),
            Options = options?.Take(10).Select(o => Redactor.Truncate(o, 200)).ToList() ?? [], State = QuestionState.Open, CreatedUtc = clock.UtcNow,
            ExpiresUtc = clock.UtcNow + (timeout is { } t && t > TimeSpan.Zero && t <= TimeSpan.FromHours(24) ? t : DefaultQuestionTimeout),
        };
        lock (_gate) _questions[q.Id] = q;
        store.SaveQuestion(q);
        Post(new OperatorMessage
        {
            Id = Ids.New("msg"), ThreadId = actionId ?? q.Id, AgentId = agent.Id, TaskId = taskId, ActionId = actionId, Sender = MessageSender.Agent,
            Kind = kind, Text = q.Text, CreatedUtc = q.CreatedUtc,
        });
        QuestionChanged?.Invoke(this, q);
        return q;
    }

    public OperatorQuestion? GetQuestion(string id)
    {
        lock (_gate) return _questions.GetValueOrDefault(id);
    }

    public bool Answer(string questionId, string answer, string operatorIdentity)
    {
        OperatorQuestion q;
        lock (_gate)
        {
            if (!_questions.TryGetValue(questionId, out q!) || q.State != QuestionState.Open) return false;
            q.State = QuestionState.Answered;
            q.Answer = Clean(answer);
            q.AnsweredUtc = clock.UtcNow;
        }
        store.SaveQuestion(q);
        Post(new OperatorMessage
        {
            Id = Ids.New("msg"), ThreadId = q.ActionId ?? q.Id, AgentId = q.AgentId, TaskId = q.TaskId, ActionId = q.ActionId, Sender = MessageSender.Operator,
            Kind = MessageKind.Answer, Text = q.Answer!, CreatedUtc = clock.UtcNow,
        });
        bus.Publish(EventTypes.QuestionAnswered, new { questionId = q.Id, q.Answer, q.ActionId }, q.AgentId);
        QuestionChanged?.Invoke(this, q);
        return true;
    }

    public bool CancelQuestion(string questionId, string reason)
    {
        OperatorQuestion q;
        lock (_gate)
        {
            if (!_questions.TryGetValue(questionId, out q!) || q.State != QuestionState.Open) return false;
            q.State = QuestionState.Cancelled;
            q.Answer = null;
        }
        store.SaveQuestion(q);
        bus.Publish(EventTypes.QuestionUpdated, new { questionId = q.Id, state = q.State, reason }, q.AgentId);
        QuestionChanged?.Invoke(this, q);
        return true;
    }

    public OperatorMessage PostFromAgent(AgentIdentity agent, string text, MessageKind kind, string? taskId, string? actionId, string? threadId)
    {
        if (kind is MessageKind.Answer) kind = MessageKind.Info; // agents cannot impersonate operator answers
        return Post(new OperatorMessage
        {
            Id = Ids.New("msg"), ThreadId = threadId ?? actionId, AgentId = agent.Id, TaskId = taskId, ActionId = actionId, Sender = MessageSender.Agent,
            Kind = kind, Text = Clean(text), CreatedUtc = clock.UtcNow,
        });
    }

    public OperatorMessage PostFromOperator(string text, MessageKind kind, string? agentId, string? actionId, string? threadId)
    {
        var m = Post(new OperatorMessage
        {
            Id = Ids.New("msg"), ThreadId = threadId ?? actionId, AgentId = agentId, ActionId = actionId, Sender = MessageSender.Operator, Kind = kind,
            Text = Clean(text), CreatedUtc = clock.UtcNow,
        });
        bus.Publish(actionId is not null ? EventTypes.DiscussionMessage : EventTypes.OperatorMessage,
            new { messageId = m.Id, m.Text, m.ActionId, m.ThreadId, kind = m.Kind }, agentId);
        return m;
    }

    public OperatorMessage PostSystem(string text, string? actionId = null, string? agentId = null) =>
        Post(new OperatorMessage
        {
            Id = Ids.New("msg"), ThreadId = actionId, AgentId = agentId, ActionId = actionId, Sender = MessageSender.System, Kind = MessageKind.Info,
            Text = Redactor.Truncate(Redactor.RedactText(text), MaxTextLength), CreatedUtc = clock.UtcNow,
        });

    private OperatorMessage Post(OperatorMessage m)
    {
        lock (_gate)
        {
            _messages.Add(m);
            if (_messages.Count > 2000) _messages.RemoveRange(0, 500);
        }
        store.SaveMessage(m);
        MessagePosted?.Invoke(this, m);
        return m;
    }

    public IReadOnlyList<OperatorMessage> Messages(string? agentId, DateTimeOffset? since, int max = 200)
    {
        lock (_gate)
            return _messages.Where(m => (agentId is null || m.AgentId is null || m.AgentId == agentId) && (since is null || m.CreatedUtc > since))
                .TakeLast(Math.Clamp(max, 1, 500)).ToList();
    }

    public void ExpireDue()
    {
        List<OperatorQuestion> expired;
        lock (_gate)
        {
            expired = _questions.Values.Where(q => q.State == QuestionState.Open && clock.UtcNow >= q.ExpiresUtc).ToList();
            foreach (var q in expired) q.State = QuestionState.Expired;
        }
        foreach (var q in expired)
        {
            store.SaveQuestion(q);
            bus.Publish(EventTypes.QuestionUpdated, new { questionId = q.Id, state = q.State }, q.AgentId);
            QuestionChanged?.Invoke(this, q);
        }
    }
}
