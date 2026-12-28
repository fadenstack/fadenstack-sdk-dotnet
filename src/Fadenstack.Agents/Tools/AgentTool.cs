using System.ComponentModel;
using System.Reflection;
using System.Text;
using Fadenstack.Tools;
using Microsoft.Extensions.AI;

namespace Fadenstack.Agents;

/// <summary>
/// Marks a method as a host tool and says what it does: <c>[AgentTool(ToolClass.Read)]</c>. The description
/// comes from <see cref="DescriptionAttribute"/>; the name is the method's in snake_case (<c>ReadPageAsync</c> →
/// <c>read_page</c>) unless <see cref="Name"/> says otherwise. A tool without a class is
/// <see cref="ToolClass.Unknown"/>: it always asks.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AgentToolAttribute : Attribute
{
    public AgentToolAttribute(ToolClass toolClass = ToolClass.Unknown)
    {
        Class = toolClass;
    }

    public ToolClass Class { get; }

    public string? Name { get; set; }

    /// <summary>
    /// Reaches outside the organisation (a web search, opening a page): recorded, and an approval card says that what it
    /// is given leaves the organisation (<see cref="ApprovalRequest.OpenWorld"/>). Below Auto a call to it asks, and an approval
    /// of it stands for the conversation at most (<see cref="ToolModes.Decide"/>).
    /// </summary>
    public bool OpenWorld { get; set; }

    /// <summary>
    /// The tool asks the server's image model for a picture (an app's <c>insert_image</c>, <c>add_image</c>). The agent offers
    /// it to the model only while <see cref="FadenstackAgent.ImagesAvailable"/> is true, and refuses a call to it by name otherwise,
    /// as it refuses an unknown tool. The tool stays registered: <see cref="FadenstackAgent.Tools"/> does not change.
    /// </summary>
    public bool MakesPictures { get; set; }
}

/// <summary>
/// Says that a tool puts content a model wrote where people read it (a document, a mail, a web page): which argument
/// carries it, its media type, and what kind of edit it makes. <c>[AgentTool(ToolClass.Write), Emits("text",
/// "text/markdown", EditKind.Generated)]</c>. Metadata only: with <c>Fadenstack.Provenance</c> the tool places the
/// content through <c>IProvenance.PlaceAsync</c>, which marks it, and a call that places nothing is recorded as
/// unmarked. Once per argument.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class EmitsAttribute : Attribute
{
    public EmitsAttribute(string argument, string mediaType, EditKind editKind = EditKind.Generated)
    {
        Argument = argument;
        MediaType = mediaType;
        EditKind = editKind;
    }

    /// <summary>The parameter that carries the content, by its name in the method.</summary>
    public string Argument { get; }

    /// <summary><c>text/plain</c>, <c>text/markdown</c>, <c>text/html</c>, <c>image/png</c>, ...</summary>
    public string MediaType { get; }

    /// <summary>The kind of edit the tool makes, unless <see cref="EditKindFrom"/> decides per call.</summary>
    public EditKind EditKind { get; }

    /// <summary>
    /// A method of the same class that decides the edit kind from a call's arguments:
    /// <c>EditKind Name(IReadOnlyDictionary&lt;string, object?&gt; arguments)</c>, static or not. Declared
    /// <c>EditKind?</c>, it returns null for a call whose argument is not content for people to read (an option picked in
    /// a drop-down, a check box ticked): that call's placement is not marked and not reported, and a call that does not
    /// place it is not recorded as unmarked.
    /// </summary>
    public string? EditKindFrom { get; set; }
}

/// <summary>
/// Marks a type (or a parameter) that a tool gets from its call's tool services rather than from the model: a tool
/// method's parameter of such a type is bound from <see cref="AIFunctionArguments.Services"/> and left out of the
/// tool's JSON schema. Modules add the services with <see cref="AgentBuilder.AddToolService{T}"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Parameter, Inherited = false)]
public sealed class ToolServiceAttribute : Attribute
{
}

