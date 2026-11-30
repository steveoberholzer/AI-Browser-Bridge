using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Process-wide governance state. Always starts in Supervised. Only operator-facing code (the desktop UI)
/// holds a reference capable of changing mode; the agent API has no route to these setters.
/// </summary>
public sealed class GovernanceState(IClock clock, IEventBus bus, IAuditWriter audit)
{
    private readonly object _gate = new();
    private OperatingMode _mode = OperatingMode.Supervised;
    private bool _stopped;
    private BrowserProfile? _profile;
    private bool _profileConfirmed;

    public event EventHandler? Changed;

    public OperatingMode Mode { get { lock (_gate) return _mode; } }
    public bool EmergencyStopped { get { lock (_gate) return _stopped; } }
    public BrowserProfile? Profile { get { lock (_gate) return _profile; } }
    public bool ProfileConfirmed { get { lock (_gate) return _profileConfirmed; } }
    public DateTimeOffset? StoppedUtc { get; private set; }

    /// <summary>Operator-only. Unrestricted cannot be selected here; it requires an override lease.</summary>
    public void SetMode(OperatingMode mode, string operatorIdentity)
    {
        if (mode == OperatingMode.Unrestricted)
            throw new InvalidOperationException("Unrestricted access is granted only through a scoped override lease.");
        OperatingMode old;
        lock (_gate)
        {
            if (_stopped && mode != OperatingMode.Supervised && mode != OperatingMode.ReadOnly)
                throw new InvalidOperationException("Resume from emergency stop before widening the mode.");
            old = _mode;
            _mode = mode;
        }
        if (old != mode)
        {
            _ = audit.WriteAsync("mode", "mode.changed", operatorIdentity: operatorIdentity, before: old.ToString(), after: mode.ToString());
            bus.Publish(EventTypes.ModeChanged, new { mode, previous = old });
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Called on agent reconnection: drop back to Supervised unless the operator chose the narrower Read Only.</summary>
    public void ResetToSafeMode(string reason)
    {
        bool changed;
        OperatingMode old;
        lock (_gate)
        {
            old = _mode;
            changed = _mode == OperatingMode.Trusted;
            if (changed) _mode = OperatingMode.Supervised;
        }
        if (!changed) return;
        _ = audit.WriteAsync("mode", "mode.reset", details: reason, before: old.ToString(), after: OperatingMode.Supervised.ToString());
        bus.Publish(EventTypes.ModeChanged, new { mode = OperatingMode.Supervised, previous = old, reason });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Operator selects a profile. Switching profile resets to Supervised and requires confirmation.</summary>
    public void SetProfile(BrowserProfile? profile, bool confirmed, string operatorIdentity)
    {
        string? oldId;
        lock (_gate)
        {
            oldId = _profile?.Id;
            _profile = profile;
            _profileConfirmed = confirmed && profile is not null;
            if (oldId != profile?.Id && _mode == OperatingMode.Trusted) _mode = OperatingMode.Supervised;
        }
        _ = audit.WriteAsync("profile", confirmed ? "profile.confirmed" : "profile.selected", operatorIdentity: operatorIdentity,
            profileId: profile?.Id, before: oldId, after: profile?.Id, details: profile is null ? null : $"{profile.DisplayName} [{profile.Environment}]");
        bus.Publish(EventTypes.ProfileChanged, new { profileId = profile?.Id, environment = profile?.Environment, confirmed = _profileConfirmed });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ConfirmProfile(string operatorIdentity)
    {
        BrowserProfile? p;
        lock (_gate) { p = _profile; _profileConfirmed = p is not null; }
        if (p is null) return;
        _ = audit.WriteAsync("profile", "profile.confirmed", operatorIdentity: operatorIdentity, profileId: p.Id, details: $"{p.DisplayName} [{p.Environment}]");
        bus.Publish(EventTypes.ProfileChanged, new { profileId = p.Id, environment = p.Environment, confirmed = true });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Sets the stop flag atomically. Returns false if already stopped.</summary>
    internal bool TrySetStopped()
    {
        lock (_gate)
        {
            if (_stopped) return false;
            _stopped = true;
            StoppedUtc = clock.UtcNow;
            return true;
        }
    }

    internal void ClearStopped()
    {
        lock (_gate)
        {
            _stopped = false;
            _mode = OperatingMode.Supervised;
            StoppedUtc = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
