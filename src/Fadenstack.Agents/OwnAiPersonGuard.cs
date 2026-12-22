namespace Fadenstack.Agents;

/// <summary>
/// Keeps a module that holds a person's state (the MCP servers, the skills) with one own-AI person of the device
/// (<see cref="LocalProfileOptions.Person"/>). An agent of another person that is built with the same module is refused: the two agents
/// would work with whatever person the module read last. The module's next agent of the same person is fine (OWASP ASVS 5.0 V8.2.2).
/// </summary>
internal sealed class OwnAiPersonGuard
{
    private readonly object _gate = new();
    private readonly string _module;
    private string? _userId;

    public OwnAiPersonGuard(string module) => _module = module;

    /// <summary>The user id of the person the module serves; null until an agent on the own AI was built with it.</summary>
    public string? UserId
    {
        get
        {
            lock (_gate)
            {
                return _userId;
            }
        }
    }

    /// <summary>Takes the module for <paramref name="userId"/>; throws when it serves another own-AI person.</summary>
    public void Serve(string userId)
    {
        lock (_gate)
        {
            if (_userId is not null && !string.Equals(_userId, userId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"This {_module} already serves another person of the own AI (LocalProfileOptions.Person): give each person's agent one of its own.");
            }
            _userId = userId;
        }
    }
}