/// <summary>Content for people a tool writes: the argument that carries it, its media type, and the kind of edit.</summary>
public sealed record ToolOutput
{
    public ToolOutput(string argument, string mediaType, EditKind editKind = EditKind.Generated)
    {
        Argument = string.IsNullOrWhiteSpace(argument) ? throw new ArgumentException("An output names its argument.", nameof(argument)) : argument;
        MediaType = string.IsNullOrWhiteSpace(mediaType) ? throw new ArgumentException("An output has a media type.", nameof(mediaType)) : mediaType;
        EditKind = editKind;
    }

    public string Argument { get; }

    public string MediaType { get; }

    /// <summary>The kind of edit, unless <see cref="EditKindOf"/> decides per call.</summary>
    public EditKind EditKind { get; }

    /// <summary>
    /// Decides the edit kind from a call's arguments (an "improve" tool that only corrects for light changes); null for a
    /// call whose argument is not content for people to read (a drop-down option, a check box).
    /// </summary>
    public Func<IReadOnlyDictionary<string, object?>, EditKind?>? EditKindOf { get; init; }

    /// <summary>The edit kind of one call; null when <see cref="EditKindOf"/> says the call writes no content.</summary>
    public EditKind? EditKindFor(IReadOnlyDictionary<string, object?> arguments) => EditKindOf is { } of ? of(arguments) : EditKind;

    /// <summary>Whether one call writes content for people to read: false when <see cref="EditKindOf"/> says null.</summary>
    public bool IsContentFor(IReadOnlyDictionary<string, object?> arguments) => EditKindFor(arguments) is not null;
}

/// <summary>
/// Lets a tool source choose, per conversation, which of its tools the model is offered: tools that come in only when the
/// model asks for them. Called from any thread.
/// </summary>
public interface IToolScope
{
    /// <summary>Whether the model is offered <paramref name="tool"/> in <paramref name="session"/> now.</summary>
    bool Offers(AgentTool tool, ChatSession session);

    /// <summary>
    /// Called before a call of <paramref name="tool"/> is approved or run. Returns the text that answers the call instead (the tool
    /// was not in scope and is now), or null to run it.
    /// </summary>
    string? BeforeCall(AgentTool tool, ChatSession session);
}

/// <summary>A tool the agent can run: the function, what it does, and where it runs.</summary>
public sealed class AgentTool
{
    public AgentTool(AIFunction function, ToolClass toolClass = ToolClass.Unknown, string source = "host",
        string? server = null, bool? openWorld = null)
    {
        Function = function ?? throw new ArgumentNullException(nameof(function));
        Class = toolClass;
        Source = source;
        Server = server;
        OpenWorld = openWorld;
    }

    public AIFunction Function { get; }

    public string Name => Function.Name;

    /// <summary>What the integrator says the tool does; the agent's contract may make it stricter.</summary>
    public ToolClass Class { get; }

    /// <summary><c>host</c> (the host application) or <c>mcp</c> (a local MCP server).</summary>
    public string Source { get; }

    /// <summary>The MCP server's label, for an MCP tool.</summary>
    public string? Server { get; }

    /// <summary>Reaches outside the organisation (a web search, opening a page): below Auto a call to it asks. Null when nobody said.</summary>
    public bool? OpenWorld { get; }

    /// <summary>
    /// The tool asks the server's image model for a picture (an app's <c>insert_image</c>, <c>add_image</c>); see
    /// <see cref="AgentToolAttribute.MakesPictures"/>. While <see cref="FadenstackAgent.ImagesAvailable"/> is false the agent leaves
    /// it out of what the model is offered, on every turn, and a call to it by name is refused as unknown and does not run.
    /// </summary>
    public bool MakesPictures { get; init; }

    /// <summary>What the MCP server's annotations say: the tool only reads. Null when the server did not say; the card shows it, no mode acts on it.</summary>
    public bool? ReadOnlyHint { get; init; }

    /// <summary>What the MCP server's annotations say: the tool may delete or overwrite. Null when the server did not say.</summary>
    public bool? DestructiveHint { get; init; }

