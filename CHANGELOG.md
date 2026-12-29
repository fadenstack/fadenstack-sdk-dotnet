# Changelog

All notable changes to the Fadenstack .NET SDK. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and the packages follow [Semantic Versioning](https://semver.org/): before 1.0, a minor version may break the API, and
this file says where it does.

## [0.3.7.1] - 2026-12-29

### Fixed

- An answered approval card could fold into the wrong tool line. That line showed another call's decision, and the
  card was hidden. Cards waiting for an answer were never hidden or folded.
- An opened tool line now keeps what its card showed. That is the badge for a destructive or unclassified tool, its
  local MCP server, and a server tool's arguments. New: `ToolCallPart.SourceLine`, `DangerLabel`,
  `ArgumentsNote`.
- Steering: a waiting message takes only the attachments its `BeforeSend` adds. Chips the person adds meanwhile stay
  in the composer for the next message.
- Steering: when the host sends a message from `AfterSend` or `AfterCommand`, waiting messages now stay and go after
  it. Before, they were dropped with their chips and skills, and nothing said so.
- The skill `chat-sources` tells the model to link only the address a source gave, and none with a key, token,
  password or signature. This is guidance, not a check in code.
- With Core 0.7.5, every turn ended as "tool denied", with a notice about client tools its rules took out. Now the
  notice shows once per session, and the turn completes. Those tools stay refused.

## [0.3.7] - 2026-12-29

### New

- **Steering.** A message written during a turn now waits. Enter sends it after the current step: the turn ends
  there, and the message goes next.
- Instead of Enter, the person can send a waiting message when the answer is finished, or stop the turn and send it
  at once. A plain Stop puts waiting messages back into the composer.
- New API: `ChatSession.RequestYield()` and `YieldRequested`, `AgentResult.Yielded`, and `ended_by` `"yield"` at the
  turn end. In `AgentChatViewModel`: `SubmitCommand`, `SteerCommand`, `QueueCommand`, `StopAndSendCommand`,
  `RemovePendingCommand`, `CanSteer`, `Pending`, `HasPending`. New types `PendingMessageViewModel` and `PendingKind`.
  Also `ServerCertificate.SharesNameWithStoredAuthority`.
- **In the Avalonia and WPF skins, answered approval cards fold into their tool's line.** It shows the answer in the
  card's own words, such as "Allowed" or "Denied". Cards that still wait stay full.
- For hosts: a folded card stays in the turn's parts, marked `IsFolded`. `ToolCallPart` gains `Approval`, `Decision`,
  `HasDecision`, `IsDecisionRefused`, `WhyAsked`, `Target`, `DeclinedReasonText` and `AccessibleName`. The Avalonia
  skin adds `FoldedCards.Hide` on the parts list.
- **Keep attached (Avalonia, WPF).** A person can now keep chips, to collect several items for one message. Set
  `IsPinnable = true` on an implicit chip. While it is included, a "+" calls
  `AgentChatViewModel.PinAttachmentAsync(chip)`.
- `AttachmentViewModel.Id` is the item's key. Keeping an item twice adds nothing, and the live chip is not sent beside
  its kept copy. New: `Update(title, subtitle, id)`, `PinAttachmentCommand`, `IsPinning`, `IsPinned`, `OffersPin`.
- **If the server takes SDK tool proposals, the app manifest also proposes the SDK's own tools.** It
  sends their definitions and classes only. Only the server's class counts.
- New API: `AppManifest.SdkTools`, `ManifestSdkTool`, `SdkToolFeatures.Declare` and `SdkToolLimits`. The profile
  gains `AgentProfile.SdkTools` with `ProfileSdkTool`. The SDK never proposes `run_skill_script` or a name the app
  already uses.
- **Sources card (Avalonia, WPF).** Sources with web addresses show as one card. Each row opens its page, under the same
  rule as links in answers. Hosts: `Citation.Address`, `Citation.Chunk`, `CitationsPart.Rows`, `HasSites`, `SiteCount`.
- The skill `chat-sources` in `Fadenstack.Skills` teaches a model to cite so the answer and the Sources card agree.
  `skills.AddChatCardSkills()` adds it. A message asking for sources (English, German, French, Spanish) brings it into
  that turn.

### Fixed

- In `Fadenstack.Mcp` 0.3.6 on Linux and macOS, every re-read of the MCP server list threw an `ArgumentException`.
  Re-reading works again. A failed re-read on the host's file-watcher timer no longer ends the process.
- Certificate checks now use the intermediate certificates the server sends to reach the CA the app trusts for the
  server.
- **A stored CA named like the server's issuer, with another key, no longer blocks the wizard.** It warns that someone
  may pose as the server. Only the server's own certificate can then be trusted. A changed certificate needs
  trusting again.
- Writes without a body (`DeleteAsync`, `RevokeGrantAsync`, `PauseGrantAsync`, `ResumeGrantAsync`) could be sent up
  to 4 times on a reused connection. Now they are sent once.
- A Stop during a tool step no longer asks the model once more.
- In the Avalonia skin, the edges of the chat's pill buttons now meet WCAG 2.2 AA contrast. So does red danger text on
  a tool line's badge in Dark.

## [0.3.6] - 2026-12-26

### New

- **Trust this server.** For an unknown authority's certificate, the connection wizard can offer to trust it, for that
  server only and while it is in date. It needs `IServerCertificateTrust` and `IServerCertificateStore`. See
  [Connecting an agent](docs/connecting.md#a-servers-certificate).
- **Machine policy `acceptCertificates`.** `forbidden` removes that offer, and an authority trusted earlier is not used.
  Default `allowed`, but `forbidden` where the policy names a `server`.
- **Deletions that can be undone may run without asking.** With `AgentBuilder.KeepDestructiveApprovals()`, a person
  may let the app's own deleting tools run unasked, only for calls that `AgentTool.Undoable` says can be undone.
  Standalone only. See [Approvals](docs/approvals.md#deletions-that-can-be-undone).
- A rate limit's notice (429) now has `NoticePart.Code`, the server's or the endpoint's own code, and
  `NoticePart.Outcome`.

### Fixed

- A policy file in a folder this user may not open no longer counts as no policy. It now counts as unreadable, so the
  policy forbids.
- After Stop, the next request keeps the question and the text so far. The stopped turn's tool calls and results stay
  out.
- **On Linux and macOS, only root's policy file counts.** A file that root does not own, or whose folders are not
  root's, is now ignored. `Load`'s `ignored` says why.
- Low, Medium and High thinking on vLLM, SGLang and llama.cpp now also send `reasoning_effort`, for models that read it,
  such as gpt-oss.

## [0.3.5] - 2026-12-24

### Security fixes

- **Sending while a chat opens (affects `Fadenstack.UI` 0.2.0 to 0.3.4).** A message sent while an earlier chat
  was opening could go out in that chat. The host's checks had run for the chat on screen. Now nothing is sent until
  the chat picked last is shown. Update; your app needs no change.
- **A sign-in's folder on the device (affects `Fadenstack.Client` 0.3.0-rc.2 to 0.3.4).** The SDK now chooses each
  sign-in's device folder from its server and its exact user id. This fixes three security flaws. An advisory with
  details follows. Update now. Apps without the .NET panel: see New.
- **Slow text handling on crafted input (affects `Fadenstack.Provenance` 0.3.0-rc.1 to 0.3.4).** Patterns in the
  Markdown reader took up to 4 seconds on 50 KB. This hit table rows and heading ends. The reader text of HTML and
  Markdown took 99 seconds on 400,000 characters. All of these now run in one pass. Update.
- **Characters that hide text could reach the AI (affects `Fadenstack.Agents` 0.2.0-rc.1 to 0.3.4).** The list for
  fenced content now covers variation selectors and other such characters. Attachment titles, kinds, sources,
  references and content, and an older tool result's preview, fenced or not, are now cleaned with it. A lone surrogate
  half is removed too. Update.
- **"Stop everything" missed waiting messages (affects `Fadenstack.UI` 0.3.0-rc.3 to 0.3.4).** A message still waiting for a slot
  (`TurnGate`) or for its chat to start went out after the stop. Now "Stop everything" ends it as well, and nothing is
  sent. A slot the app gave is handed back once. Update.
- **Avalonia 12.2.2 (`Fadenstack.UI.Avalonia`).** It fixes how password and key fields work with accessibility
  tools. Update.
- **Apps with their own Avalonia packages: move them to 12.2.2 too.** An app that itself references Avalonia below
  12.2.2 gets a NuGet downgrade error (NU1605) with 0.3.5. For an app that ships `Avalonia.Desktop`, 12.2.2 also fixes
  GHSA-x3fw-83fm-ggpp in `Avalonia.Win32` (Windows, Low).

### New

- Each server's data now has its own folders: `users/s.<server key>.<user id>`, keyed by `ServerUrl`, not `ApiUrl`.
- Each person's folder gets `owner.sha256`: the SHA-256 of its id. That is `s.<server key>.<user id>`, or the user id
  in an earlier folder still in use. The own AI uses `standalone`, a further person `standalone:<person>`.
- An earlier folder `users/<user id>` stays in place when all its app records name this server. If they name only other
  servers, it is left untouched, and `FadenstackAgent.EarlierDataOtherAddress` is true.
- Any other earlier folder is set aside unopened as `users/aside.<UTC time>.<id>`, and `EarlierDataSetAside` is true. So
  is a folder that two ids may have shared.
- The .NET panel shows each notice until the person selects OK in that app or the data is gone. Without the panel,
  tell the person, then call `AcknowledgeEarlierDataSetAside()` or `AcknowledgeEarlierDataOtherAddress()`.
- "Remove my data…" lists such data unticked (`MyDataIdentity.IsSetAside`, `MyDataIdentity.Server`) and removes what the
  person ticks.
- An app record now also keeps `gateway`. It counts as this server's when its `server` or `gateway` names it.
  `provenance/policies.json` keeps each server's last marking rule; "Export my data" copies it.
- `AnswerCopy.MediaType`: a file that is not Markdown, such as a table as CSV, is saved as it is and signed by its
  hash.
- `LocalProfileOptions.Person` keeps several own-AI persons of one device apart, each with its own user id and folder
  `users/standalone.<person>/`. Null, the default, is the first person, as before. See [Standalone](docs/standalone.md).
- Also new: `MyDataIdentity.Person`, `AgentPresence.Person`, `LocalAgentDelegateOptions.Person`,
  `LocalProvenanceBackend.For(FadenstackAgent)` and a public `FadenstackPaths.UserFolder(string)`.
- While a chat starts, the WPF and Avalonia panels now show "Starting" beside the disabled Send button, also to screen
  readers. A panel of your own can read `AgentChatViewModel.IsStarting`.

### Fixed

- Answers the SDK reads whole are now limited to 32 MiB. A larger one throws a `FadenstackException`. MCP connections
  over HTTP are not covered.

- "Remove my data" now removes a link in the person's folder without following it.
- An app record's `server` and `gateway` addresses are now kept without a user name, password, query or fragment.
  The export copies the cleaned record, and an earlier record is read cleaned.
- An app on macOS no longer crashes when an accessibility tool reads a live region whose text became empty.
- With a server, content whose signed record cannot be made is now refused, whatever `OnMissing` says. Up to 0.3.4,
  with `record`, the default, it was placed without its signed record or label.
- The refusal covers a tool's write (`PlaceAsync` throws `ProvenanceRefusedException`), a copy, a saved chat
  (`MarkedCopy.Refused`) and a CSV file. Handle it in your app. `OnMissing` still decides the watermark, a carrier and
  the label.
- Marking switched off on the person's server (503 `provenance_off`) lets content go without a signed record, with
  the notice `provenance_off` (`MarkingOff`). So does an own AI whose device cannot sign, with the notice
  `provenance_unsigned` (`Unsigned`).
- A placement call with no agent is now refused.
- A machine policy's `server` that is not an http(s) address is still ignored. Now `standalone`, `mcp`, `skills`
  and `webSearch` are forbidden by default, as with a valid one. From 0.3.0-rc.3 to 0.3.4 they were allowed.

### Known limitations

- An app without `ApiUrl` keeps the person's folder only once an app with `ApiUrl` has started on 0.3.5. Start that app
  first.
- If the server's API address holds a user name or a query, sign out before Remove my data; the kept sign-in is not forgotten otherwise.
- For markup over 1,000,000 UTF-16 code units, the reader text is the markup itself. Its record has no text hash but
  is still signed and can be checked by its content hash.
- An earlier folder used with two servers before 0.3.5 stays with the last server its record names.
- Where ids that differ only in case shared a folder in 0.3.4, the first to start keeps it without notice.
- While you build, Avalonia's build task sends build data to Avalonia. Fadenstack gets none. With only Community
  or trial licences on the machine or in the project, `AVALONIA_TELEMETRY_OPTOUT=1` cannot stop it.
  [What it collects](https://www.nuget.org/packages/Avalonia.BuildServices).

## [0.3.4] - 2026-12-21

0.3.4 fixes thinking levels on Ollama models without them, such as qwen3, and keeps long tool results in their
fence. No breaking change.

Code changed only in `Fadenstack.Client` and `Fadenstack.Agents`. `Fadenstack.Agents.Delegation` packs as
0.3.4-preview.

### Security fixes

None.

### New

- **The check tries the thinking level `low`**, with one token. Its result, `EndpointReport.EffortLevels`, is `true`
  when the server took it, `false` when Ollama refused it, and `null` otherwise. Also new:
  `EndpointDialect.EffortLevels` and `DirectChatClient.EffortLevelsRefused`.

### Fixed

- **Low, Medium and High no longer make chats fail on Ollama models without thinking levels**, such as qwen3.
  They now send no `reasoning_effort`, and a standalone agent offers only Auto and Off.
- **When Ollama refuses a level the model lacks, the SDK sends the request once more without it**, and no level from
  that client after that. Other errors stay errors. Nothing is generated twice.
- **With thinking Off, qwen3:4b on Ollama no longer puts its reasoning into the answer.** The check marks it
  `ThinksWhenOff`, and Off sends no field. The Off item says "This model thinks even when Off."
- **As a hardening, a Brave search follows no redirect**, so the person's Brave key is not sent on to another address.
  No such redirect is known. A `WebSearchOptions.Handler` that follows redirects itself still follows them.
- **The SBOM follows no named standard.** Earlier release notes should not have named one. It lists each package's
  own files, not the packages it depends on.
- **A fenced tool result now stays inside its fence when cut, previewed or read with `read_result`.** The SDK's cut
  note follows outside it.

### Known limitations

- The own-AI wizard's notice (`UiStrings.WizardOwnNotice`, which names Fadenstack) and its line
  `UiStrings.WizardOwnBindingVersion` ("The German text is the binding version.") still speak for the maker of the
  app. An app made by someone else overrides them.
- **A machine policy's `server` that is not an http(s) address is ignored, with a warning** (`docs/machine-policy.md`).
  Then `standalone`, `mcp`, `skills` and `webSearch` are `allowed`, unless the policy sets them. Check
  `policy.Warnings` after loading a policy.

Report a vulnerability to security@fadenstack.com, never in a public issue. Help: <https://fadenstack.com/support/>
(German: <https://fadenstack.com/de/support/>).

## [0.3.3] - 2026-12-13

0.3.2 with security fixes in the .NET packages it depends on. No API, data field or default changes.
`Fadenstack.Agents.Delegation` packs as 0.3.3-preview.

### Security fixes

- **Fixed .NET packages.** With 0.3.2, an app could get two .NET packages with known denial-of-service flaws, directly or
  through other packages. 0.3.3 requires the fixed versions, 10.0.16 or later:
  - `System.Text.Json`: crafted JSON could use too much processor time
    ([CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)) or too much memory
    ([CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89)).
  - `Microsoft.Bcl.Cryptography`, which `Fadenstack.Provenance` brings: crafted input could use too much processor time
    (CVE-2026-128145).

  The flaws are in versions 10.0.0 to 10.0.15 and in 11.0.0 of these packages. If your app asks for 11.0.0 itself,
  change that to 11.0.1 or later. We know of no exploitation.
- **Update the .NET runtime too.** An app on .NET 10 also needs runtime 10.0.16 or later, and an app on .NET 11 needs
  11.0.1 or later. A self-contained app carries its own runtime, so rebuild it with the fixed one.

### New

None.

### Fixed

- **The standalone page says who allows local MCP servers and skills.** Without a server, `LocalProfileOptions` decides.
  The definition's `local_mcp_mode` and `local_skills_mode` have no effect there. The behaviour is unchanged.
  [Standalone mode](docs/standalone.md)

### Known limitations

- The own-AI wizard's notice (`UiStrings.WizardOwnNotice`, which names Fadenstack) and its line
  `UiStrings.WizardOwnBindingVersion` ("The German text is the binding version.") still speak for the maker of the
  app. An app made by someone else overrides them.

Report a vulnerability to security@fadenstack.com, never in a public issue. Help: <https://fadenstack.com/support/>
(German: <https://fadenstack.com/de/support/>).

## [0.3.2] - 2026-12-07

0.3.1 with two fixes. No API, data field or default changes. `Fadenstack.Agents.Delegation` packs as 0.3.2-preview.

### Security fixes

None.

### New

None.

### Fixed

- **Content whose marks could not be made is refused under `on_missing: refuse`** (`Fadenstack.Provenance`). Under
  `on_missing: refuse`, content is now refused (`written: false`, "not placed: refused") when every marker of a needed
  layer fails to prepare, instead of being placed unmarked. Your insert is not called. `PlaceAsync` throws a
  `ProvenanceRefusedException` ("Not written: this agent only places content it can mark as AI-generated, and here it
  could not be marked."), the transcript gets a `provenance.refused` entry and the user a `provenance_refused` notice,
  as for every refusal. The record is signed by then, so the placement is reported to the server as not written
  (`Written = false`, `Failure` `ProvenanceRefusedException`) with every layer `Applied = false`, as a failed insert
  is; the exception's `Placement` has `Refused` set and carries the record. A layer counts only when all its markers
  threw in `PrepareAsync`; the server's record does not count. With the default `record` nothing changes: the content
  is placed and the layer is reported missing. The TypeScript SDK 0.3.2 and the Python SDK do the same.
  [Provenance](docs/provenance.md)
- **The own-AI wizard no longer states a limit of liability** (`Fadenstack.UI`, so the WPF and Avalonia panels).
  `UiStrings.WizardOwnLiability` limited the liability of whoever ships the app, which only that app's own terms can
  say. It now reads "Liability follows this app's terms and the applicable law." in English, German, French, Spanish
  and Chinese (Simplified). An app that overrides the string keeps its own text.

### Known limitations

- The own-AI wizard's notice (`UiStrings.WizardOwnNotice`, which names Fadenstack) and its line
  `UiStrings.WizardOwnBindingVersion` ("The German text is the binding version.") still speak for the maker of the
  app. An app made by someone else overrides them.

Report a vulnerability to security@fadenstack.com, never in a public issue. Help: <https://fadenstack.com/support/>
(German: <https://fadenstack.com/de/support/>).

## [0.3.1] - 2026-11-30

### Data fields

Fields added or changed since 0.3.0; no field is removed. A row marked Yes goes to the organisation's server, changes a default, or records what a person did, and a works agreement may need an update.

| Change | Field | Where | Mode | Purpose | Default and who can switch it | Retention | Works agreement? |
|---|---|---|---|---|---|---|---|
| Added | App record `server`: the address the agent's sign-in is kept under (`ApiUrl`, else `ServerUrl`); none for the own AI | `users/<user>/apps/<app>.json` | G | Name the identity by its server in another identity's "Remove my data", and let the app forget that identity's kept sign-in | On, written at each start on a server; no switch | Until the app's or the person's data is removed | No |
| Added | App record `displayNames`: the app's name per language (`en`, `de`, `fr`, `es`, `zh-Hans`; at most 200 characters each) | `users/<user>/apps/<app>.json` | G, S | Name this app in another app's "Your data" in the viewer's language | Set by the app (`AppDescription.DisplayNames`); the person cannot switch it | Until the app's or the person's data is removed | No |
| Changed | "Remove my data" also reaches the device's other identities (`users/<id>/` of the own AI and of earlier server accounts), each only when the person ticks it | The person's folders on this device | G, S | Let the person remove all their data on the device, not only the identity in use | None ticked; the person ticks | Another identity's removal can now end it too | No |
| Added | Hook contexts: `ToolCallContext.ArgumentsSha256`; `ToolApprovalContext` (session and call ids, tool, source, class, `AskedByHook`, `ArgumentsSha256`) and `ToolApprovalResult` (`Outcome`, `Scope`) through `IAgentApprovalHooks` | The app's own hooks, in its process | G, S | Let a hook tie a call to its card and to the record of tool calls | On for an app that registers hooks; the person cannot switch it | The SDK keeps nothing | No while the app keeps nothing; an app that stores the outcome keeps what a person approved or declined, a Yes row of its own |
| Added | Machine policy key `supportEmail` | The policy file IT writes (for example `%ProgramData%\Fadenstack\Office\policy.json`) | G, S | Whom "Report a problem" writes to | Not set; IT by policy (standalone without it: the app's address, then `support@fadenstack.com`) | Until IT changes it | No |
| Added | "Report a problem" mail: the app and its version, the SDK's version, the system, the mode, the agent (name, version, model), the server (governed) or the endpoint's kind (standalone, never its address), the time, an error's code and request id; no chat content, no person or user id | Handed to the person's mail program (`mailto:`) only when they press "Write mail": to the organisation's address (governed), the app's or Fadenstack's (standalone); "Copy details" copies the same text | G, S | Let the person report a failure with what support needs | Nothing leaves unless the person sends the mail; IT sets the address | Per the receiving mailbox | No: the person sends it or not |
| Added | Log events 2092 (the user's log files removed: their count) and 2093 (log files that could not be removed: their count) | SDK log | G, S | Say what "Remove my data" did with the log files | On; the app's logging settings | Per the app's log | No |
| Added | App record `personFolders` and `exportedFolders`: the names of the folders the app keeps for itself in the person's folder, and of those "Export my data" carries (`AgentBuilder.UsePersonFolders`, `AppFolder.InExport`; single names, at most 16) | `users/<user>/apps/<app>.json` | G, S | Let a removal for another identity, or by another app, know the app's own folders | Set by the app; the person cannot switch it | Until the app's or the person's data is removed | No |
| Changed | "Remove my data" also takes the app's own folders in the person's folder (`users/<id>/<name>`, such as the desktop's browser profile with the person's site sign-ins), for the identity in use and each ticked one; the export names them and never carries them; a folder still in use stays and is counted (event 2094) | The person's folders on this device | G, S | Remove what the app keeps for the person when they ask (GDPR Art. 17) | On for an app that declares folders; the person chooses the removal | The folders go with the person's data, which changes the retention of what they hold (the desktop's browser profile) | Yes: the retention of a Yes field changes |
| Changed | What goes to the model: a tool result longer than a quarter of the history budget goes cut, with a footer; past the budget the oldest turns go in a batch and a note at the end of the person's newest message says so (compaction, when the model's window is known) | G: the request to the gateway; S: the request to the person's endpoint | G, S | Keep each request inside the model's window | On when the window is known; no switch | The transcript keeps everything as before; requests carry less | Yes: what reaches the server changes (it holds less, and the note carries no personal data) |
| Changed | An endpoint's error message no longer carries the endpoint's own words (they can echo what was sent); they are in `EndpointMessage`, which the SDK never logs or shows | Exceptions, and so a host's logs | S | Keep what was sent out of logs and screens (ASVS 5.0 V16) | On; no switch | Less goes into a host's logs | No |
| Added | Machine policy key `app`: an app's own keys in IT's policy file (names and meanings chosen by the app, such as the desktop's browser lane and screen reading) | The policy file IT writes | G, S | Let an organisation hold an app's own features in a way the person cannot lift | Not set; IT by policy; fails closed | Until IT changes it | No for the container; an app's key that switches a Yes field is a Yes row of that app's |
| Added | `read_result` calls in the record of tool calls and, governed, in the tool events: the tool's name and the hash of its arguments (never the text of `find`) | The person's record of tool calls on the device; G: the gateway's tool events | G, S | Let the model read an earlier result back instead of answering from memory | On when the model's window is known; no switch | As the record of tool calls | Yes: the record of tool calls it joins |
| Added | Log events 2094 (an app folder that could not be removed: the count), 2095 (a request rebuilt after the model refused it as too long: turn id and round) and 2096 (instructions and tools over 30% of the window: token counts) | SDK log | G, S | Say what a removal and the history budget did | On; the app's logging settings | Per the app's log | No |
| Added | Log events 2097 (a chat stage took read_result out), 2098 (a round asked again after it stopped with nothing: turn id and round), 2031 (a round asked again after it wrote a tool's arguments as text: turn id and round) and 2099 (a round that ended without an answer: turn id, round, finish reason, token counts, whether it was asked again) | SDK log | G, S | Say why an answer was missing | On; the app's logging settings | Per the app's log | No |
| Changed | What goes to the model: when a round after tool results stops with nothing written, it is sent once more with the app's note "write your answer to the person now, from the results above" (one request only; the transcript keeps no trace of it) | G: the request to the gateway; S: the request to the person's endpoint | G, S | An answer instead of "No answer came back" | On; no switch | Not kept | Yes: one more request reaches the server, the note carries no personal data |
| Changed | What goes to the model: when a reply is a tool's arguments written as text, the round is sent once more with that reply and the app's note "your last reply was the arguments for `<tool>` written as text, not a call" (one request only; the reply is not kept as the answer) | G: the request to the gateway; S: the request to the person's endpoint | G, S | An answer or a real call instead of arguments shown as the answer | On; no switch | Not kept | Yes: one more request reaches the server; the note names a tool, no personal data |
| Added | Profile field `builtin_skills.mode` (`allow` or `disable`; absent counts as `allow`), read from the server | The agent's profile | G | Let the organisation turn the app's own skills off | `allow`; the server (core has no admin switch yet), IT by machine policy, the person per skill | Not kept | Yes: it switches what of the app's own skill texts reaches the server; no personal data |
| Added | Machine policy key `builtinSkills` | The policy file IT writes | G, S | Let an organisation hold the app's own skills off | Allowed; IT by policy; fails closed | Until IT changes it | Yes: it switches what of the app's own skill texts reaches the server; no personal data |
| Changed | What goes to the model: with local skills off and built-in skills on, a message that matches one of the app's own skills (or names it with `$slug`) brings that skill's text into the request; before, nothing of the app's skills went with local skills off | G: the request to the gateway; S: the request to the person's endpoint | G, S | Let the app's own skills work where personal skills are off | On; the server's `builtin_skills`, IT's `builtinSkills`, the person's switch per skill | Not kept | Yes: more of the app's own text reaches the server; no personal data |
| Changed | What goes to the model: when the round limit stops a turn, one more request without tools (tool mode Off) and with the app's note asking for a short account of what was done, what failed and what is left | G: the request to the gateway; S: the request to the person's endpoint | G, S | An answer instead of silence at the round limit | On; no switch | The account is kept in the transcript as the turn's answer; the note is not kept | Yes: one more request reaches the server; the note carries no personal data |
| Changed | A failed call's result gets a fixed line when the same tool failed with the same arguments in two or more rounds of the turn ("this call has now failed 2 times with the same arguments ...") | The transcript on the device; G: the request to the gateway; S: the request to the person's endpoint | G, S | Stop the model from repeating a failing call | On; no switch | As the transcript | Yes: a fixed line more reaches the server; no personal data |
| Changed | A delegated task's result: failed at the round limit or the time limit, and a tally counted by the host (actions, failed, declined, and each failure's first line, at most 60 characters) | The calling agent on the device (local pipe); from there its model (G: the caller's gateway) | G, S | Let the caller tell success from failure | On; no switch | As the caller's transcript | Yes: a failure's first line can quote the document (a phrase that was not found) and reaches the caller's model |
| Added | Log events 2032 (a turn reached its round limit and the model is asked for an account: turn id, rounds) and 2033 (a call failed again with the same arguments: turn id, tool name, count) | SDK log | G, S | Say why a turn made one more request, and which tool kept failing | On; the app's logging settings | Per the app's log | No |

### Added

- **Built-in skills have a switch of their own**. The app's bundled skills (`SkillsOptions.Bundled`) no longer follow `local_skills`: they are on unless the profile's new `builtin_skills.mode` is `disable` (absent counts as `allow`, an unknown value as `disable`; `AgentProfile.BuiltinSkills`, `BuiltinSkillsSettings`) or the machine policy's new key `builtinSkills` forbids them (`MachinePolicy.BuiltinSkills`; a policy that cannot be read forbids them; the agent then sets the profile's mode to `disable`). The person's switch per skill counts as before. `SkillsModule` runs when built-in or local skills are on and offers only what is: bundled skills when built-in skills are on, folders and the person's own skills only when local skills are. With built-in skills alone the model gets no `load_skill` or `read_skill_resource` and no list: a message that matches a bundled skill, or a `$slug` the person names, puts the skill's text into the turn, with a header that names no tool. A gateway that holds the skill tools back while `local_skills` is off therefore needs no change. The module acts the same where local skills are allowed but it finds nothing besides the bundled skills (no folder skill, none of the person's; the Office add-in keeps none), and offers the tools again once a skill of the person's is there. `"builtin_skills": null` and `"mode": null` read as absent, that is allow, without an exception. A bundled skill without `faden.yaml` comes only by `$slug` then, and its resource files are not reachable. While built-in skills are off, a bundled skill's name stays the app's: no folder skill takes it, as the TypeScript SDK already did. [Skills](docs/skills.md#where-skills-come-from-and-who-decides), [Machine policy](docs/machine-policy.md#keys). The TypeScript SDK's `builtinSkills`.
- **"Remove my data" also offers this device's other identities**. On a Windows account the person may have used their own AI and one or more servers; each keeps its data apart (`users/<id>/`), and a removal took only the identity in use, so the own AI's chats stayed after a removal while signed in to a server. Both confirmations ("Remove my data…" and "Remove all…") now list the other identities with data of this app (all apps for "Remove all"): "Your own AI", a server by its address, or "An earlier server connection" when no address was recorded (data from before 0.3.1), each with its chats and when it was last used; never a user name or id. **None is ticked**: the device cannot tell whether another identity is the same person, and nothing of it goes without its tick. The confirmation says what stays ("Stays on this device: …"), and the result how many other connections went. API: `FadenstackAgent.MyDataIdentitiesAsync(scope)`, `DeleteMyDataAsync(scope, alsoFor)` (each identity must be one a fresh listing still holds, or nothing is removed), `MyDataIdentity`, `DataDeletion.OtherIdentitiesRemoved`; the app record now keeps the server's address (`apps/<app>.json`, `server`). A host that keeps something per identity (a sign-in per server) learns which identities went through `AgentBuilder.UseHostDataRemoval` (`HostDataRemoval.OtherIdentities`) and forgets their kept sign-ins with `AgentTokenProvider.ForgetAsync(store, server, agent)` for each `MyDataIdentity.Agents` (this app's agents its records name, so a sign-in without a chat goes too; the device's copy only; the server ends a sign-in when it expires). A kept sign-in is keyed by server and agent, not by person: an identity on the server in use is marked `SharesSignInWithCurrent`, and a host skips its sign-ins, or it would sign the person out of the identity in use. The app record keeps the address sign-ins are kept under (`ApiUrl`, else `ServerUrl`). `MyDataSettingsViewModel.OtherIdentities`, `StaysText`; `IMyDataIdentitySource`. WPF and Avalonia show the list; five languages.
- **The approval card in the hooks** (`IAgentApprovalHooks`, [Hooks](docs/interop.md#the-approval-card)): a hook learns which call a card is for. `ApprovalRequestedAsync(ToolApprovalContext)` runs just before the person is asked about a call the hooks saw, `ApprovalDecidedAsync(ToolApprovalResult)` once it is decided, before the tool runs. Both carry the `SessionId` and the `CallId` the hook saw in `BeforeToolCallAsync` (`ToolApprovalContext`: the call's ids, tool, source, class, `AskedByHook` and `ArgumentsSha256`, the hash of the arguments as the card and the record of tool calls have it, which `ToolCallContext` now carries too; no arguments, no target, no reason), and the result its `Outcome` (`ApprovalOutcome`: `Allowed`, `Denied`, `TimedOut`, `Cancelled`) and the `Scope` of an allowed call. A call that asks goes: `BeforeToolCallAsync`, the tool's `Describe`, `ApprovalRequestedAsync`, the approval handler, `ApprovalDecidedAsync`, the tool (only when allowed), `AfterToolCallAsync`; every `ApprovalRequestedAsync` gets exactly one `ApprovalDecidedAsync` (`Cancelled` when the turn stops or the handler fails), and a hook hears how a card ended only if it heard of the card. A call that runs unasked, or that a standing approval or a grant answers, gets neither. They only watch: one that throws is logged (2060) and changes nothing. Additive: `AgentHooks` implements the new interface with methods that do nothing, a hook on `IAgentHooks` alone is not told and works as before, and no existing signature changed. Before this, a tool's `Describe`, which gets the arguments alone, was the only sign that a card was shown, and two chats making the identical call could not be told apart. The TypeScript SDK's `approvalRequested` and `approvalDecided`.
- **"Report a problem".** A sheet over the chat, opened from About and from a failed turn, that says to whom a report goes and shows exactly what the mail will contain. The SDK sends nothing: *Write mail* hands a `mailto:` link to the panel's link hook, *Copy details* copies the same text (profile path masked), *Open the log folder* opens `FadenstackPaths.LogRoot` when the app logs with the file log. The address: the machine policy's new key `supportEmail`; standalone only then `AgentChatOptions.SupportEmail` and `support@fadenstack.com`; a governed agent writes to the organisation's address only (without it: no mail, the organisation's Help link and the copy). One plain address only (`SupportAddress.IsValid`), so a setting cannot add a recipient or a body (OWASP ASVS 5.0 V1). New: `ReportMailBuilder`, `ReportProblemViewModel` (`chat.Report`, `OpenReportCommand`, `TurnViewModel.ReportCommand`), `FadenstackAgent.EndpointDialectName`, `PanelLinkPolicy`, 26 texts in five languages. The skins open the sheet's `mailto:` and the SDK's own log folder for the panel's own links only; links in answers still open web links only. Table of cases shared with the TypeScript SDK: `tests/Fadenstack.UI.Tests/ReportProblem/cases.json`.
- `DiagnosticText.MaskUserPaths(string)` (`Fadenstack.Logging`) for text a person copies out to send, such as the details of an error: it replaces the user's profile folder (`Environment.SpecialFolder.UserProfile`) with `%USERPROFILE%` on Windows and `~` elsewhere. On Windows it ignores the letter case, takes both slash forms and the `\\?\` prefix, and also masks `<drive>:\Users\<same user name>`; another user's path stays as it is.
- **Display names for the app (`AppDescription.DisplayNames`).** Optional, per language (`en`, `de`, `fr`, `es`, `zh-Hans`; unknown keys and blank texts are dropped, the rest trimmed to 200 characters), used only in the panel's texts: About and "Your data" (`AppNames.DisplayName`; `de-AT` counts as `de`, a language without one falls back to `Name`). They are kept in the app's record in the person's folder (`apps/<app>.json`, a new `displayNames` field that an older SDK ignores), so another app lists this one in the viewer's language. The manifest, the records and the record of tool calls keep `Name`. New: `AppNames`, `FadenstackAgent.AppDisplayNames`, `MyDataApp.DisplayNames`, `UiStrings.AppQuoted`.

- **Copy on a test's line in Tools** (`ToolsViewModel.Clipboard`): the line a test leaves on the add or edit sheet and in a server's details ("Not started: an argument holds a character that Windows would run as a command …") has an icon-only Copy button at its end, named and with the tooltip "Copy" in the five languages, and "Copied" below it for a few seconds. What it copies has the user's profile folder masked, as "Copy details" does. The button shows only when the app gives the page its clipboard (`Clipboard = new WpfClipboard()`, or `AvaloniaClipboard`); without one there is none. `ServerSheetViewModel` and `ServerDetailsViewModel` have `CanCopyTest`, `CopyTestCommand` and `CopyStatus`.
- **A place in the chat's header for the host's own controls** (WPF, `ChatView.HeaderToolbar`): after New chat and before the settings, in the chat's colours, as `ComposerToolbar` is at the message box. A host's "Stop everything" (`StopEverythingButton`) goes there instead of on a row of its own. The TypeScript skins' header slot (`headerExtra`, `header-extra`).

- **An app's own folders go with "Remove my data"** (`AgentBuilder.UsePersonFolders(names, beforeRemoval)`). An app names the folders it keeps for itself in a person's folder (`users/<id>/<name>`, such as the desktop's browser profile with the person's site sign-ins): single names of `A-Z a-z 0-9 _ -`, none of the SDK's own folder names, at most 16, kept in the app's record. `DeleteMyDataAsync` with `ThisApp` removes them for the identity in use and each ticked identity as this app's part (a folder another app's record names too stays); `AllApps` takes them with the whole folder. `beforeRemoval` runs before anything is removed, so the app can stop what holds them open; when it throws, nothing is removed. A link is never followed. A folder still in use (Windows) stays alone, is counted (`DataDeletion.PersonFoldersLeft`, log event 2094) and the panel says so in one sentence (`UiStrings.MyDataFoldersInUse`, five languages); the rest of the removal still runs. The export leaves them out and its README names them, unless the app marks a folder of the person's own settings for it (`UsePersonFolders(new[] { new AppFolder("desktop-lanes", InExport: true) })`): that one goes in as its files, each up to 1 MB, never through a link (the desktop's site list; GDPR Art. 15(3), 20). The record keeps `exportedFolders` too. `FadenstackAgent.PersonFolder(name)` gives a declared folder's path for the identity in use, the own AI included. GDPR Art. 17; OWASP ASVS 5.0 V14.
- **Compaction part A: the history budget follows the model's window**. With a known window (`AgentProfile.ContextLength`: core 0.7.2's `context_length` in the profile, or the endpoint check's in standalone mode), a request's history gets one budget, H = min(today's 24,000, (window − reply reserve) × 0.9 − tool definitions) − instructions, so it can only be smaller than before. Each tool result is cut to a quarter of H, with a footer that names its tool and how to read on; past H the oldest whole turns go in one batch to 60% of H, and a note at the end of the person's newest message tells the model so, not to guess and not to say that something was never given ("Note from the app, not from the person"; the transcript keeps the message as written). The note sits there, not in a system line, because a gateway merges every system message into the first for a model whose template takes only one (core's `_system_first`, Qwen 3.5 and later), and a 14B model passed over it at the start (seen in the Nextcloud app); while a drop holds, the previous turn is read again on each new turn. The cut is found by replaying the history from the first turn, so every build lands on the same one and the prompt's start stays the same between two cuts; the newest turn always stays. When the model refuses a request as too long before it said anything (`EndpointContextLengthException`, or `context_length_exceeded` from a server or a stream), the history is built again once at 75% and the session keeps that share; a second refusal ends the turn as before. `ContextTrimmed` (counts only, said when they change, never sent to a server) lets an app tell the person; log events 2095 and 2096. Without a known window, today's rule stays. New: `ContextBudget`, `ContextBuild`, `ContextBuilder.Build(entries, budget)`, `ErrorCodes.ContextLengthExceeded`.
- **`UiStrings.FailureText(Exception)`**: what a person is told about a failure, in the panel's language. One sentence per kind the SDK knows (a key or an origin refused, too many requests, a chat too long for the model, a model or an API not there, a server not reachable or not trusted, a sign-in that ended, the picture refusals), the status alone for another error of the person's own AI, a Fadenstack server's refusal in the server's own words, and a generic sentence for anything else, an app's own exceptions included: the exception's message is never shown (OWASP ASVS 5.0 V16.5.1). The chat's failed turns and error lines use it; a host hook's own exception (before a send or a command, the turn's gate, a context provider) keeps its sentence, as before.
- **`ToolInvocation.ArgumentsSha256`**: the hash of the call's arguments the hooks, the card and the record of tool calls get, taken before a stage changes the arguments, so a host ties what it looked at, what was approved and what runs by one value.
- **Core 0.7.2's pictures with personal-data checks on**: `faden.pii_pictures_unchecked` becomes one line under the answer in the panel's language (one, a named one or several pictures), never the gateway's English, and is passed on to AG-UI clients; the refusal `pii_pictures_refused` is `PictureRefusal.NotChecked` (`ErrorCodes.PiiPicturesRefused`) with its own sentence. Five languages.
- **The wizard's own-AI terms say what goes to the time-stamp service** (`WizardOwnTimestamp`, under the data-flow line): a hash of each record to DigiCert's service, or to the one the machine policy's `timestamping` names (its host only, `WizardOwnTimestampOther`); no line when the policy switches time-stamps off or the app does not time-stamp (`WizardOptions.TimeStamps`). Five languages, German binding.
- **A failed MCP server's reason in the panel's language** (`McpServerStatus.Failure`, `LocalServerInfo.Failure`: no answer in time, program not found, sign-in refused, address not reachable, kept stopping, stopped, other), taken from the error and what caused it. A German panel no longer reads "Startet nicht: The MCP server …"; `Detail` keeps the module's English for "Copy details".
- **The machine policy holds an app's own keys** (`app`: an organisation holds the desktop's browser lane and screen reading off in a way the person cannot lift). The policy file gets an `app` object whose keys the app defines and reads with `MachinePolicy.AppAccess(key)` (allowed, forbidden, or null when not set) or `AppValue(key)`. The SDK checks only their form (names of 1 to 64 of `A-Z a-z 0-9 _ . -`, at most 64 keys, 16 KB a value) and fails closed: a value it does not know, one too large, a key given twice, and every key of a file that cannot be read or whose `app` is not an object or holds more than 64 keys count as forbidden, so a mistake beside a lock never lifts it. `App.Keys` lists the names the file gives, for the app to report one it does not know. It holds against the person's settings, a server's empty tool list and no server, as every key of the file does (`MachinePolicy.AppClosed`).
- **Compaction part B: earlier results as a preview with their id, and `read_result`**. With the model's window known, the agent offers the SDK's `read_result` tool (a reserved name; core 0.7.2 takes it as the SDK's own read tool). Once a turn has ended, each of its results longer than 8,000 characters goes in later requests as an 800-character preview with its id, except the three newest results, which stay whole (Anthropic's context editing, Deep Agents' preview); the previews are fixed at the turn's end, so the prompt's start stays the same. The cut footer and the note for dropped turns point to `read_result`, and say to use `find` for a page, a heading or a term rather than a guessed offset; when the result marks its parts with one word ("[Page 1]", "[Page 2]"), they name the marks. It reads an earlier result of this conversation by its call's id, with an offset and a length (6,000 by default, 16,000 at most; the answer says which marks its slice spans) or `find` (up to three passages; a part's mark, such as "[Page 10]" (also "page 10" without the brackets, in any case), gets that part whole); without an id, `find` searches the whole conversation, the dropped turns included. It reads only the transcript of the session the call belongs to, and only what the history itself may carry: never another conversation, a host command's result or a refused turn (OWASP ASVS 5.0 V8). `ContextTrimmed.ResultsStubbed` counts the previews. For a JSON result, the preview shows the first characters of its longest text, by its field's name ("It is JSON; its "text" text begins: ..."), not the wrapper (in the Nextcloud app, a file's preview showed only its id, name and grant). Previews and the read-back texts start only once a request of the session carried `read_result` past every chat stage to the transport (in the Nextcloud app, with the tool taken out by an app's stage, a 14B model answered one file's question from another's preview); until then, and after a stage takes it out, the history is part A's, with results whole or cut.
- **About names who makes Fadenstack and links its Impressum.** Below the SDK and the server it says "Fadenstack is a product of Emagin8 UG (haftungsbeschränkt)" (`AboutInfo.PublisherText`, `AboutInfo.Publisher`), whatever app or agent the panel shows, and its last link is *Impressum*, the legal notice on fadenstack.com (`AboutLinks.Impressum`, `AboutLinks.AboutImpressum`; `ref` and `v` like the other links), two steps from the panel (DDG § 5). Five languages; the link takes the website footer's word (Impressum, Mentions légales, Aviso legal, 法律声明). *Copy details* copies what it did. A host that reads About's links by position finds one more at the end. WPF and Avalonia show both. The TypeScript SDK's `publisher` and `FADENSTACK_IMPRESSUM`.
- **A screen reader calls the AI notice a note.** In WPF and Avalonia the notice under the message field is a `NoticeText`, whose UI Automation peer gives the localized control type "note" (`UiStrings.NoticeRole`, five languages), as a browser does for the TypeScript panel's `role="note"` (AI Act Art. 50(5)). Its control type stays Text, its name the notice, its automation id `AiNotice` (now in Avalonia too); it stays the message field's help text.
### Changed

- **An honest end at the round limit** (a Word assistant's task stopped after 16 rounds and was reported as completed, with no text). When `UseMaxRounds` stops a turn, the model is asked once more, without tools and in the Off mode, for a short account of what it did, what worked, what failed and what is left (`[Note from the app, not from the person: ...]`, sent with that request only); a call it makes then is never run, and an empty account adds no notice of its own. The turn ends with the account as its text and the `round_limit` notice; its outcome is unchanged. `DelegationHost` reports a task the round limit or `TaskTimeout` ended as failed, with a tally it counts itself, never the model ("Stopped after 16 rounds of tool calls without an answer; 19 actions, 11 failed (String parameter too long ×10, not in the document ×2)."), followed by the agent's account; a task with failed or declined calls is completed with "(Counted by the agent's app: ...)" after its answer, and without an answer it has failed. `delegate` hands the caller's model "did not finish the task (failed)" for those, not "(The agent gave no text.)". Log event 2032. [Agent](docs/agent.md#reasoning-rounds-and-history), [Delegation](docs/delegation.md).
- **A guard against the same failing call** (a model sent the identical failing call up to seven times). From the second round in which the same tool failed with the same arguments in a turn, the call's result ends with "[Note from the app: this call has now failed 2 times with the same arguments. Change the arguments or the approach; do not send it again unchanged.]". Other arguments count apart, the same call twice in one round counts once (the model had not seen the first failure), and the count starts again with each turn. Log event 2033.
- **`Fadenstack.Agents.Delegation` uses A2A 1.0.0-preview5-fs.2**, the Fadenstack fork with upstream's v1.0.0-preview4 release and main up to 1.0.0-preview5 merged into its netstandard2.0 build: the server refuses an inbound message whose role is not the user's (#608; the SDK's local pipe sends only user messages), and the client checks JSON-RPC response ids (#619) and records stream errors (#621), which the pipe delegation does not use. No API the SDK uses changed. On the fadenstack GitHub Packages feed, as before.
- **A refusal by the organisation's rule says "Not sent", not "Something went wrong"**. A message the organisation's rule refuses (a 403 `pii_pictures_refused` today) shows the turn as "Not sent" with the server's reason, without "Report a problem" and without "Try again": it is no fault, and the same message would be refused again. A real failure keeps "Something went wrong". `TurnViewModel.IsRefused` and `ErrorTitle`; the Avalonia skin's error banner takes `ErrorTitle`. No new words: the existing "Not sent".
- **Picture support is read again when a picture meets "does not see pictures"** (a panel started during a gateway restart kept the message for the whole chat). The panel now asks the agent's profile as it is, not as it was when the panel started, and a refused picture makes the agent read its profile again at once (at most every 30 seconds); when the model now sees pictures, the message goes and the picture can be added.
- **A tool call written as text is no answer** (gpt-oss in Ollama wrote find_files' arguments as its reply, and the person saw them as the answer). A reply whose whole text is one JSON object that fits one offered tool's parameters (all its required ones, no others), or a call's envelope (`{"name": "<tool>", "arguments": {...}}`), is held back while it streams and not kept as the answer; the round is asked once more with that reply and the note "[Note from the app, not from the person: your last reply was the arguments for `<tool>` written as text, not a call. To use the tool, call it; to answer, write your answer for the person.]" ("a tool" when two tools fit). A second time gives the `empty_answer` notice with category `text_call`. A reply that begins with `{` and is no such call is shown whole when it ends. The SDK never runs such text as a call. Log event 2031. (`TextCalls`)
- **The approval card of a tool that reaches outside says what goes out and what comes in**. The old sentence, "What it is given leaves your organisation: it goes to another site.", was wrong for a read such as the browser lane's, which sends nothing new. Following the tool's class would make it wrong for a web search instead, whose query does leave. So one sentence for every open-world tool: "It works with another site: what it sends there leaves your organisation, and what comes back enters this chat." (German: "Es arbeitet mit einer anderen Website: Was es dorthin sendet, verlässt Ihre Organisation, und was zurückkommt, gelangt in diesen Chat."), in all five languages. The badge stays "Goes outside".
- **A round that stops with nothing after tool results is asked once more** (gpt-oss in Ollama stopped after a tool result though it had room). Only after tool results, only when the round ended with a normal stop and nothing of an answer came (no text, no tool call), the same request goes once more with a user-role note at its end: "[Note from the app, not from the person: write your answer to the person now, from the results above.]" (Cline's and Roo's nudge). If that comes back empty too, the person sees the notice as before. A round that used up its length, a refusal and the turn's first round are not asked again. Log event 2098 says so; event 2099 gives an empty round's finish reason and token counts (counts only).
- **A model that reasons anyway gets the reasoning reserve.** The answer's reserve in the history budget is 8,192 tokens, not 4,096, also when the endpoint check found that the model reasons even when told not to (`AgentProfile.ThinksWhenOff`, from `EndpointReport.ThinksWhenOff` in standalone mode; gpt-oss, for one), not only when the person set a reasoning effort. It only makes the history budget smaller.
- **The Tools page's bar in one row**. The search box, then the places (in this app, on this computer, on your server when governed) as icon-only toggles with their counts (tooltip and name carry the words: "In this app · 12"), then the policy as a shield with its tooltip. The Scan and Add buttons at the top are gone: the dashed add area (Add a server, Scan this computer, Import) is the home view, at the end of the list when there are servers. While a place or a search narrows the list, a back arrow ("Show all", five languages) returns to the home view. `ToolsViewModel.IsFiltered`, `ShowAllCommand`, `ShowsAddArea` and each place's pressed state are new; `ShowsScanButton` and `ShowsAddButton` are gone (a host that bound them binds `ShowsAddArea`). WPF and Avalonia; TypeScript the same.
- **A calmer chat header, as popular chat apps have it**. The tool mode's selector ("Ask") moves from the header to the composer's bottom row, after the host's own buttons; the thinking selector to just left of Send. The header keeps the avatar, the title, a new slot for the host's small mark right after the title (`ChatView.TitleBadge`; Office's "Standalone" chip goes there as an icon, so its row above the chat goes), the history, a new chat, the host's controls (`HeaderToolbar`, "Stop everything" always shown) and the settings. In a narrow pane the title gives way first, then the mode's label, then the thinking's (`GiveWayRow`); nothing is pushed out. Both menus open above their buttons. Avalonia: the badge slot, and the thinking selector left of Send (its mode was already in the composer). TypeScript: the same (`titleExtra`, `title-extra`).
- **The connection wizard's first page is centred**: the title, the line and the choices as a column up to 420 px wide. The form pages (address, endpoint, model, sign-in code) and longer texts stay left-aligned. WPF (`Wizard.Welcome`), Avalonia (`welcome`); TypeScript the same (`fdn-wizard-welcome`).
- The WPF chat names the tool mode once: the line under the message box ("Ask · Asks before anything that changes something.") is gone. The mode button (in the composer's bottom row) says it; its tooltip, and now its help text for screen readers, say what the mode means (and a limit the server sets), and its name is "Tools in this chat", as in the Avalonia skin. The TypeScript skins never had the line.
- The WPF `StopEverythingButton` shows the line that says what it did below the button, not beside it: over what follows, like a menu, its end edge under the button's, inside the panel. In a narrow header it no longer squeezes the title or adds a line to the header's height. A `ChatView` now draws its header over the conversation, so the line shows there. The button itself is an icon button like the chat header's (no border, the red stop icon), so in a header it keeps the header's height. The TypeScript control does both since 0.3.1-rc.1.
- The WPF chat's header gives way in a set order when the pane is narrow: first the title (trimmed, with an ellipsis), then the tool mode's label ("Nachfr…"); its buttons are never pushed out. Before, in German at about 300 px the settings were cut off at the right edge, and a control in the header lost what hung below it.
- The WPF chat's greeting (the agent, its name, its text and the suggestions) scrolls in a short pane: it starts at the top, so the agent and its name stay in sight, and every suggestion can still be reached, with the keyboard too. While it fits it stays centred. Before, a pane shorter than the greeting cut it at both ends, the agent first.
- **Behaviour change: a hook's `ToolHookVerdict.Ask` now always asks.** It makes the call a rule of its own in every tool mode: the person is asked about this very call, the card carries the hook's reason and offers allow once and deny only (`ApprovalRequest.RequiredByRule` is set; `CanAllowForSession`, `CanAllowAlways` and `GrantDurations` are not offered), and nothing standing answers it: no earlier "allow for this chat", no "always", no grant for a time, a stretch of work or Bypass. In a delegated task the caller gets `DelegationApprovalRequest.AsksEveryTime`, so its "for this task" does not answer it either. Without an approval handler (headless) the call is declined. Before, the Ask counted only where the policy would have run the call unasked; where the policy itself asked (Ask mode, a destructive or unclassified call, an open-world call below Auto, a contract's `approval: ask`), it was "asked as before", so a standing approval or a grant could let the call run without a card, and the card showed the SDK's reason. **Who is affected:** apps with a hook that returns `Ask` for calls the policy already asks about. Their people now see a card for each such call, also inside a grant and after "for this chat", and a headless host has such calls declined where a standing approval or a grant used to run them. The transcript's `approval.decision` entry of such a call says `rule: true` and scope `once`. A hook's `Deny`, a hook that goes on, and the floor (`ApprovalFloor`) are unchanged; nothing changes on the wire. OWASP ASVS 5.0 V8.
- The content-logging setting's text now says how long what was written stays: "What was written stays in the app's logs for up to {0} days." (the longest `MaxAge` among the `FadenstackFileLoggerProvider` objects alive in the process, in whole days; 14 by default) or, when there is none, "What was written stays in the app's logs until the app deletes it." In English, German, French, Spanish and Simplified Chinese (`UiStrings.ContentLoggingIntro` and the new `ContentLoggingIntroDays`; `FadenstackFileLoggerProvider.RetentionDays` for a host that shows the sentence itself). The TypeScript SDK says the second sentence only.
- "Remove my data" now takes the app's own log files too. `DeleteMyDataAsync` asks every `FadenstackFileLoggerProvider` alive in the process to delete its files (`<app>-*.log` and the numbered parts): what was queued is dropped, the open file is closed, and logging goes on in a new file. With `DataScope.AllApps` every other file in the user's log folder, and the per-user folders below it, goes too. A file another process holds open goes where the OS allows it and is otherwise counted as left (log event 2093). `DataDeletion.LogFilesRemoved` and `LogFilesLeft` count the files. The report of the removal (events 2092 and 2093) reaches the app's other loggers but not these files, so it starts none again; what the app logs after the removal (its sign-out, its quit) starts a new file. Visible to a host: right after the removal there is no log file until the app logs again, so a test that read the report from the new file finds none. A host that removes its own logs through `UseHostData` (the desktop's `desktop-*.log`) can drop that removal, but one that wants no log file left once it quits after a removal still removes what it wrote afterwards; Office (`office-<app>-*.log`) needs nothing more. OWASP ASVS 5.0 V14.
- The connection wizard's key help (`WizardKeyHelp`), its removal text (`WizardRemoveBody`) and the web-search key line (`WebSearchKeptStore`), in English, German, French, Spanish and Simplified Chinese, no longer say "this computer's key store", which is not true of every host. They now say: "The key is kept encrypted on this device, never in the settings or a log.", "Its key is deleted from this device." and "The key is kept encrypted on this device and is never shown again." A host's own `IEndpointKeyStore` must meet the first sentence, or the host replaces the text (`docs/connecting.md`).
- The app's name in the panel's texts is quoted, so that any name reads correctly in all five languages. About says `Runs in the app "Chrome extension" 1.3.0` (`UiStrings.AboutApp(name, version)`: only the name quoted, the version after it; German `Läuft in der App „Chrome extension“ 1.3.0`, French `Fonctionne dans l'application « Chrome extension » 1.3.0`, Spanish `Funciona en la aplicación «Chrome extension» 1.3.0`, Chinese `运行于应用“Chrome extension” 1.3.0`), and the lists of the other apps that share the data in "Your data" (`MyDataConfirmThisAppShared`, the lines under `MyDataConfirmAll`, `MyDataRemovedKept`) quote each name with the language's quotation marks (`UiStrings.AppQuoted`). .NET's confirmations do not name this app ("this app"), and keep that wording. `Name` stays in the manifest, the records and the record of tool calls.

- **Behaviour change: an endpoint's error message no longer carries the endpoint's own words**. An endpoint's error text can echo what was sent (Ollama's "error parsing tool call: raw='{…}'" carries the model's arguments), and an exception's message reaches logs and screens. `EndpointTransport`'s errors and an error inside an endpoint's stream now say only the SDK's sentence, the status and the endpoint's code when that is a plain token (`A-Za-z0-9_.:-`, at most 64 characters); the endpoint's words are in the new `FadenstackException.EndpointMessage` (cut to 300 characters, control characters removed), which the SDK never logs or shows, and `FromEndpoint` marks an error as the own AI's. A host that showed or parsed an endpoint's message reads `EndpointMessage`, or shows `UiStrings.FailureText`. The gateway's messages stay as they were. OWASP ASVS 5.0 V16.2.
- **The model hears that a No covers one call**: after a No on a card it is told "The person declined this call of 'x' and it was not run. Do not retry this call unless the person asks for it." (LangChain's form), and the person's reason after it, as before. "The user declined to run 'x'." read as "the tool is off" and ended the task.
### Fixed

- **"Remove my data" names an app that does not describe itself by its agent's name, not its id** (in the Office pane: "desktop-assistant", "console-assistant"). An app without an app description is recorded with its agent's name from the profile, in every language, so its own panel and every other app's list show that name; an app that describes itself keeps its own name, and the id stays the last fallback.
- **The footer's "Fadenstack" link is reached with Tab** (WPF; WCAG 2.1.1): it took Invoke but Tab passed it by.
- **A server id that starts with `governed:` no longer shares the governed `standalone` person's data**. A server user id that is literally `governed:standalone` got the folder (.NET) or the store names (TS) of a governed person named `standalone`. An id that already starts with the marker now gets it once more (`governed:governed:standalone`, folder `users/governed.governed_standalone/`). Every other id keeps its folder and stores.
- **Time stamps on .NET Framework.** A token from DigiCert's time-stamping server was refused on .NET Framework (the Office add-ins), so no record on the person's own AI got its time stamp (they stayed on the device's clock, queued). DigiCert sends a cross-signed copy of Trusted Root G4 (issued by DigiCert Assured ID Root CA) with its tokens; .NET Framework built the chain through it to that older root, and the check wanted the chain to end at the pinned G4 itself. The check now anchors on the pinned root's subject and public key wherever the chain reaches it, on every runtime (only the root's own private key makes a certificate with its key). Found in Word; a test with DigiCert's real certificates runs on net48 and net10.0.
- A WPF view with a theme of its own (`StopEverythingButton`, the skill, tools and settings views) placed directly in a `ChatView` slot (`HeaderToolbar`, `ComposerToolbar`, `SettingsContent`) kept its old colours when the app switched both themes: the view replaced the first of its colour dictionaries, which was by then the chat's. It now replaces its own.
- The "Personal data protected" notice names each kind in the panel's language and without a plural to get wrong: "85 values kept from the model: location (38), person (21), IP address (4)" (German "Ort (38), Person (21), IP-Adresse (4)"). It used to show the detector's keys in lower case and in English in every language ("38 location, 4 ip address"). New in `UiStrings`: `PiiType(string)` (the texts `PiiType_<TYPE>` for the 41 types the server's PII check knows, in all five languages; a host adds its own the same way), `PiiItem` and `PiiListSeparator`; a type without a text shows as its key in lower case, as before.
- A model endpoint at `http://localhost` with a key now connects when the server listens on `127.0.0.1` only (or on `::1` only). The SDK used to connect to the first address the name resolved to, which on Windows is `::1`. It now tries each address in order until one connects, and every address still has to be this computer (OWASP ASVS 5.0 V12).
- A redirect to a relative address on the same server (`Location: /v1/models`) is followed on Linux and macOS too. There the SDK read it as `file:///v1/models` and refused it as another origin. A relative `Location` is now resolved against the request's address on every OS, and `//other.example/x` still counts as another origin (OWASP ASVS 5.0 V12).

### Security

- On Linux and macOS the SDK's file log (`FadenstackFileLoggerProvider`) creates its files with mode 0600, as the secret files are (on .NET 8 with `UnixCreateMode`, on .NET Standard created and then made 0600 before the first write; a file an earlier SDK left with the umask's mode is tightened before it is written). A file that cannot be made owner-only is not written: its entries are dropped and counted (`Dropped`, and a line in the log once a file can be written), never thrown at the caller. The log folder's mode is now checked after the chmod, and a folder that stays wider than 0700 gets one warning entry. Before, the files got the umask's mode (usually 0644) and a failed chmod went unnoticed. OWASP ASVS 5.0 V14.2 (data at rest).
- The CSV export of the record of tool calls now puts a cell with a semicolon in quotes, and puts a leading apostrophe before `=`, `+`, `-`, `@`, tab or carriage return not only at the start of a cell but also after a `;` or `,` inside it. Excel in a German, French or Spanish locale splits a double-clicked CSV at `;`, so text after one could start a cell with `=` and run as a formula. OWASP ASVS 5.0 V1 (output encoding, 1.2.10).
- A governed server that names a user `standalone` (in any letter case) no longer gets the folder of the person's own AI, `users/standalone/`, with its chats, keys and skills, and can no longer make "Remove my data" delete it. Such a user's folder is now `users/governed.standalone/`; the standalone folder does not move, and no other user's folder changes. OWASP ASVS 5.0 V8 (data protection: separation of one person's data from another's).
- The provenance records kept on the device (`users/standalone/provenance/records/`) are read back with a check: a record's id must be a GUID before it becomes part of a file path, and a record with any other id (for example `../x` planted in a file) is skipped and logged as event 4010, without the id. Before, a changed file could make the SDK write a record outside the records folder when it stamped a waiting record. OWASP ASVS 5.0 V5 (file handling) and V1 (injection prevention).
- **A local MCP server over stdio starts as the file that was checked, and Windows no longer reads its arguments as a shell line.**
  The MCP C# SDK's stdio transport runs every command through `cmd.exe /c` on Windows, so an argument such as `a&calc` to a
  `.cmd` or `.bat` server could start a second program, past the machine policy's `mcp` list and the program pin, and a `node.cmd` in the server's working
  folder could run while the pin hashed the one on `PATH`. Now (OWASP ASVS 5.0 V1 injection, V13 configuration):
  - the command is resolved once, to an absolute file (`PATH`, and `PATHEXT` on Windows; a bare name is never looked up in the
    working folder), and that file is what starts; the policy, the pin and the process all use that one result. A command that
    is not found is not started;
  - a Windows `.exe` starts directly, without a shell, with a properly quoted command line; Linux and macOS never used a shell
    and now also start the resolved absolute path;
  - a `.cmd` or `.bat` starts through the system's `cmd.exe /d /s /c`, and only when no argument holds `& | < > ^ % ! " ( )` or a
    control character. Otherwise it is not started: the status is `NotAllowed` with `McpServerStatus.StartRefusal`
    (`McpStartRefusal.ShellCharacter`), log event 3012 (label and kind, never an argument), and the Tools view says so in
    English, German, French, Spanish and Simplified Chinese. `NotAllowed` with `StartRefusal` set (on `McpServerStatus` and on
    `McpTestResult`) is this rule, not the policy: an app with its own Tools page checks `StartRefusal` first;
  - the machine policy's `mcp` list now judges the file that will start (`LocalMcpServer.ResolvedProgram`): an item names its
    full path or its file name; an item that names the typed command without the extension `PATHEXT` adds no longer matches.
- A time-stamp token now counts only when its certificate chains to a root the SDK carries (DigiCert Trusted Root G4, the same certificate as in the TypeScript SDK) or to one in `TimestampRoots`. Before, any root in the computer's own certificate store was enough, so a root added to that store could vouch for a forged time-stamp. An organisation's own time-stamp server (the machine policy's `timestamping`) has to name its root in `TimestampRoots`, as in the TypeScript SDK (OWASP ASVS 5.0 V11, V13).
- On .NET Framework, the delegation client now checks that the pipe's server runs as the current user before it sends anything, as it already did on .NET 8. It reads the server's process from the connected pipe, then that process's owner, and compares it with the current user; a different owner or a failed check refuses the connection. Before, another local user could take the pipe's name for the moment it is re-created and receive the launch's secret (OWASP ASVS 5.0 V8).
- A local MCP server that starts through `cmd.exe` (a `.cmd` or `.bat`, such as `npx.cmd`) no longer finds its own bare commands in its working folder first: `npx.cmd` falls back to a bare `node`, which `cmd.exe` looked for in the current folder before `PATH`, so a `node.exe` planted in the server's working folder would run. The server's environment now carries `NoDefaultCurrentDirectoryInExePath=1`, unless the host or the machine set it (OWASP ASVS 5.0 V1, V13).

### Known issues

- **Two identities can share one person folder** (since 0.3.0; a fix with a move of the existing folders is planned after 8 December 2026). A person's folder (`users/<name>`) is named from the user id made safe for a folder name, and that is not one-to-one: ids that differ only in letter case share one on Windows and macOS, and `.`, `:` and the other characters a folder name cannot hold become `_` (`j.doe` and `j_doe`). Two such identities signed in on one OS account see each other's chats, keys, skills and settings on that computer, and "Remove my data" and "Export my data" take both. It needs an identity provider whose ids differ only that way: core's own sign-in uses UUIDs, and separate OS accounts are never affected. Give such people separate OS accounts.

## [0.3.0] - 2026-11-18

### Data fields

Fields added or changed since 0.2.x; no field is removed. A row marked Yes goes to the organisation's server, changes a default, or records what a person did, and a works agreement may need an update.

| Change | Field | Where | Mode | Purpose | Default and who can switch it | Retention | Works agreement? |
|---|---|---|---|---|---|---|---|
| Added | Manifest block `device`: `os`, `app_version`, `plugins[name, version, sha256]`, `mcp_programs[name, program, sha256]` | Sent to the organisation's server, `PUT /v1/agents/{agent}/manifest` | G | Tell the server the OS, the app version, the app's plugins and the local MCP programs (file name and hash only) | On with the manifest; `UseEventReporting(false)` stops it; `plugins` only if the app calls `DescribePlugins`; the person cannot switch it | Per the server's retention: Not determined | Yes |
| Added | Log event 2018 (an entry left out of `device`: kind and reason) | SDK log | G | Say which entry did not fit the server's limits | On; the app's logging settings | Per the app's log | No |
| Added | Events `tool.executed` and `approval.decided`, field `arguments_sha256` | Sent to the organisation's server, `POST .../events` | G | Identify the call's arguments by hash, without the arguments | Only where the profile lists `client_events.arguments_sha256`; the server's choice; the person cannot switch it | Per the server's event retention | Yes |
| Added | Approval answer, field `arguments_sha256` (a call the gateway holds) | Sent to the organisation's server, `POST .../approvals/{approvalId}` | G | Identify the held call's arguments by hash | Only where the profile lists `client_events.arguments_sha256`; the server's choice; the person cannot switch it | Per the server's event retention | Yes |
| Added | Record of tool calls: `seq`, `time`, `kind`, `app`, `agent`, `chat`, `turn`, `tool`, `class`, `source`, `server`, `decision`, `scope`, `outcome`, `arguments_sha256`, `prev`, `hash`, `seal` | `users/<user>/audit/audit.jsonl`, with `audit-seal.key`, `audit-anchor.json`, `audit-head.json`, `audit.lock`; export `audit/tool-calls.csv` | G, S | Tamper-evident record for the person of what tools did; no prompt, answer, arguments or result | On for every agent; the app may replace it (`UseAuditLog`); the person cannot switch it off | 180 days; IT sets 30 to 3650 with `auditRetentionDays`; the person deletes it with their data | Yes |
| Changed | Prompts, answers, tool arguments and results in hooks and in OpenTelemetry spans (`UseHookContent`, `EnableSensitiveData`) | The app's hooks and OpenTelemetry exporter | G, S | Content reaches hooks and spans only while content logging is on | Was: on whenever the app offered it. Now: off; the person switches it on for 15 minutes to 24 hours; IT can forbid it with `contentLogging` | Ends by itself, not kept across restarts; where the app sends the content: Not determined | Yes |
| Added | Log events 2083 and 2084 (content logging switched on or off, minutes, end time; no content) | SDK log | G, S | Show when content logging ran | On; the app's logging settings | Per the app's log | No |
| Added | Mark on copy: `data-ai-generated="<record id>"` and `title` on the copied HTML | The copied HTML on the clipboard; the plain text is unchanged | G, S | Mark AI-generated content the person copies (AI Act Art. 50(2)) | On with the provenance module; policy `refuse` blocks a copy that cannot be marked; the person cannot switch it | Stays in the copied content | No |
| Added | Provenance record and placement report for tool `copy`, sink `clipboard` (hashes, media type, edit kind; never the text) | Sent to the organisation's server, `POST /v1/agents/{agent}/provenance/records` and `.../placements` | G | Sign and report each copy | On with the mark on copy; set by the server's provenance policy; the person cannot switch it | Per the server's retention: Not determined | Yes |
| Added | Provenance record for each copy, signed on the device | `users/standalone/provenance/records/<record id>.json`, `provenance/placements.jsonl` | S | Same record without a server; key in `keys/provenance-signing.key` | On with the mark on copy; the person cannot switch it | Records: no limit; placements: rotate at 1 MiB, three old files kept | No |
| Added | Time-stamp request for a device-signed record (the signature's hash only) | Sent to `http://timestamp.digicert.com`, or the organisation's own time-stamp server | S | Prove when the record was made (RFC 3161) | On; IT sets `timestamping` to `on`, `off` or its own server; the person cannot switch it | Per the time-stamp server: Not determined | No |
| Added | The person's chats, kept on the device | `users/standalone/sessions/<agent>/<session id>.jsonl` | S | Chat history without a server | On; the person deletes chats or all data | Default 90 days and 50 chats; see the next row | No |
| Added | Old-chats setting: `autoDelete`, `maxAgeDays` (1 to 3650), `maxSessions` (1 to 10000) | `users/standalone/preferences/retention.json` | S | Let the person choose when old chats go | On, 90 days, 50 chats; the person, or IT with `chatRetention` | Until the person changes it | No |
| Added | Field `endpoint_marking` on each endpoint answer's transcript entry | In the chat file or database above | S | Record what the endpoint says about its text watermark | On; the person cannot switch it | As the chat | No |
| Added | The chat request to the person's own model endpoint, and the endpoint check (`GET <endpoint>/models`); the key as `Authorization: Bearer` | Sent to the endpoint the person set: `POST <endpoint>/chat/completions`; presets name `api.openai.com`, `openrouter.ai`, `api.mistral.ai` and `localhost` ports | S | Answer from the person's own model; no Fadenstack server | Off until the person sets an endpoint; IT limits it with `standalone`, `endpoints`, `plainHttp` | Per the endpoint's operator: Not determined | No |
| Added | Endpoint address and key (`IConnectionStore`, `IEndpointKeyStore`) | Kept by the app, not by the SDK | S | Remember the person's endpoint | The app's; the SDK writes none | Not determined (the app's) | No |
| Added | Web search settings: provider (Brave or SearXNG) and SearXNG address; the Brave key | `users/<user>/preferences/web-search.json`; `users/<user>/keys/web-search-brave.key` (encrypted) | G, S | Offer the `web_search` tool | Off until the person picks a provider; IT limits it with `webSearch`; with a server, the profile's `local_mcp.mode` must be `allow` | Until the person changes or removes it | No |
| Added | Web search request: the query (up to 400 characters); the Brave key as `X-Subscription-Token` | Sent to `https://api.search.brave.com/res/v1/web/search`, or `<SearXNG address>/search` | G, S | Search the web for the model | Asks below Auto; the person picks the provider | Per the provider: Not determined | No |
| Added | Log events 2080 to 2082 (provider, result count, duration, kind of failure; never the query) | SDK log | G, S | Show that a search ran or failed | On; the app's logging settings | Per the app's log | No |
| Added | The person's own skills and the skills turned off | `users/<user>/skills/<skill>/SKILL.md`; `users/<user>/preferences/skills.json` | G, S | Keep the person's skills | On; with a server the profile's `local_skills` decides; IT limits it with `skills` | Until the person deletes a skill | No |
| Added | The person's local MCP servers: program or address, environment values, headers, on or off, trust mark | `users/<user>/mcp/servers.dat` (encrypted); not written without a key store | G, S | Keep the person's MCP servers | The person adds them; IT limits it with `mcp` | Until the person removes a server | No |
| Added | Program pin `ProgramPin` of a program server: `Path`, `Sha256`, `ScriptPath`, `ScriptSha256`, `PinnedAt` | In `servers.dat` | G, S | Do not start a program that changed since it was added | On when a server is added, imported or first started; the person chooses "Use the new program" or removes the server | Until the server is removed | No |
| Added | Audit log events `local_mcp.program_changed`, `local_mcp.program_confirmed`, `local_mcp.program_pinned` (label and state only) | `users/<user>/mcp/audit.jsonl` | G, S | Show pin changes | On; the person cannot switch it | Rotates at 1 MiB; three old files kept | No |
| Added | App record: the app's name, its agents, first and last seen | `users/<user>/apps/<app>.json` | G, S | Let "Remove my data" tell this app's data from another app's | On at each agent start; the person cannot switch it | As the app's data | No |
| Added | The person's language (standalone) | `users/standalone/language` | S | Remember the language picked | On; the person | Until the person changes it | No |
| Changed | Folder of chats, "Allow always" and thinking level: from `sessions`, `approvals`, `preferences` in the data folder to `users/<user>/...` (moved once) | `users/<user>/sessions`, `approvals`, `preferences/reasoning.json` | G | One folder per person on a shared OS account | On; no switch | Unchanged | No |

### Added

- **The arguments of a call the gateway holds on the approval card** ([Approvals](docs/approvals.md#the-arguments-of-a-call-the-gateway-holds)). From core 0.7.1 rc22 the event of a held call carries its arguments text; `ApprovalRequest.Arguments` now holds the members of the JSON object when the text is complete. A cut text, or one that is not a JSON object, is one read-only value (`ApprovalRequest.ArgumentsShortened`), and the card says "The arguments are shortened." (`ApprovalPart.ArgumentsNote`; five languages; WPF and Avalonia). An older gateway sends none: the card stays as it was.
- **The console sample shows standalone mode** ([Samples](docs/samples.md)): the endpoint and what the check found, the AI notice, a write tool that asks (with the arguments it is given), `--skills`, `--mcp`, content marking with device-signed records, `/skills`, `/copy`, `/stop` and `/record`. `samples/README.md` says how to run it against Ollama or LM Studio.
- **The mark on copy** ([Content provenance: Copying an answer](docs/provenance.md#copying-an-answer), AI Act Art. 50(2)).
  `FadenstackAgent.MarkCopyAsync(AnswerCopy)` marks what the person copies out of the chat through the provenance module's
  pipeline (the tool `copy`, the sink `clipboard` that carries `html-attribute`, the receipt of the turn): the HTML carries the
  mark, the plain text stays as it is, code and exempt content is recorded as exempt, and with the policy `refuse` a copy that
  cannot be marked is not made (`MarkedCopy.Refused`; the chat says so in five languages). The chat's Copy and a code block's
  Copy use it; an app with its own view of answers calls it itself. `IAnswerCopyMarker` and `AgentBuilder.UseAnswerCopyMarker` are
  the seam (the provenance module sets it), so `Fadenstack.UI` has no reference to the provenance package. `IHtmlClipboard`
  (`SetContent(text, html)`; `IClipboard` is unchanged) is implemented by `WpfClipboard` (the `HTML Format`, CF_HTML, with its
  header and offsets: `ClipboardHtml`) and `AvaloniaClipboard` (`public.html` on macOS, `text/html` on Linux). `MarkdownSerializer`
  (`MarkdownToHtml`, `ToHtml`, `TableToTsv`, `TablesIn`) is the TypeScript SDK's `markdownToHtml` for .NET, tested against the same
  cases. Under each answer a line says "Copied" or why nothing was copied (`TurnViewModel.CopyStatus`) in WPF and Avalonia.
  Behaviour change: a pipe-less table separator (`---`) is `ColumnAlignment.None`, not `Left`, and `![alt](url)` is its alt text
  `[alt]`, never a link.
- **Stop everything and the off-switch** ([Stop everything and the off-switch](docs/stop-everything.md)). `agent.StopAllAsync()` (and
  `FadenstackAgent.StopAllAsync(agents)`) stops every running turn in every open chat, answers a waiting card no, and ends every grant of
  the agent (the server's and the chats' "for this chat" approvals; "always" stays), also offline, and returns a `StopAllResult`.
  `ChatSession.Stop()` stops one chat's turn. `StopEverythingViewModel` and a `StopEverythingButton` in the WPF and Avalonia skins are the
  control for a tray menu or title bar, with no confirmation. A refresh the server refused ends a running turn at once; no tool call of
  it runs after. For core 0.7.1's off-switch: `ErrorCodes.AgentDisabled`, `IsAgentDisabled`, `AgentProfile.Enabled`,
  `FadenstackAgent.TurnedOff` with `TurnedOffChanged` and `CheckAgainAsync()`, and the outcome `ChatOutcome.AgentDisabled`: an agent that
  is off stops its turns and ends its grants, refuses a new turn without a request, and makes no request but its events and manifest.
  The chat panel shows "Your organisation turned this agent off." with "Check again" and a disabled composer. The test gateway has
  `TurnOff()` and `TurnOn()`.
- **A local MCP server's program is pinned** ([Local MCP servers: The program is pinned](docs/local-mcp.md#the-program-is-pinned)). When a program server is added, imported or its command saved, the store keeps the resolved path of the program and its SHA-256 (and of a script among the arguments: `McpServerEntry.ProgramPin`). Before every start the module hashes them again; a changed, moved or missing file does not start (`McpServerState.ProgramChanged`, "The program of {label} changed since you added it.") until the person chooses "Use the new program" in the Tools view (`McpHost.ConfirmNewProgramAsync`, `ILocalToolsCatalog.ConfirmNewProgramAsync`) or removes the server. The audit log records `local_mcp.program_changed`, `local_mcp.program_confirmed` and `local_mcp.program_pinned`. Entries kept before pins are pinned at their next successful start. A package a runner fetches (`npx @scope/server`) cannot be pinned: the Tools view says only the runner is checked. New texts in five languages.
- **What the app reports about the device** ([The agent: What your app reports about the device](docs/agent.md#what-your-app-reports-about-the-device)). The manifest carries a `device` block (`AppManifest.Device`): a short `os`, the app's `app_version`, the plugins the app declares with the new `AgentBuilder.DescribePlugins(...)` and the local MCP programs (label, file name only, pinned hash), cut to the server's limits (`DeviceLimits`); an entry that does not fit is left out and logged (event 2018).
- **Content logging is off until the person switches it on for a time** ([Interop: Content logging](docs/interop.md#content-logging), 8.1).
  `FadenstackAgent.ContentLogging` (`ContentLoggingState`: `IsOn`, `Until`, `Offered`, `CanStart`, `Changed`),
  `StartContentLogging(TimeSpan)` (15 minutes to 24 hours) and `StopContentLogging()`; `ContentLoggingException` when the app did
  not offer it or the policy forbids it; the machine policy key `contentLogging` (`MachinePolicy.ContentLogging`). It ends by
  itself, is not kept across restarts, and each start and stop is logged without content (event ids 2083, 2084).
  - `ContentLoggingSettingsViewModel` (1 hour, 4 hours or 24 hours, Start, Stop, the end time) and the band in the chat
    (`AgentChatViewModel.ContentLogging`, "Content logging is on until 14:30. ...", Stop), in the WPF and Avalonia skins; texts in
    five languages.
- **Your data per app** ([Data on the device: Export and delete](docs/data-on-device.md#export-and-delete)). `DeleteMyDataAsync`
  and `ExportMyDataAsync` take a `DataScope`: `ThisApp` (the default) covers the calling app's chats, "Allow always" and
  thinking levels, and the person's shared data (skills, the MCP list, keys, provenance records, other settings) only when no
  other Fadenstack app on the device uses it; `AllApps` covers everything. `MyDataAppsAsync` lists the apps that use the
  person's data; each agent start records its app in `apps/<app>.json` (names and times, no content). **Behaviour change:**
  `DeleteMyDataAsync()` and `ExportMyDataAsync(stream)` without a scope used to cover every app; pass `DataScope.AllApps` for
  that.
  - **"Your data on this device"**: `MyDataSettingsViewModel` in `Fadenstack.UI` (`MyDataState`: idle, confirm this app, confirm
    all, busy, done, error) with `MyDataSettingsView` in `Fadenstack.UI.Wpf` and `.Avalonia`, and texts in five languages. "Remove
    my data…" asks first and says what goes and what stays, naming the other apps that keep the shared data; "Remove all my
    Fadenstack data on this device…" lists every app it affects; "Export my data…" and "Export all…" follow the same scopes. The
    host picks where an export goes through `IMyDataSaveTarget` (`WpfMyDataSaveTarget`, `AvaloniaMyDataSaveTarget`); the view model
    opens no dialog.
- **The record of tool calls** ([The record of tool calls](docs/audit-log.md)). Every agent keeps a content-free, hash-chained, sealed
  record of what its tools did on the device: one entry per tool call decision and outcome (the tool, its class, who or what let
  it run, the outcome, and `arguments_sha256`), in the person's own folder, encrypted like the approvals, written by every app of
  the person into the same log under an exclusive lock. `agent.VerifyAuditAsync()` finds a changed, deleted, swapped or forged
  entry; `agent.ExportAuditAsync(AuditExportFormat.Csv | Html, stream)` writes it readable; entries older than 180 days go (the
  machine policy's `auditRetentionDays`, 30 to 3650), the last one removed stays in a sealed anchor. `AgentBuilder.UseAuditLog` replaces
  the log (an app whose server keeps the record passes a `MemoryAuditLog`); the record is durable for every agent, and a sealed head (`audit-head.json`)
  makes a cut-off end visible. The
  events `tool.executed` and `approval.decided` carry `arguments_sha256` only where the profile lists
  `client_events.arguments_sha256`; for a call the gateway holds (core rc22) the entry takes the gateway's `argumentsSha256`, or the hash of its `arguments` text. "Your data on this device" shows "Record of tool calls: N entries since `<date>`,
  intact" and exports it as a web page (`IMyDataAuditSource`); the export of the person's data holds it as `audit/tool-calls.csv`;
  it is shared data, removed with "Remove all" or when no other app uses the person's data. Five languages.
- **Old chats are a setting** ([Sessions: Retention](docs/sessions.md#retention)). In standalone mode the person chooses whether old
  chats are deleted automatically, and the limits (days 1 to 3650, chats 1 to 10000; defaults on, 90 days, 50 chats, or the app's
  `UseSessionRetention`); off keeps every chat until the person deletes it. In governed mode the server decides as before (the
  stricter of the app's limits and `local_retention`) and the person has no setting.
  - `FadenstackAgent.ChatRetention` (`ChatRetentionState`: `Control`, `AutoDelete`, `MaxAgeDays`, `MaxSessions`, `CanChange`),
    `SetChatRetentionAsync(ChatRetentionChoice)`; the choice is kept per person in `preferences/retention.json`.
  - The machine policy may fix it: `chatRetention` (`MachinePolicy.ChatRetention`); see [Machine policy](docs/machine-policy.md).
  - Pruning also runs when the agent starts and when the person turns it on or lowers a limit, never on a chat that is open.
  - `ChatRetentionSettingsViewModel` in `Fadenstack.UI`, with `ChatRetentionSettingsView` in `Fadenstack.UI.Wpf` and `.Avalonia`;
    texts in five languages.

- **Standalone mode** ([Standalone mode](docs/standalone.md)): an agent on the person's own OpenAI-compatible model
  endpoint, with no Fadenstack server. `AgentBuilder.UseEndpoint(ModelEndpoint)` or `UseChatClient(IChatClient)`, with
  `UseLocalProfile(AgentDefinition, ownInstructions)`; `Build()` refuses a server and a model together.
  - `AgentDefinition.FromJson`: the agent's definition as an app ships it; an unknown risk asks.
  - `ModelEndpoint`, `EndpointDialect` (OpenAI, Azure OpenAI, Ollama, LM Studio, vLLM, SGLang, llama.cpp, LiteLLM,
    OpenRouter, Mistral), `EndpointPreset`, and `DirectChatClient`, the endpoint as an `IChatClient`.
  - `EndpointCheck` and its serialisable `EndpointReport`: reachable, the key, the models, usage figures, tool calls,
    vision, whether the model thinks although the off switch was sent, the context length, and the text watermark status from a sourced table (`TextWatermark`, `EndpointWatermarkStatus`);
    `FindLocalAsync` looks for local servers only with the person's consent.
  - Typed errors: `EndpointKeyRejectedException`, `EndpointOriginRefusedException`, `EndpointModelNotFoundException`,
    `EndpointContextLengthException`, `EndpointNotCompatibleException`, `EndpointUnreachableException`,
    `ServerCertificateException`, `EndpointPlainHttpRefusedException`.
  - `EndpointMarking` on each endpoint answer (`FadenstackChatOptions.EndpointMarking`).
  - `FadenstackAgent.EndpointUrl`, `AgentContext.ServerClient` and `AgentContext.Connection`, `LocalProfileOptions`.
  - `AgentProfile.LocalSkills` reads the profile's `local_skills` (a Fadenstack server from 0.7.1).
  - `ContextBuilder.Build(entries, reservedTokens)`: room in the history budget for what goes with every request.
- **The agent is a Microsoft Agent Framework `AIAgent`** (`Microsoft.Agents.AI.Abstractions` 1.28): MAF's `RunAsync`,
  `RunStreamingAsync`, sessions (`FadenstackAgentSession`, which serializes only the session's id) and workflows run it as a
  turn of a `ChatSession`. A run needs an approval handler. `Microsoft.Extensions.AI` is 10.11.
- **Records signed on the device** (`Fadenstack.Provenance`): `LocalProvenanceBackend` for an agent without a server
  (chosen by the agent's connection), with `DeviceSigner` (the engine's JWS format, ES256, a key per installation kept by
  the OS key store), RFC 3161 time-stamps (`LocalProvenanceOptions`, `ProvenanceOptions.UseLocalBackend`) and a local
  placement log that rotates. DigiCert by default, with a local backup: every record kept on the device with its token,
  the labelled device clock and a queue that survives a restart when offline (`KeptRecords`, `FlushTimestampQueueAsync`); a
  token counts only when its CMS signature, a time-stamping certificate that chains to a trusted root, and the nonce
  check out (`TimestampRoots` for an organisation's own server).
- **The endpoint's text watermark** (part of D18): never switched off for text people read; `FadenstackChatOptions.Unread`
  for a call nobody reads, where vLLM and SGLang may leave it off (`EndpointDialect.WatermarkSwitchOff`); each answer's
  transcript entry records `endpoint_marking`; `FadenstackAgent.EndpointWatermark`; `EndpointCheck.WatermarkOf` and
  `ServerOf`; the provenance module's watermark layer relies on the endpoint (`endpoint-<server>`) and never claims more.
- **`MachinePolicy`** ([Machine policy](docs/machine-policy.md)): one vocabulary for managed installs (`server`,
  `standalone`, `endpoints`, `plainHttp`, `mcp`, `skills`, `webSearch`, `timestamping`), read fail-closed, enforced by
  `AgentBuilder.UseMachinePolicy` (`MachinePolicyException`), narrowing local MCP and skills with a server too.
- **Typed sign-in errors** (for the connection wizard): `FadenstackUnreachableException`, `ServerCertificateException`,
  `FadenstackPairingPageElsewhereException`, `FadenstackHttpsRequiredException` (an `ArgumentException`),
  `FadenstackBadCredentialsException`; and `PasswordLogin.LoginAsync`, the password sign-in of a server without pairing
  (TypeScript has `loginWithPassword`).
- **The connection wizard's view model** (`Fadenstack.UI.Wizard`, sdk/51 F15, I15 step 2):
  `ConnectionWizardViewModel`, one state machine for "Connect to my organisation" (the address rule, the server check,
  pairing with one approval for all of the app's agents, the password fallback) and "Use my own AI" (the acceptance and
  its record, the local search only with consent, presets and a typed address, plain http to the local network only after
  confirming and never with a key, the key straight into the key store, the check, the model), and for Settings ›
  Connection. The app gives `IConnectionStore`, `IEndpointKeyStore`, its own `IWizardStep`s and its `WizardOptions`; the
  machine policy shapes the choices. `ServerSignIn` and `EndpointChecker` drive the SDK; `ServerCheck.CheckAsync` checks a
  server's `/api/health`; `EndpointCheck.PlaceOfAsync` tells this computer, the local network and the internet apart on the
  resolved address. The skins and the texts follow.
  `WizardOptions.TrustedCaCertificate`: the app's CA reaches every endpoint the wizard checks and builds
  (`ModelEndpoint.TrustedCaCertificate`), as it does the server; the wizard offers no CA trust in its UI.
- `Fadenstack.Agents.Delegation`, for applications: one agent hands a task to another on the same device
  (`DelegationHost`, `LocalAgentDelegate`, the model's `delegate` tool), A2A 1.0 over a local pipe that only the current
  OS user can open. It is not on nuget.org: it is on the fadenstack organisation's GitHub Packages feed with the A2A fork
  it needs (a2aproject/a2a-dotnet issue #197). While A2A is a preview, a stable SDK version has it as a preview
  (0.3.0-preview). See [Delegating to agents](docs/delegation.md).
- `ITokenStoreLock`: a token store lets one holder at a time renew a sign-in. `FileTokenStore` (a lock file, across
  processes) and `MemoryTokenStore` implement it, and `AgentTokenProvider` renews under it.
- `FadenstackClientOptions.StreamIdleTimeout` (5 minutes): a streamed answer that sends nothing at all for that long is
  given up with a `FadenstackException`.
- `AgentTokenProvider` takes an optional `trustedCaCertificate`, for the client it builds when none is given.
- `FileTokenStore`, `FileApprovalStore` and `FileSessionStore` take an optional `logger` for what they cannot read
  (the kind of failure only).
- `ProvenanceTexts`: the words content marks show people, owned by `Fadenstack.Provenance` in English, German, French,
  Spanish and Simplified Chinese.
- `FadenstackAgent.Connection` (`AgentConnection.Governed` or `Standalone`), `FadenstackAgent.ServerClient` (null without
  a server) and `FadenstackAgent.ListServerToolsAsync()` (null on a server that does not list its tools). `Client`
  stays non-null with a server and throws `InvalidOperationException` without one.
- `AboutInfo.Create` with an `AgentConnection`, and `UiStrings.AboutEndpoint`: About names the person's model endpoint
  for an agent without a server.

- **The host's own data in "Remove my data"** (`AgentBuilder.UseHostData`): a callback the removal runs for both scopes,
  after the SDK's own, for what the app keeps itself (an endpoint key store behind `IEndpointKeyStore`); its count goes into
  `DataDeletion.FoldersRemoved`.
- **Pictures are judged by their first bytes** (`PictureData.Check`, `PictureData.TypeOf`): PNG, JPEG, WebP and GIF, as a
  Fadenstack gateway from 0.7.1 does. The gateway's refusals have names (`ErrorCodes.PictureTypeNotAllowed`,
  `PictureMissing`, `EmbedsNotAllowed`; `FadenstackApiException.PictureRefusal`, `PictureRefusalOf`), and the panel says
  them in plain words, in five languages.
- `MyDataSettingsViewModel.RefreshAsync`, which the WPF and Avalonia views call each time the control is shown.
- `StopEverythingViewModel` clears its result line after `DefaultClearAfter` (8 seconds; `clearAfter`, with an
  `IWizardClock`); it is `IDisposable`.
- `EndpointReport.ThinksWhenOff` and `EndpointDialect.ThinksWhenOff`: the model thinks although the off switch was sent;
  `AgentChatViewModel.OffersReasoning`; `IEndpointChecker.CheckAsync` takes `EndpointCheckOptions`.
- **About links to Fadenstack's help and contact page** (`AboutLinks.Support`, `AboutLinks.AboutSupport`,
  `UiStrings.HelpAndContact`): *Help and contact*, `https://fadenstack.com/support/` with `ref` and `v` like About's other
  links, in both skins, both modes and the five languages.

### Changed

- **Behaviour change:** `UseHookContent()` and `AgentOpenTelemetryOptions.EnableSensitiveData` now only mean that the app
  *offers* content logging. Hooks and spans carry prompts, answers, tool arguments and results only while the person has
  switched content logging on (`StartContentLogging`). A development setup calls `StartContentLogging` itself.
- `EndpointCheck` with no model named lists the models and sends nothing to any of them; chat, usage, tool calls and
  pictures stay unknown until a model is named (the wizard checks before the person picks one).
- **Breaking (unlikely to matter):** `find_tool` is the SDK's own name, `AgentTool.ToolSearchName`: `AddTool` and `AddTools`
  refuse an app's tool of that name, and an app's tool source that brings one has it left out (log event 2016). A
  Fadenstack gateway from 0.7.1 takes `find_tool` as read, so the local MCP module's search no longer asks under a server;
  the tools it finds still ask on every call. Only the SDK's own sources bring it.
- **Breaking:** four more tool names are the SDK's own, for its coming tools: `load_skill`, `read_skill_resource`,
  `run_skill_script` (never offered) and `web_search`; all five are in `AgentTool.ReservedNames`. An app's tool of one
  of these names is refused as `find_tool` is (`ArgumentException`); rename it. An app's tool source, or a local MCP
  server, that brings one has it left out (log events 2016 and 3007). A Fadenstack gateway gives these names the class
  of the SDK's tool, so an app's tool under one would be taken for it.
- A tool source's tool that loses its name to the app's own tool or to an earlier source is still left out, and is now
  logged with what won (event 2017). Between two local MCP servers the first one's tool is kept, as before, and the
  other is logged by the servers' labels (event 3008); `find_tool` no longer finds the second one.

- **Open-world calls ask below Auto** (`ToolModes.OpenWorldEnforced` is now true). In `ReadOnly` and `Ask`, a call to a
  tool marked `OpenWorld` (or a local MCP tool with `openWorldHint: true`, or one the gateway marks `openWorld`) asks,
  a read one too; `Auto` and `Bypass` run it. Its card offers *Allow for this chat* at most: *Allow always* and time
  grants are not offered below `Auto`, and an "always" saved before no longer answers it. `ToolModes.Decide` takes
  the mark (`openWorld`); `ToolModes.ConversationOnly` says when the rule applies. What such a tool is given leaves the
  organisation, and injected text can put private data into it.

- **Breaking:** `AgentSession` is now `ChatSession`. The Microsoft Agent Framework has an `AgentSession` of its own, and
  the agent becomes an `AIAgent` in this release; only the name changes.
- **Breaking:** `MarkableContent.Texts`, `ProvenanceOptions.UseTexts` and `HtmlAttributeMarker.Title` take
  `ProvenanceTexts` instead of `UiStrings`. `Fadenstack.Provenance` no longer references `Fadenstack.UI`.
- **Breaking:** a typed answer (`FadenstackTransport.GetAsync<T>` and the other typed calls) that is empty or JSON
  `null` throws a `FadenstackException` naming the route, instead of returning `null`. `bool` still means "no body".
- **Breaking:** the SDK's HTTP handler (`FadenstackTransport.CreateHandler`) follows no redirects. A 3xx answer is a
  `FadenstackApiException` with the code `redirect`, whose message names where it pointed.
- `AgentPairing.WaitAsync`: in a pairing for several agents, a first agent the person did not approve is reported with
  `FadenstackPairingAgentException` (it was "expired"); the first approved other agent is signed in on the way.
- The request timeout (`FadenstackClientOptions.Timeout`) also covers a stream's wait for its headers.
- **Breaking (unlikely to matter):** `ProvenanceOptions.Backend` is null unless the app set one; the module then picks the
  server's or, without a server, the device's backend.
- **Errors are more specific** (each a subclass of what was thrown before, so a `catch` of the old type still works; a
  test that asserts the exact old type sees the new one): no answer from the server is `FadenstackUnreachableException`,
  or `ServerCertificateException` when TLS refused the certificate; a sign-in page on another address is
  `FadenstackPairingPageElsewhereException`; plain http where https is required is `FadenstackHttpsRequiredException`.
- `AgentContext.Client` throws `InvalidOperationException` for an agent without a server (it is unchanged with one);
  `AgentContext.ServerClient` is the way to ask.
- A stream whose data is not JSON breaks off with a `FadenstackStreamException` (code `invalid_stream`) instead of a
  parser's exception. Streamed tool calls without an `index`, or a new call id under an index already used, are kept
  apart instead of merged into one call.

### Removed

- **Breaking:** `UiStrings.AiGenerated` and `UiStrings.AiGeneratedTitle` (now `ProvenanceTexts`).

### Fixed

- **The connection wizard sends nothing to a model the person did not pick.** Before the pick, the check only lists the
  models; one model is taken and checked at once, several go to the pick, and only the picked model is checked. Before, the
  first listed model was probed, on the person's bill, and on Ollama a large model was loaded (live matrix F3).
- **Pictures work through the wizard.** The check of the picked model probes a picture, or reads what `/models` says the
  model takes in (`architecture.input_modalities`, OpenRouter), and an agent on the person's own model whose picture support
  is not known accepts a picture; only a known "no" refuses it (F2).
- **A thinking model is no longer called one that "can only talk".** The tool probe allows 1,024 tokens, and one that ends
  on the length limit without a call reads as not known, not as no tool calls (F9).
- **"Off" for a model that cannot stop thinking** (gpt-oss ignores `reasoning_effort: "none"`): the check notes it, Off
  then sends the model's lowest level, `low`, and the menu says "This model always thinks. Off uses its lowest level." (F10).
  Where the dialect sends no thinking switch (`openai-compatible`, `lm-studio`, Mistral), the thinking menu is not shown (F7).
- **A stop the person chose ends as stopped.** A transport error that arrives after Stop or "Stop everything" (an
  `IOException`, "aborted because of ... an application request") counts as the cancel, in the session, the transports
  and the panel, instead of ending the turn as failed (F6, F11).
- "Your data" reads the record of tool calls each time it is shown, so its line is never stale (F5).
- "Stop everything"'s result line clears itself, so it no longer squeezes a narrow header's title for good.
- A mid-stream error's numeric `code` (OpenRouter sends `502`) is kept as its text (F8).
- The AI notice is also the message field's accessible description, so a screen reader says it when the field gets focus,
  at the first interaction (AI Act Art. 50(5)); before, Narrator reached it only six or seven items after the field.
- The `Fadenstack.UI.Avalonia` package carries `THIRD-PARTY-NOTICES` and the fonts' OFL texts at its root, so an app that
  ships it can pass them on.
- **A local MCP server on 2026-07-28 only attaches when it is slow to start.** The MCP SDK's 5-second probe for that revision
  ran out while `uvx` was still fetching the server, the client took it for an older server, sent `initialize`, and was
  refused. The client now asks once more with 2026-07-28 pinned; 2025-11-25 servers still attach by the SDK's fallback.
  `McpServerStatus.ProtocolVersion` says which revision a server runs on.
- **An approval answer lost on the way is sent once more.** Answering a call the gateway holds now waits 10 seconds for a
  word back, then sends the same answer once more when none came (no answer, the server unreachable, a proxy's 502, 503 or
  504). A Fadenstack gateway from 0.7.1 (`approvals.idempotent`) takes a repeated answer once; an older one answers the
  repeat of a taken answer 404, which now counts as taken. A 409 is never sent again. Before, a lost decline left the call
  waiting until the gateway's own timeout (5 minutes). Log event 2053.
- **A chat no longer loses its own grant to another chat's refresh.** The device's copy of grants took the server's list
  (or a stream's `faden.grants`) as it was when it was asked for; a grant made meanwhile in another chat, a Bypass
  started in parallel, was dropped from the copy, so that chat ran without it and its Stop could not end it at the
  server. The copy now keeps what the server answered this device after the list or snapshot was asked for.
- Two processes that keep the same agent sign-in no longer sign each other out by renewing it at the same time.
- A kept sign-in, stored approvals or a saved chat that cannot be read no longer throws: it counts as nothing kept, and a
  chat line that cannot be read costs only that line.
- Pairing works on macOS and Linux when the server names its sign-in page as a path.
- Where `libc` cannot be loaded, a grant's path check asks the person instead of throwing.
- On .NET Framework, a response without content (a bare 204 from a host's own handler) no longer throws a
  `NullReferenceException`: it reads as an empty body, as on .NET 8.

### Security

- **A machine policy file counts only when it is IT's** (Windows). Every user may create files in `%ProgramData%`, so on a
  shared computer another user could write an app's `policy.json` and redirect or narrow everybody's agent. `MachinePolicy.Load`
  reads the file only when it and its folders up to `%ProgramData%` are owned by SYSTEM, the Administrators or TrustedInstaller
  and nobody else may change them (`PolicyFileTrust`); any other file is ignored as if absent (`Load(path, untrusted, out
  ignored)` says why). OWASP ASVS 5.0 V13.1.
- A local MCP server's parameter schema reaches the model cleaned like its tool description: every `description`,
  `title` and `$comment` text, at any depth, without the characters that hide text, cut at 1,024 characters (OWASP ASVS
  5.0 V1).
- A picture is sent only when its first bytes show a PNG, JPEG, WebP or GIF, with the type the bytes show, not the one its
  data URL claims (OWASP ASVS 5.0 V5); the same check runs for pictures a host attaches itself.
- Releases are built with core's shared supply chain: an SBOM per package (CycloneDX 1.6, BSI TR-03183-2), the OSV scan
  with OpenVEX and CSAF, keyless cosign signatures and GitHub's attestations on the GitHub release; a high-severity finding
  without a VEX statement stops a release before anything is published.
- A model endpoint (standalone mode) is reached under transport rules: https, or plain http only to this computer or, with
  the person's opt-in, the local network; a key over plain http only to this computer, decided by the address (resolved
  once and kept), never the name; no redirect to another origin; limits on what a
  stream may send, so an endpoint cannot exhaust the device's memory (OWASP ASVS 5.0 V12, V13).
- An endpoint cannot speak the gateway's protocol: its named events and its answer's `faden` block are not read, so it
  cannot forge a refusal, an approval or a provenance receipt.
- No request follows a redirect, so a 307 or 308 can no longer send a request's body (chat text, a refresh token, a
  pairing code) to another address (OWASP ASVS 5.0 V12).
- Files that hold secrets are written owner-only (0600) before anything goes into them, replaced atomically, and not
  written at all when the mode cannot be set (OWASP ASVS 5.0 V14).
