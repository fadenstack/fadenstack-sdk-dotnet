using Fadenstack.Storage;

namespace Fadenstack.Agents;

/// <summary>
/// Keeps a module that holds a person's state (the MCP servers, the skills) with one own-AI person of the device
/// (<see cref="LocalProfileOptions.Person"/>). An agent of another person that is built with the same module is refused, and so is an agent of a
/// server beside a further person's: the two agents would work with whatever person the module read last. The module's next agent of the same
/// person is fine (OWASP ASVS 5.0 V8.2.2). The device's first person and a server may share a module, as before there were several persons.
/// </summary>
internal sealed class OwnAiPersonGuard
{
    private readonly object _gate = new();
    private readonly string _module;
    private string? _userId;
    private int _agents, _serverAgents;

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

    /// <summary>Whether an agent of a server was built with the module.</summary>
    public bool ServesServer
    {
        get
        {
            lock (_gate)
            {
                return _serverAgents > 0;
            }
        }
    }

    /// <summary>
    /// Takes the module for <paramref name="userId"/>, an own-AI person's, or null for an agent of a server; throws when it serves another one
    /// it must be kept from. What is returned gives it back, for an agent that is not built after all.
    /// </summary>
    public Action Serve(string? userId)
    {
        lock (_gate)
        {
            if (userId is null ? IsFurther(_userId)
                : (_userId is not null && !string.Equals(_userId, userId, StringComparison.Ordinal)) || (_serverAgents > 0 && IsFurther(userId)))
            {
                throw new InvalidOperationException(
                    $"This {_module} already serves another person (LocalProfileOptions.Person): give each person's agent one of its own.");
            }
            if (userId is null)
            {
                _serverAgents++;
            }
            else
            {
                _userId = userId;
                _agents++;
            }
        }
        return () =>
        {
            lock (_gate)
            {
                if (userId is null)
                {
                    _serverAgents--;
                }
                else if (--_agents == 0)
                {
                    _userId = null;
                }
            }
        };
    }

    /// <summary>Whether the user id is a further own-AI person's, not the device's first one's.</summary>
    internal static bool IsFurther(string? userId) => userId?.StartsWith(FadenstackPaths.StandaloneMarker, StringComparison.Ordinal) == true;
}