    /// <summary>
    /// What the agent's contract says about asking, from the server: <c>always</c> asks every time, and nothing the user
    /// allowed before answers it; <c>ask</c> asks even where the tool mode would run the call, though "for this chat" or
    /// "always" may answer it; <c>never</c> runs a read or write tool the mode would ask about. Null: the mode decides.
    /// </summary>
    public string? Approval { get; init; }

    /// <summary>
    /// What a call acts on, in the user's words (<c>button "Send" on mail.example.com</c>), for the approval card
    /// (<see cref="ApprovalRequest.Target"/>): called only when the user is asked (the SDK hands the call to the approval handler),
    /// once per card and before it, so they see what the call will touch, not only its arguments; never for a call that runs unasked
    /// or that a standing approval or a grant answers. Null, empty, a failure or no answer within 3 seconds shows the arguments alone.
    /// It gets the arguments alone: to know which call a card is for, use <see cref="IAgentApprovalHooks"/>, which carries the
    /// session and the call's id (and comes right after this, for a call the hooks saw).
    /// </summary>
    public Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<string?>>? Describe { get; init; }

    /// <summary>
    /// Whether one call of the app's own destructive tool can be undone, from its arguments (a deletion the person can restore for a
    /// while). True lets the person's kept choice answer the call (<see cref="FadenstackAgent.AllowWithoutAskingAsync"/>), and the card
    /// says it deletes and can be undone for a while (<see cref="ApprovalRequest.Undoable"/>). Asked once per call, before a call a kept
    /// choice could answer and for the card. False, a failure or no answer within 3 seconds means it cannot be undone: the call asks
    /// and the card says "Cannot be undone". Called on a thread-pool thread, with a copy of the arguments. Read only for a <c>host</c>
    /// tool of class <see cref="ToolClass.Destructive"/>; null: no call of the tool can be undone.
    /// </summary>
    public Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<bool>>? Undoable { get; init; }

    /// <summary>
    /// The content for people the tool writes (<see cref="EmitsAttribute"/>): which argument, its media type, the kind of
    /// edit. Empty for a tool that writes none.
    /// </summary>
    public IReadOnlyList<ToolOutput> Outputs { get; init; } = Array.Empty<ToolOutput>();

    /// <summary>
    /// Decides per conversation whether the model is offered this tool (local MCP tools are, once found); null: always offered.
    /// A tool it does not offer can still be called by name: <see cref="IToolScope.BeforeCall"/> answers.
    /// </summary>
    public IToolScope? Scope { get; init; }

    /// <summary>
    /// What the SDK declares to the server about this tool (the manifest's <c>sdk_tools</c>): set by the SDK on its own tools and nowhere
    /// else, so an app's tool, or a server's or a source's of the same name, is never declared as one.
    /// </summary>
    internal SdkDeclaration? Declaration { get; init; }

    /// <summary>
    /// The SDK's tool search, <c>find_tool</c> (the local MCP module's): a name the SDK keeps for itself. It only switches
    /// tools on for the conversation, so a Fadenstack gateway takes it as read and the tools it finds ask on their own calls;
    /// an app's tool cannot take the name (the builder refuses it), so the gateway's word cannot reach one with side effects.
    /// </summary>
    public const string ToolSearchName = "find_tool";

    /// <summary>
    /// The names the SDK keeps for its own tools (sdk/52 §10.5, the owner, 14 Nov 2026): <c>find_tool</c> (the tool search),
    /// <c>load_skill</c>, <c>read_skill_resource</c> and <c>run_skill_script</c> (skills on the device), <c>web_search</c>, and <c>read_result</c> (an earlier result read back, sdk 0.3.1-rc.4).
    /// A Fadenstack gateway gives these names the class of the SDK's own tool, so no app's tool may carry one: the builder
    /// refuses it, and an app's tool source that brings one has it left out. Only the SDK's own sources bring them.
    /// </summary>
    public static IReadOnlyList<string> ReservedNames { get; } = new[]
    {
        ToolSearchName, "load_skill", "read_skill_resource", "run_skill_script", "web_search", "read_result",
    };

