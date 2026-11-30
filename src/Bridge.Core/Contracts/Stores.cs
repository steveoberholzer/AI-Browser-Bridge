using Bridge.Core.Models;

namespace Bridge.Core.Contracts;

public interface IProfileStore
{
    IReadOnlyList<BrowserProfile> List();
    BrowserProfile? Get(string id);
    void Save(BrowserProfile profile);
    void Delete(string id);
}

public interface IAgentStore
{
    IReadOnlyList<AgentIdentity> List();
    AgentIdentity? Get(string id);
    AgentIdentity? FindByTokenHash(string tokenHash);
    void Save(AgentIdentity agent);
}

public interface ITaskStore
{
    void Save(AgentTask task);
    AgentTask? Get(string id);
    IReadOnlyList<AgentTask> ListActive();
}

public interface IActionStore
{
    void Save(ActionRecord action);
    /// <summary>Finds a persisted action (possibly from an earlier session) by idempotency key.</summary>
    (string Id, string Hash, string State)? FindIdempotent(string agentId, string key);
    void SaveApproval(ApprovalRequest approval);
    void SaveLease(OverrideLease lease);
}

public interface IPolicyStore
{
    IReadOnlyList<PolicyRule> List();
    void Save(PolicyRule rule, string changedBy);
    void Delete(string id, string changedBy);
}

public interface IMessageStore
{
    void SaveMessage(OperatorMessage message);
    void SaveQuestion(OperatorQuestion question);
    IReadOnlyList<OperatorMessage> RecentMessages(int max);
    IReadOnlyList<OperatorQuestion> OpenQuestions();
}
