using System.Globalization;
using System.Net;
using System.Text;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// What a person is told about a failure (sdk 0.3.1-rc.4; OWASP ASVS 5.0 V16.5.1, V16.2): an endpoint's own words can echo what was
/// sent (Ollama's "error parsing tool call: raw='{…}'" carries the model's arguments), so they never reach the screen; each kind the
/// SDK knows has a sentence in the panel's language; a Fadenstack server's refusal keeps the server's words; anything else is generic.
/// </summary>
public class FailureTextTests
{
    private const string Definition = """
        {"slug":"local-assistant","name":"Local","version":{"instructions":"Hi.","host_tool_contract":[],"ui":{}}}
        """;

    private const string Secret = "Herr Mustermann, IBAN DE02120300000000202051";

    private static readonly UiStrings English = UiStrings.For(new CultureInfo("en"));
    private static readonly UiStrings German = UiStrings.For(new CultureInfo("de"));

    private static async Task<(AgentChatViewModel Chat, OpenAiFake Endpoint)> Standalone(Func<FakeRequest, HttpResponseMessage?> chatAnswer)
    {
        var endpoint = new OpenAiFake { Intercept = r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) ? chatAnswer(r) : null };
        var broker = new ApprovalBroker();
        var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "m", Dialect = EndpointDialect.Ollama, Handler = endpoint })
            .UseLocalProfile(AgentDefinition.FromJson(Definition))
            .UseSessionStore(new MemorySessionStore())
            .UseApprovalStore(new MemoryApprovalStore())
            .UseApprovals(broker)
            .Build();
        var chat = new AgentChatViewModel(agent, broker, InlineDispatcher.Instance,
            new AgentChatOptions { RenderInterval = TimeSpan.Zero, AutomaticLanguage = new CultureInfo("en") });
        await chat.InitializeAsync();
        return (chat, endpoint);
    }

    private static HttpResponseMessage Stream(string data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("data: " + data + "\n\n", Encoding.UTF8, "text/event-stream"),
    };

    [Fact]
    public async Task An_endpoints_error_with_the_models_raw_arguments_shows_only_the_status()
    {
        var (chat, _) = await Standalone(_ => OpenAiFake.Error(500,
            new { error = $"error parsing tool call: raw='{{\"note\":\"{Secret}\"}}', err=invalid character" }));

        await chat.SendAsync("Write the note.");

        var turn = Assert.Single(chat.Turns);
        Assert.Equal((TurnState.Failed, "The AI server could not answer (error 500). Try again."), (turn.State, turn.ErrorMessage));
        Assert.DoesNotContain("Mustermann", turn.ErrorMessage);
        Assert.Equal("http_500", turn.ErrorCode);
    }

    [Fact]
    public async Task An_error_inside_the_endpoints_stream_says_the_answer_broke_off_and_not_what_the_endpoint_said()
    {
        var (chat, _) = await Standalone(_ => Stream($"{{\"error\":\"error parsing tool call: raw='{Secret}'\"}}"));

        await chat.SendAsync("Write the note.");

        var turn = Assert.Single(chat.Turns);
        Assert.Equal("The answer broke off. Try again.", turn.ErrorMessage);
        Assert.DoesNotContain("Mustermann", turn.ErrorMessage);
    }

    [Fact]
    public async Task A_request_too_long_for_the_model_says_so_in_the_panels_words()
    {
        var (chat, _) = await Standalone(_ => OpenAiFake.Error(400,
            new { error = new { message = $"This model's maximum context length is 4096 tokens. {Secret}", type = "invalid_request_error", code = "context_length_exceeded" } }));

        await chat.SendAsync("A long question.");

        Assert.Equal(English.FailureTooLong, Assert.Single(chat.Turns).ErrorMessage);
    }

    [Fact]
    public async Task A_turn_answered_404_says_the_model_may_be_gone_or_the_address_wrong()
    {
        var (chat, _) = await Standalone(_ => OpenAiFake.Error(404,
            new { error = new { message = $"Qwen3 8B was deprecated on Oct 9, 2026. {Secret}", code = 404 } }));

        await chat.SendAsync("Hello.");

        Assert.Equal(English.FailureChatNotFound, Assert.Single(chat.Turns).ErrorMessage);
        // only for a turn: elsewhere, and for a 405, the line stays "not compatible"
        var notFound = new EndpointNotCompatibleException(HttpStatusCode.NotFound, "x");
        Assert.Equal(English.WizardProblem(EndpointProblem.NotCompatible), English.FailureText(notFound));
        Assert.Equal(English.WizardProblem(EndpointProblem.NotCompatible),
            English.FailureText(new EndpointNotCompatibleException(HttpStatusCode.MethodNotAllowed, "x"), turn: true));
        var german = UiStrings.For(System.Globalization.CultureInfo.GetCultureInfo("de"));
        Assert.Equal(german.FailureChatNotFound, german.FailureText(notFound, turn: true));
        Assert.StartsWith("Der Server hat den Chat mit 404 beantwortet.", german.FailureChatNotFound);
    }

    [Fact]
    public void Each_kind_has_its_sentence_and_an_apps_own_exception_never_shows_its_message()
    {
        Assert.Equal(English.FailureGeneric, English.FailureText(new InvalidOperationException(@"C:\Users\someone\Offer for Mustermann.docx is locked")));
        Assert.Equal(English.FailureGeneric, English.FailureText(null));
        Assert.Equal(English.WizardProblem(EndpointProblem.KeyRejected), English.FailureText(new EndpointKeyRejectedException(HttpStatusCode.Unauthorized, "x")));
        Assert.Equal(English.WizardProblem(EndpointProblem.Unreachable), English.FailureText(new FadenstackUnreachableException("x")));
        Assert.Equal(English.WizardSignInEnded, English.FailureText(new FadenstackSignInRequiredException("x")));
        Assert.Equal(English.FailureTooLong, English.FailureText(new EndpointContextLengthException(HttpStatusCode.BadRequest, "x")));
        // wrapped by an app: the SDK's error inside still decides
        Assert.Equal(English.WizardProblem(EndpointProblem.ModelNotFound),
            English.FailureText(new InvalidOperationException("wrapper", new EndpointModelNotFoundException(HttpStatusCode.NotFound, "x"))));
        Assert.Equal(German.FailureGeneric, German.FailureText(new IOException("x")));
        Assert.Equal("Etwas ist schiefgelaufen. Versuchen Sie es erneut.", German.FailureGeneric);
    }

    [Fact]
    public void A_servers_refusal_keeps_the_servers_words_and_a_picture_refusal_gets_the_panels_sentence()
    {
        var off = new FadenstackApiException(HttpStatusCode.Forbidden, "Your organisation turned this agent off.", ErrorCodes.AgentDisabled);
        var budget = new FadenstackRateLimitedException((HttpStatusCode)429, "Your monthly budget is used up until 1 December.", "budget_exceeded", null);
        var pictures = new FadenstackApiException(HttpStatusCode.Forbidden, "server text", ErrorCodes.PiiPicturesRefused);

        Assert.Equal("Your organisation turned this agent off.", English.FailureText(off));
        Assert.Equal("Your monthly budget is used up until 1 December.", English.FailureText(budget)); // the server's 429 keeps its words
        Assert.Equal(English.PicturesRefusedUnchecked, English.FailureText(pictures));
        Assert.Equal(PictureRefusal.NotChecked, pictures.PictureRefusal);
        Assert.StartsWith("Bilder werden nicht auf personenbezogene Daten geprüft, und Ihre Organisation", German.FailureText(pictures));
    }

    [Fact]
    public void The_unchecked_pictures_note_has_its_one_named_and_several_forms()
    {
        Assert.Equal("Pictures are not checked for personal data, so the picture went to the model as it is.", English.PicturesUnchecked(1));
        Assert.Equal("Pictures are not checked for personal data, so Plan.png went to the model as it is.", English.PicturesUnchecked(1, "Plan.png"));
        Assert.Equal("Pictures are not checked for personal data, so 3 pictures went to the model as they are.", English.PicturesUnchecked(3, "Plan.png"));
    }
}