    /// <summary>Whether <paramref name="name"/> is one the SDK keeps for its own tools (<see cref="ReservedNames"/>).</summary>
    internal static bool IsReserved(string name) => ReservedNames.Contains(name, StringComparer.Ordinal);

    /// <summary>The host tools of <paramref name="target"/>: its public methods marked <see cref="AgentToolAttribute"/>.</summary>
    public static IReadOnlyList<AgentTool> From(object target)
    {
        var type = target is Type t ? t : target.GetType();
        var instance = target is Type ? null : target;
        var flags = BindingFlags.Public | BindingFlags.Static | (instance is null ? 0 : BindingFlags.Instance);
        var tools = new List<AgentTool>();
        foreach (var method in type.GetMethods(flags))
        {
            if (method.IsDefined(typeof(AgentToolAttribute), false))
            {
                tools.Add(FromMethod(method, instance));
            }
        }
        if (tools.Count == 0)
        {
            throw new ArgumentException($"{type.Name} has no public methods marked [AgentTool].", nameof(target));
        }
        return tools;
    }

    /// <summary>
    /// A host tool from one method, under the name, class and description the host gives -- for a host that names its
    /// tools itself -- else those of its <see cref="AgentToolAttribute"/> (the name in snake_case, the class
    /// <see cref="ToolClass.Unknown"/> without one) and its <see cref="DescriptionAttribute"/>. Its parameters are bound as
    /// <see cref="From"/> binds them (tool services from the call), and its <see cref="EmitsAttribute"/>s are its
    /// <see cref="Outputs"/>, with <see cref="EmitsAttribute.EditKindFrom"/>.
    /// </summary>
    /// <param name="method">The tool's method; it need not be marked <see cref="AgentToolAttribute"/>.</param>
    /// <param name="target">The instance an instance method runs on (and its <c>EditKindFrom</c> method); null for a static one.</param>
    /// <param name="name">The name the model calls it by; letters, digits, <c>_</c> and <c>-</c>.</param>
    /// <param name="toolClass">What it does.</param>
    /// <param name="description">What the model is told it does.</param>
    /// <param name="makesPictures">Whether the tool asks the image model for a picture (<see cref="MakesPictures"/>); null: what its <see cref="AgentToolAttribute.MakesPictures"/> says.</param>
    public static AgentTool FromMethod(MethodInfo method, object? target, string? name = null, ToolClass? toolClass = null, string? description = null,
        bool? makesPictures = null)
    {
        if (method is null)
        {
            throw new ArgumentNullException(nameof(method));
        }
        if (!method.IsStatic && target is null)
        {
            throw new ArgumentException($"{method.Name} is an instance method: give the instance it runs on.", nameof(target));
        }
        var marker = method.GetCustomAttribute<AgentToolAttribute>();
        var function = AIFunctionFactory.Create(method, method.IsStatic ? null : target, new AIFunctionFactoryOptions
        {
            Name = name ?? marker?.Name ?? SnakeCase(method.Name),
            Description = description ?? method.GetCustomAttribute<DescriptionAttribute>()?.Description,
            ConfigureParameterBinding = ToolServiceBinding,
        });
        return new AgentTool(function, toolClass ?? marker?.Class ?? ToolClass.Unknown, openWorld: marker?.OpenWorld == true ? true : null)
        {
            Outputs = OutputsOf(method, target),
            MakesPictures = makesPictures ?? marker?.MakesPictures == true,
        };
    }

    /// <summary>
    /// For <see cref="AIFunctionFactoryOptions.ConfigureParameterBinding"/>: a parameter whose type (or itself) is marked
    /// <see cref="ToolServiceAttribute"/> is bound from the call's tool services and left out of the JSON schema; any
    /// other parameter is bound as usual. A parameter with a default gets it when no module added the service.
    /// </summary>
    public static AIFunctionFactoryOptions.ParameterBindingOptions ToolServiceBinding(ParameterInfo parameter) =>
        IsToolService(parameter)
            ? new AIFunctionFactoryOptions.ParameterBindingOptions { ExcludeFromSchema = true, BindParameter = BindToolService }
            : default;

    internal static bool IsToolService(ParameterInfo parameter) =>
        parameter.IsDefined(typeof(ToolServiceAttribute), false) || parameter.ParameterType.IsDefined(typeof(ToolServiceAttribute), false);

    private static object? BindToolService(ParameterInfo parameter, AIFunctionArguments arguments)
    {
        if (arguments.Services?.GetService(parameter.ParameterType) is { } service)
        {
            return service;
        }
        if (parameter.HasDefaultValue)
        {
            return parameter.DefaultValue;
        }
        throw new InvalidOperationException(
            $"'{parameter.Name}' needs {parameter.ParameterType.Name}: add the module that provides it to the agent's builder.");
    }

    /// <summary>
    /// The content a method declares it writes: its <see cref="EmitsAttribute"/>s as <see cref="ToolOutput"/>s, with the
    /// <see cref="EmitsAttribute.EditKindFrom"/> method bound to <paramref name="instance"/> (null for a static one). Each
    /// must name one of the method's parameters, once. For a host that builds its <see cref="AgentTool"/>s itself.
    /// </summary>
    public static IReadOnlyList<ToolOutput> OutputsOf(MethodInfo method, object? instance)
    {
        if (method is null)
        {
            throw new ArgumentNullException(nameof(method));
        }
        var emits = method.GetCustomAttributes<EmitsAttribute>().ToList();
        if (emits.Count == 0)
        {
            return Array.Empty<ToolOutput>();
        }
        var parameters = method.GetParameters().Select(p => p.Name).ToList();
        var outputs = new List<ToolOutput>();
        foreach (var e in emits)
        {
            if (!parameters.Contains(e.Argument))
            {
                throw new ArgumentException($"{method.Name} emits '{e.Argument}', which is not one of its parameters.");
            }
            if (outputs.Any(o => o.Argument == e.Argument))
            {
                throw new ArgumentException($"{method.Name} emits '{e.Argument}' twice.");
            }
            outputs.Add(new ToolOutput(e.Argument, e.MediaType, e.EditKind) { EditKindOf = Decider(method, instance, e.EditKindFrom) });
        }
        return outputs;
    }

    private static Func<IReadOnlyDictionary<string, object?>, EditKind?>? Decider(MethodInfo tool, object? instance, string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var method = tool.DeclaringType!.GetMethods(flags).FirstOrDefault(m => m.Name == name
            && (m.ReturnType == typeof(EditKind) || m.ReturnType == typeof(EditKind?))
            && m.GetParameters() is { Length: 1 } p && p[0].ParameterType == typeof(IReadOnlyDictionary<string, object?>));
        if (method is null || (!method.IsStatic && instance is null))
        {
            throw new ArgumentException(
                $"{tool.Name}: EditKindFrom names '{name}', which is not an 'EditKind {name}(IReadOnlyDictionary<string, object?>)' (or 'EditKind?') it can call.");
        }
        var target = method.IsStatic ? null : instance;
        return arguments => (EditKind?)method.Invoke(target, new object[] { arguments });
    }

    internal static string SnakeCase(string name)
    {
        if (name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5)
        {
            name = name.Substring(0, name.Length - 5);
        }
        var builder = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
            {
                builder.Append('_');
            }
            builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    /// <summary>
    /// The class the agent runs the tool under: the stricter of the integrator's and the agent contract's
    /// (<c>risk</c>). The client may be stricter than the server, never looser.
    /// </summary>
    internal static ToolClass Effective(ToolClass declared, ToolClass? contract)
    {
        if (contract is null || contract == ToolClass.Unknown)
        {
            return declared;
        }
        if (declared == ToolClass.Unknown)
        {
            return contract.Value;
        }
        return Rank(declared) >= Rank(contract.Value) ? declared : contract.Value;
    }

    private static int Rank(ToolClass c) => c switch
    {
        ToolClass.Read => 0,
        ToolClass.Write => 1,
        _ => 2,
    };
}
