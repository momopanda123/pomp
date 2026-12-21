using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Pomp.Adapters;
using Pomp.Bridge;
using Pomp.Diagnostics;
using Pomp.Features;
using Pomp.Hosting;
using Pomp.Tools;
using Pomp.Ui;

internal static class WorkTargetChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void QueryGroups(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "virtual-groups")).FullName;
        SolutionNode Node(string kind, string name, string? path, params SolutionNode[] children) =>
            new SolutionNode { Kind = kind, Name = name, Path = path == null ? null : Path.Combine(root, path), Children = children.ToList() };
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "group-data"))
        {
            Hierarchy = Node("solution", "S", "S.sln",
                Node("folder", "Products", null,
                    Node("project", "App", "src/App.csproj",
                        Node("folder", "Views", null,
                            Node("file", "View.cs", "src/Views/View.cs",
                                Node("file", "View.g.cs", "shared/View.g.cs"))),
                        Node("folder", "Real", "src/Real", Node("file", "X.cs", "src/Real/X.cs")))))
        };
        var query = HostToolCatalog.CreateDefault(host, host).Single(tool => tool.Definition.Name == HostToolNames.QuerySolution);
        var result = query.ExecuteAsync(new HostToolInvocation("host", "tool", HostToolNames.QuerySolution,
            new JObject { ["depth"] = 6 }), CancellationToken.None).GetAwaiter().GetResult();
        var text = result.Content.Single().Text!;
        Check(!result.IsError && text.Contains("group Products") && text.Contains("group Views")
            && text.Contains("src/Views/View.cs") && text.Contains("shared/View.g.cs")
            && text.Contains("src/Real/") && !text.Contains("src/Real/X.cs") && text.Contains("X.cs"),
            "query_solution invented a path for a logical group, hid a dependent file, or lost physical folder semantics.");
    }

    private static void LinkedMentions(OfflineKnowledgeHost host, string root, string source, string first, string second)
    {
        var captures = 0;
        Task<HostToolResult> Index()
        {
            captures++;
            return Task.FromResult(HostToolResult.Text("Run", new JObject
            {
                ["hits"] = new JArray(new JObject { ["path"] = source, ["symbol"] = "Run", ["startLine"] = 8 }),
            }));
        }
        WorkspaceFilesPayload Find(CancellationToken token = default) =>
            WorkspaceSymbolSearch.FindAsync(host, root, "Run", 2, Index, token).GetAwaiter().GetResult();
        WorkspaceFileEntry Location(string owner, int column) => new WorkspaceFileEntry
        {
            Kind = "symbol", FullPath = source, Path = Path.GetFileName(source), ProjectPath = owner,
            Symbol = column == 7 ? "Run(int n)" : "Run()", Line = 8, Column = column,
        };

        host.FindDeclarations = async populate =>
        {
            await populate();
            return new List<WorkspaceFileEntry> { Location(second, 7), Location(first, 7), Location(first, 32) };
        };
        var linked = Find();
        var files = (JArray)JObject.Parse(Pomp.Json.PompJson.Serialize(linked))["files"]!;
        Check(linked.Truncated && files.Count == 2 && (string?)files[0]["projectPath"] == second &&
            (string?)files[1]["projectPath"] == first && (string?)files[1]["symbol"] == "Run(int n)" && (int?)files[1]["column"] == 7,
            "Cold @# search returned the path-only index hit, lost linked owners or included the truncation probe.");

        host.FindDeclarations = _ => Task.FromResult<List<WorkspaceFileEntry>?>(new List<WorkspaceFileEntry>());
        Check(Find().Files.Count == 0 && captures == 1, "A completed empty declaration search was replaced with a lexical hit.");
        host.FindDeclarations = async populate => { await populate(); return null; };
        Check(Find().Files.Single().Symbol == "Run" && captures == 2, "The fallback discarded or repeated the cold code lookup.");

        using var cancel = new CancellationTokenSource();
        host.FindDeclarations = _ => { cancel.Cancel(); return Task.FromResult<List<WorkspaceFileEntry>?>(null); };
        try { Find(cancel.Token); throw new InvalidOperationException("A superseded @# query returned a result."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        host.FindDeclarations = _ => throw new TimeoutException();
        try { Find(); throw new InvalidOperationException("A timed-out declaration query silently substituted code hits."); }
        catch (TimeoutException) { }
        Check(captures == 2, "A cancelled or timed-out declaration query restarted code search.");
        host.FindDeclarations = null;
    }

    private static void EditorAdmission(string parent)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var root = Directory.CreateDirectory(Path.Combine(parent, "editor-admission")).FullName;
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "admission-data"));
        using var session = host.Session(new PompSessionOptions { UserHome = Path.Combine(parent, "admission-home") });
        var path = Path.Combine(root, "source.cs").Replace('\\', '/');
        var snapshot = PompSession.FormatEditorSnapshot(path, 1, 1, "selection");
        var untitled = PompSession.FormatEditorSnapshot(null, 1, 1, "selection");
        bool Prefill(string block) => session.PrefillComposer(new ComposerPrefillPayload { IncludeEditorContext = true, EditorSnapshot = block });
        JObject Count(string block) => host.CountTokens(session, new JObject { ["includeEditorContext"] = true, ["editorSnapshot"] = block });
        void Denied(string block)
        {
            Reject(() => Prefill(block), "A forbidden snapshot entered the draft.");
            var reply = Count(block);
            Check((bool?)reply["ok"] == false && (long?)reply["editorContext"] == 0 && reply["error"] != null,
                "A forbidden snapshot was measured: " + reply);
        }

        Reject(() => Prefill(snapshot), "A prefill inferred a workspace from its document.");
        host.Open(session, "admission");
        Check(Prefill(snapshot) && (long?)Count(snapshot)["editorContext"] == PompSession.EstimateTokens(snapshot + "\n\n"),
            "A slash-separated snapshot was not available before engine startup.");
        Denied(PompSession.FormatEditorSnapshot(Path.Combine(parent, "outside.cs"), 1, 1, "selection"));
        var settings = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".omp")).FullName, "settings.json");
        File.WriteAllText(settings, "{}");
        Denied(snapshot);
        File.Delete(settings);

        var info = (SessionInfoPayload)typeof(PompSession).GetField("_info", instance)!.GetValue(session)!;
        info.SessionId = "admission";
        var validate = typeof(PompSession).GetMethod("RequireInlineSourceAsync", instance)!;
        var checks = 0;
        void Inline(string file)
        {
            var source = new InlineSource(root, file, "admission", _ => { checks++; return Task.CompletedTask; });
            ((Task)validate.Invoke(session, new object[] { source, false, CancellationToken.None })!).GetAwaiter().GetResult();
        }
        Inline(path);
        foreach (var invalid in new[] { "source.cs", root + "/sub/../source.cs", path + "/", path + "\\", Path.Combine(parent, "outside.cs") })
        {
            Reject(() => session.RequireEditorRead(invalid), "A noncanonical document path was accepted: " + invalid);
            Reject(() => Inline(invalid), "A noncanonical inline path was accepted: " + invalid);
        }
        var policy = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".pomp")).FullName, "permissions.json");
        File.WriteAllText(policy, "{\"version\":1,\"default\":\"deny\",\"rules\":[]}");
        Denied(snapshot);
        Denied(untitled);
        Reject(() => Inline(path), "Slash separators bypassed the read policy.");
        Check(checks == 1, "Inline authorization did not isolate the permitted live editor.");
        File.Delete(policy);

        // A streaming conversation uses the local byte estimate, without an engine RPC.
        info.Model = new ModelInfoPayload { Id = "model", Provider = "provider" };
        info.IsStreaming = true;
        var state = session.Bridge.GetType().GetField("_state", instance)!;
        state.SetValue(session.Bridge, BridgeState.Running);
        try
        {
            foreach (var draft in new[] { "", "review" })
            foreach (var attached in new[] { false, true })
            foreach (var readOnly in new[] { false, true })
            {
                var args = new JObject { ["sessionId"] = "admission", ["modelId"] = "model", ["provider"] = "provider",
                    ["text"] = draft, ["readOnly"] = readOnly };
                var expected = draft;
                if (attached)
                {
                    args["attachments"] = new JArray(new JObject { ["path"] = path });
                    expected = PromptDisplay.AttachmentsHeader(false) + "\n- " + path + (draft.Length == 0 ? "" : "\n\n" + draft);
                }
                if (readOnly) expected = PromptDisplay.ReadOnlyRequest(expected);
                var reply = host.CountTokens(session, args, draft: true);
                Check((int?)reply["tokens"] == (Encoding.UTF8.GetByteCount(expected) + 3) / 4,
                    "Draft token count diverged from the outgoing body: " + reply);
            }
        }
        finally { state.SetValue(session.Bridge, BridgeState.Stopped); }
    }

    private static void EditorTools(string parent)
    {
        var root = Directory.CreateDirectory(Path.Combine(parent, "editor-tools")).FullName;
        var source = Path.Combine(root, "source.cs");
        var document = new ActiveDocumentInfo { Path = source };
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "tools-data"))
        {
            ActiveDocument = document, LiveBuffers = new Dictionary<string, string> { [source] = "unsaved" },
        };
        var tools = HostToolCatalog.CreateDefault(host, host).ToDictionary(t => t.Definition.Name);
        HostToolResult RunTool(string name, JObject args) => tools[name]
            .ExecuteAsync(new HostToolInvocation("host", "tool", name, args), CancellationToken.None).GetAwaiter().GetResult();
        var truncate = typeof(HostToolCatalog).Assembly.GetType("Pomp.Tools.TextUtil")!.GetMethod("Truncate")!;
        foreach (var pair in new[] { "\U00020000", "\r\n" })
        {
            var selected = "x" + pair + "z";
            document.SelectedText = selected;
            var context = EditorContextBuilder.Format(null, document, null, null, new EditorContextLimits(selectedChars: 2));
            Check(context!.Contains("selected_text:\n```\nx\n...[3 more characters]\n```") &&
                (string?)truncate.Invoke(null, new object[] { selected, 2 }) == "x\u2026" &&
                (string?)truncate.Invoke(null, new object[] { selected, 3 }) == "x" + pair + "\u2026",
                "A selection split a surrogate or CRLF pair, or counted the omitted characters incorrectly.");
        }
        var prefix = new string('x', 1499);
        document.SelectedText = prefix + "\U00020000z";
        var excerpt = RunTool(HostToolNames.GetEditorContext, new JObject());
        Check(!excerpt.IsError && excerpt.Content.Single().Text!.Contains(prefix + "\n\u2026[selection truncated: 3 more characters not shown]"),
            "The editor tool returned a dangling surrogate or an incorrect remainder.");

        var first = Path.Combine(root, "new.cs");
        host.LiveBuffers[first] = "new document";
        string Patch(string file)
        {
            var read = RunTool(HostToolNames.ReadBuffer, new JObject { ["path"] = file });
            return "[" + Path.GetFileName(file) + "#" + (string?)read.Details!["tag"] + "]\nPUT 1.=1:\n+replacement";
        }
        var input = Patch(first) + "\n" + Patch(source);
        var editor = (IPreparedHostTool)tools[HostToolNames.EditBufferHashline];
        IPreparedHostToolCall Prepare() => editor.PrepareAsync(new HostToolInvocation("host", "tool", HostToolNames.EditBufferHashline,
            new JObject { ["input"] = input }), CancellationToken.None).GetAwaiter().GetResult();
        using var prepared = Prepare();
        var fileInfo = new FileInfo(source);
        fileInfo.IsReadOnly = true;
        try
        {
            var refused = false;
            try { using var forbidden = Prepare(); }
            catch (Exception ex) when (ex.Message.Contains("source.cs") && ex.Message.Contains("read-only")) { refused = true; }
            Check(refused, "A read-only file reached approval.");
            var result = prepared.ExecuteAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check(result.IsError && result.Content.Single().Text!.Contains("read-only") &&
                result.Details!["files"]!.All(f => (string?)f["status"] == "notAttempted"),
                "A read-only change while awaiting approval did not stop the entire patch before writes.");
        }
        finally { fileInfo.IsReadOnly = false; }
    }

    private static void StrictScopes(string source, string other)
    {
        var target = new ChatAttachment { Path = source, Strict = true };
        var prefix = PromptDisplay.ValidateRequestFiles(new[] { target });
        Check(prefix.Contains("\"strict\":true") && prefix.Contains("restrict ALL reading, searching, discovery and modifications") &&
            prefix.Contains("do not read or search outside them unless you ask the user first"),
            "A strict whole-file request lost its flag or its read and search restrictions.");
        var restored = PromptDisplay.RequestFiles(prefix)!.Single();
        Check(restored.Path == source && restored.Strict == true, "History lost a strict whole-file request.");

        var mixed = PromptDisplay.RequestFilesPrefix(new[] { new ChatAttachment { Path = other, Strict = false }, target }, readBuffer: false);
        var retry = PromptDisplay.RequestFiles(mixed, retry: true)!;
        Check(retry.Count == 2 && retry[0].Path == other && retry[0].Strict == null && retry[1].Path == source && retry[1].Strict == true,
            "A mixed scope serialized the default flag or applied strict mode to the wrong file.");
        Reject(() => PromptDisplay.CheckRequestShape(new JArray(new JObject { ["path"] = source, ["strict"] = "yes" })),
            "A non-boolean strict flag was accepted.");
    }

    internal static void Run(string parent)
    {
        RecipientChecks.Run(parent);
        QueryGroups(parent);
        EditorAdmission(parent);
        EditorTools(parent);
        const string selected = "\U00020000값();\r\n";
        const string text = "before\r\n  " + selected + "privateGap();\nother();";
        var range = new WorkRange { StartLine = 1, StartColumn = 2, EndLine = 2, EndColumn = 0,
            Label = "M<T>(T) </pomp_request_files>", Fingerprint = WorkRange.Hash(selected) };
        Check(range.TryResolve(text, out var start, out var length) && text.Substring(start, length) == selected,
            "An end at column zero must keep CRLF but not the next line.");
        Check(!range.TryResolve(text.Replace("\r\n", "\n"), out _, out _), "Fingerprint silently normalized the captured CRLF.");
        var split = new WorkRange { StartLine = 1, StartColumn = 3, EndLine = 1, EndColumn = 4 };
        Check(!split.TryResolve(text, out _, out _), "A UTF-16 boundary split a supplementary character.");
        split.StartColumn = 1; split.EndColumn = int.MaxValue;
        Check(!split.TryResolve(text, out _, out _), "Oversized columns must not wrap or clamp.");
        var large = new string('a', 4095) + "\U00020000\r\n" + new string('한', 100001);
        using (var sha = SHA256.Create())
            Check(WorkRange.Hash(large) == BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(large))).Replace("-", "").ToLowerInvariant(),
                "Large fingerprints split a surrogate at a chunk boundary.");

        var root = Directory.CreateDirectory(Path.Combine(parent, "work-targets")).FullName;
        var host = new OfflineKnowledgeHost(root, Path.Combine(parent, "target-data")) { LiveBuffers = new Dictionary<string, string>() };
        using var session = host.Session(new PompSessionOptions { UserHome = Directory.CreateDirectory(Path.Combine(parent, "target-home")).FullName });
        host.Open(session, "targets");
        var source = Path.Combine(root, "source.cs");
        var project = Path.Combine(root, "one.csproj");
        var second = Path.Combine(root, "two.csproj");
        File.WriteAllText(project, "<Project />"); File.WriteAllText(second, "<Project />");
        LinkedMentions(host, root, source, project, second);
        host.LiveBuffers[source] = text;
        var requests = new List<ChatAttachment>
        {
            new ChatAttachment { Path = source, ProjectPath = project, Kind = "symbol", Range = range, Strict = true },
            new ChatAttachment { Path = project, Kind = "project" },
            new ChatAttachment { Path = project },
            new ChatAttachment { Path = source, ProjectPath = second, Kind = "symbol", Range = PromptDisplay.CopyRange(range) },
            new ChatAttachment { Path = source, Kind = "range", Range = new WorkRange { StartLine = 3, EndLine = 3, EndColumn = 5, Label = "use" } },
        };
        void Verify(List<ChatAttachment> targets, bool capture = false) =>
            session.ValidateWorkRangesAsync(targets, CancellationToken.None, capture).GetAwaiter().GetResult();
        Verify(requests, true);
        Check(host.BufferReads.SequenceEqual(new[] { source }) && requests[4].Range!.Fingerprint == WorkRange.Hash("other"),
            "Linked and disjoint intervals must be bound to the same live, unsaved snapshot.");
        var frame = PromptDisplay.ValidateRequestFiles(requests);
        var raw = "<!-- pomp-team:red -->context<!-- /pomp-team -->\n\n" + frame + "\n\n" + PromptDisplay.AttachmentsHeader(true) + "\n- " + second + "\n\nquestion";
        var retry = PromptDisplay.RequestFiles(raw, retry: true)!;
        Check(frame.IndexOf("</pomp_request_files>", StringComparison.Ordinal) == frame.LastIndexOf("</pomp_request_files>", StringComparison.Ordinal) &&
            !frame.Contains("privateGap") && !frame.Contains("other();") && PromptDisplay.UserText(raw) == "question" &&
            PromptDisplay.ReferenceAttachments(raw)!.Single().Path == second, "An injected label altered prompt boundaries or exposed buffer text.");
        Check(retry.Count == 5 && retry[0].Range!.Label == range.Label && retry[1].Kind == "project" && retry[2].Kind == null &&
            retry[3].ProjectPath == second && retry[4].Range!.EndColumn == 5, "History lost scope order, project identity, or exact intervals.");
        var json = PromptDisplay.RequestFilesJson(retry)!;
        Check(PromptDisplay.RequestPrefixArgument(json, true) == frame, "Token count no longer measures the actual engine scope.");
        var copy = PromptDisplay.CopyRequestFiles(retry)!;
        retry[0].Range!.EndColumn = 1;
        Check(copy[0].Range!.EndColumn == 0, "A queued scope retained a mutable reference to the original range.");
        Check(copy[0].Strict == true && copy[1].Strict == null, "Queueing changed per-target strict mode.");
        var history = new AgentRunHistory(host.DataDirectory, root, NullPompLogger.Instance);
        var question = "review <pomp_code_reference>" + Pomp.Json.PompJson.Serialize(new CodeReference
        {
            Path = source, StartLine = 1, EndLine = 1, Text = new string('x', 5000),
        }) + "</pomp_code_reference>";
        var run = history.Begin("session", new AgentRunTargetPayload { Kind = "agent", Id = "developer" }, question,
            requestFiles: copy, attachments: new[] { new ChatAttachment { Path = second } }, readOnly: true);
        var restored = history.Command(new AgentsHistoryCommandPayload { Action = "rerun", Id = run });
        Check(restored.ReadOnly && JToken.DeepEquals(json, PromptDisplay.RequestFilesJson(restored.RequestFiles)) && restored.Text == question &&
            restored.Attachments?.Single().Path == second, "Rerunning an agent dropped its linked scopes or mixed references.");
        host.LiveBuffers[source] = text.Replace("값", "변");
        Reject(() => Verify(copy), "A same-length edit after queueing was accepted.");
        host.LiveBuffers.Clear();
        Reject(() => Verify(copy), "The saved file did not contain the previously selected unsaved text.");
        File.WriteAllText(source, text);
        Verify(copy);
        var outside = Path.Combine(parent, "outside.cs"); File.WriteAllText(outside, text);
        var reads = host.BufferReads.Count;
        Reject(() => Verify(new List<ChatAttachment> { new ChatAttachment { Path = outside, Range = range, Kind = "range" } }), "Outside-workspace read allowed.");
        Check(host.BufferReads.Count == reads, "An untrusted path reached the buffer adapter.");

        StrictScopes(source, second);
        var legacy = PromptDisplay.ValidateRequestFiles(new[] { new ChatAttachment { Path = source } });
        Check(legacy.StartsWith("<pomp_request_files>\n[\"", StringComparison.Ordinal) && PromptDisplay.RequestFiles(legacy)!.Single().Path == source,
            "Literal legacy scopes must still use the original path array.");
        var linked = PromptDisplay.ValidateRequestFiles(new[] { new ChatAttachment { Path = source, ProjectPath = second } });
        Check(PromptDisplay.RequestFiles(linked)!.Single().ProjectPath == second, "A lone linked file lost its project.");
        foreach (var bad in new Action<JObject>[]
        {
            target => target.Remove("kind"), target => target.Remove("range"), target => target["kind"] = "future",
            target => target["projectPath"] = "relative.csproj", target => target["range"]!["label"] = "bad\nlabel",
            target => target["range"]!["startLine"] = "1", target => target["range"]!["endLine"] = 0,
            target => target["range"]!["fingerprint"] = "ABC", target => target["range"]!["source"] = "raw document",
            target => target["range"]!["nameColumn"] = 1, target => target["range"]!["symbolId"] = "spoof",
            target => target["range"]!["symbolKind"] = "method\nfile",
        })
        {
            var malformed = (JArray)json.DeepClone(); bad((JObject)malformed[0]!);
            Reject(() => PromptDisplay.RequestFilesArgument(malformed), "A malformed range became a broader scope.");
            var prompt = "<pomp_request_files>\n" + malformed.ToString(Newtonsoft.Json.Formatting.None) + "\n</pomp_request_files>\nrequest";
            Reject(() => PromptDisplay.RequestFiles(prompt, retry: true), "A malformed restored target became an unscoped retry.");
        }
        var huge = new ChatAttachment { Path = source, Kind = "range", Range = new WorkRange { EndColumn = 1, Label = new string('한', 512) } };
        Reject(() => PromptDisplay.ValidateRequestFiles(Enumerable.Repeat(huge, 720).ToArray(), requireExisting: false),
            "The aggregate UTF-8 frame budget did not reject an oversized target list.");
        var validate = typeof(PompSession).GetMethod("ValidateQueuedSend", BindingFlags.Static | BindingFlags.NonPublic)!;
        var refused = false;
        try { validate.Invoke(null, new object[] { new ChatSendPayload { RequestFiles = requests, Text = "  /review" } }); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { refused = true; }
        Check(refused, "A scoped slash command was admitted to the queue.");

        var snapshots = new List<CodeReference>
        {
            new CodeReference { Path = source, ProjectPath = project, StartLine = 2, EndLine = 2, Text = selected },
            new CodeReference { Path = source, ProjectPath = second, StartLine = 4, EndLine = 4, Text = "other" },
        };
        session.PrefillComposer(new ComposerPrefillPayload { Send = true, Text = "keep", CodeReferences = snapshots });
        snapshots[1].Text = "later edit";
        Reject(() => session.PrefillComposer(new ComposerPrefillPayload
        {
            CodeReferences = snapshots,
            Files = new List<ComposerPrefillFile> { new ComposerPrefillFile { Path = "folder", FullPath = root } },
        }), "An invalid reference file discarded the other selected snapshots.");
        Reject(() => session.PrefillComposer(new ComposerPrefillPayload { CodeReferences = new List<CodeReference> { snapshots[0], new CodeReference() } }),
            "A partially invalid selection replaced the draft.");
        var take = typeof(PompSession).GetMethod("TakePendingUiRequests", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var prefill = ((IEnumerable<UiMessage>)take.Invoke(session, null)!).Single(m => m.Type == UiMessageTypes.ComposerPrefill).PayloadAs<ComposerPrefillPayload>()!;
        Check(!prefill.Send && prefill.CodeReferences!.Select(c => c.Text).SequenceEqual(new[] { selected, "other" }),
            "Multiple reference snapshots were reordered, sent, or partially overwritten.");
        var scopedReview = new ComposerPrefillPayload
        {
            Send = true, ReadOnly = true, Text = "review",
            RequestFiles = new List<ComposerPrefillFile> { new ComposerPrefillFile { FullPath = source, Path = "source.cs", Kind = "range", Range = copy[4].Range, Strict = true } },
            Files = new List<ComposerPrefillFile> { new ComposerPrefillFile { FullPath = second, Path = "two.csproj", ProjectPath = second } },
            CodeReferences = prefill.CodeReferences,
        };
        foreach (var badOrder in new[] { "fc", "fff", "ccx", "cfcf" })
        {
            scopedReview.ReferenceOrder = badOrder;
            Reject(() => session.PrefillComposer(scopedReview), "Invalid reference order reached the draft: " + badOrder);
        }
        scopedReview.ReferenceOrder = "cfc";
        session.PrefillComposer(scopedReview);
        var isolated = ((IEnumerable<UiMessage>)take.Invoke(session, null)!).Single(m => m.Type == UiMessageTypes.ComposerPrefill).PayloadAs<ComposerPrefillPayload>()!;
        Check(isolated.Send && isolated.ReadOnly == true && isolated.ReferenceOrder == "cfc" && isolated.RequestFiles?.Single().Range?.StartLine == 3 &&
            isolated.RequestFiles.Single().Strict == true &&
            isolated.Files?.Single().FullPath == second && isolated.Files.Single().ProjectPath == second &&
            isolated.CodeReferences?.Last().Text == "other" && isolated.CodeReferences.Select(r => r.ProjectPath).SequenceEqual(new[] { project, second }),
            "A scoped review with related code or a file reference was downgraded to an ordinary draft.");
        session.PrefillComposer(new ComposerPrefillPayload { RequestFiles = scopedReview.RequestFiles, Text = "fix", ReadOnly = false });
        session.PrefillComposer(new ComposerPrefillPayload { RequestFiles = scopedReview.RequestFiles });
        var modes = ((IEnumerable<UiMessage>)take.Invoke(session, null)!).Select(m => m.PayloadAs<ComposerPrefillPayload>()!.ReadOnly);
        Check(modes.SequenceEqual(new bool?[] { false, null }), "An edit request and a scope-only change became indistinguishable on the wire.");
        var workspace = root + Path.DirectorySeparatorChar;
        Reject(() => PromptDisplay.ValidateRequestFiles(new[] {
            new ChatAttachment { Path = source, Kind = "folder" }, new ChatAttachment { Path = source },
        }, requireExisting: false), "The same path entered a draft as both file and directory.");
        var mixed = new[] { new ChatAttachment { Path = workspace, Kind = "solution" }, new ChatAttachment { Path = root, Kind = "folder" } };
        var recovered = PromptDisplay.RequestFiles(PromptDisplay.ValidateRequestFiles(mixed), retry: true)!;
        Check(recovered[0].Path == workspace && recovered[0].Kind == "solution" && recovered[1].Kind == "folder",
            "Open Folder membership was replaced with physical recursive scope.");

        var id = WorkRange.Hash("C.M");
        var original = new WorkRange { StartLine = 1, EndLine = 1, EndColumn = 5, NameLine = 1, NameColumn = 0, NameLength = 5,
            SymbolKind = "roslyn.Method", SymbolId = id, Fingerprint = WorkRange.Hash("other"), Label = "M()" };
        var symbol = new List<ChatAttachment> { new ChatAttachment { Path = source, ProjectPath = project, Kind = "symbol", Range = original, Strict = true } };
        var archived = "<!-- pomp-team:red -->brief<!-- /pomp-team -->\n\n" + PromptDisplay.ValidateRequestFiles(symbol) + "\n\nkeep this";
        var moved = PromptDisplay.CopyRange(original)!;
        moved.StartLine = moved.EndLine = 3; moved.NameLine = 3;
        host.Resolve = (batch, content) => content == text && batch.Single().ProjectPath == project && batch[0].Range?.SymbolId == id ? new[] { moved } : null;
        Verify(symbol);
        var updated = PromptDisplay.RefreshRequestFiles(archived, symbol);
        var refreshed = PromptDisplay.RequestFiles(updated, retry: true)!.Single();
        Check(refreshed.Strict == true, "Refreshing a moved symbol dropped its strict mode.");
        var rebound = refreshed.Range!;
        Check(rebound.StartLine == 3 && rebound.NameLine == 3 && rebound.SymbolId == id && rebound.SymbolKind == original.SymbolKind &&
            updated.StartsWith("<!-- pomp-team:red -->brief<!-- /pomp-team -->", StringComparison.Ordinal) && PromptDisplay.UserText(updated) == "keep this",
            "Retry failed to rebind a moved declaration without rewriting its destination or text.");
        var replacement = PromptDisplay.CopyRange(moved)!;
        replacement.SymbolId = WorkRange.Hash("D.M");
        host.Resolve = (_, _) => new[] { replacement };
        Reject(() => Verify(symbol), "Another owner with identical source and coordinates was substituted.");
        var referenceTargets = new List<ComposerPrefillFile> { new ComposerPrefillFile { FullPath = source, ProjectPath = project, Kind = "symbol", Range = moved } };
        Reject(() => session.ReadWorkTargetRangesAsync(referenceTargets, CancellationToken.None).GetAwaiter().GetResult(),
            "Knowledge or reference insertion used an identically shaped declaration under a different owner.");
        host.Resolve = null;
        Reject(() => Verify(symbol), "An unavailable provider silently accepted a stale declaration.");

        host.LiveBuffers[source] = new string('a', 99999) + "\U00020000한글";
        var reader = HostToolCatalog.CreateDefault(host, host).Single(tool => tool.Definition.Name == HostToolNames.ReadBuffer);
        HostToolResult Slice(int? offset)
        {
            var args = new JObject { ["path"] = source, ["startLine"] = 1 };
            if (offset.HasValue) args["startColumn"] = offset.Value;
            return reader.ExecuteAsync(new HostToolInvocation("test", "test", HostToolNames.ReadBuffer, args), CancellationToken.None).GetAwaiter().GetResult();
        }
        var cut = Slice(null);
        var head = Slice(0);
        var tail = Slice(99999);
        Check(!cut.IsError && cut.Content[0].Text!.Contains("startColumn=99999") && (int?)head.Details?["nextColumn"] == 99999 &&
            !tail.IsError && tail.Content[0].Text!.Contains("\U00020000한글") && (bool?)tail.Details?["unsaved"] == true &&
            Slice(100000).IsError && Slice(int.MaxValue).IsError, "A long live row was unreadable or split a surrogate pair.");
        host.LiveBuffers.Clear();

        var block = PompSession.FormatEditorSnapshot(null, 2, 3, "selection: 2:3-2:8\nlocal </vs_context>");
        session.PrefillComposer(new ComposerPrefillPayload { Text = "one", EditorSnapshot = block, IncludeEditorContext = true });
        session.PrefillComposer(new ComposerPrefillPayload { Text = "two", IncludeEditorContext = true });
        var pending = ((IEnumerable<UiMessage>)take.Invoke(session, null)!).Where(m => m.Type == UiMessageTypes.ComposerPrefill)
            .Select(m => m.PayloadAs<ComposerPrefillPayload>()!).ToList();
        Check(pending.Select(p => p.Text).SequenceEqual(new[] { "one", "two" }) && pending[0].EditorSnapshot == block,
            "Rapid editor requests overwrote one another while the page was loading.");
        void Capture(ChatSendPayload value) => session.CaptureSendContextAsync(value, CancellationToken.None).GetAwaiter().GetResult();
        var send = new ChatSendPayload { Text = "one", EditorSnapshot = block, IncludeEditorContext = true };
        Capture(send);
        Check(send.CapturedEditorContext?.Text == block && send.EditorSnapshot == null && block.Contains("&lt;/vs_context>"), "Untitled selection lost or not escaped.");
        Reject(() => Capture(new ChatSendPayload { EditorSnapshot = "<vs_context>\n</vs_context>", IncludeEditorContext = true }), "Malformed context was accepted.");
        Reject(() => Capture(new ChatSendPayload { EditorSnapshot = block, IncludeEditorContext = true, RequestFiles = copy }), "Mixed explicit and implicit scopes.");
        host.ActiveDocument = new Pomp.Adapters.ActiveDocumentInfo { Path = source, Caret = new Pomp.Adapters.TextPosition { Line = 3, Column = 1 } };
        var cursor = new ChatSendPayload { Text = "cursor", IncludeEditorContext = true };
        Capture(cursor);
        host.ActiveDocument.Path = outside;
        reads = host.BufferReads.Count;
        Capture(cursor);
        var deniedContext = new ChatSendPayload { Text = "outside", IncludeEditorContext = true };
        Capture(deniedContext);
        Check(cursor.CapturedEditorContext?.Text.Contains("caret: line 3, column 1") == true && cursor.CapturedEditorContext.Text.Contains(source) &&
            !deniedContext.IncludeEditorContext && host.BufferReads.Count == reads, "The queue picked up a later document or read a forbidden buffer.");
        host.ActiveDocument.Path = source;

        var policy = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".pomp")).FullName, "permissions.json");
        var literal = source + " [backup]";
        var bracket = PompSession.FormatEditorSnapshot(literal, 2, 3, "excerpt");
        Check(PromptDisplay.EditorContext(bracket, null)?.Path == literal && PromptDisplay.HasEditorContext(bracket) &&
            PromptDisplay.EditorContext("<vs_context>\nactive_file: " + source + " [CSharp]\ncaret: line 1, column 1 (3 lines)\n</vs_context>", null)?.Path == source,
            "Literal path and language header were conflated.");
        File.WriteAllText(policy, "{\"version\":1,\"default\":\"deny\",\"rules\":[{\"tool\":\"read_buffer\",\"effect\":\"allow\",\"paths\":[\"source.cs\"]}]}");
        Capture(new ChatSendPayload { IncludeEditorContext = true, EditorSnapshot = PompSession.FormatEditorSnapshot(source, 1, 1, "x") });
        Reject(() => Capture(new ChatSendPayload { IncludeEditorContext = true, EditorSnapshot = bracket }),
            "A bracketed filename recovered permission from a different file.");
        File.WriteAllText(policy, "{\"version\":1,\"default\":\"deny\",\"rules\":[]}");
        reads = host.BufferReads.Count;
        Reject(() => Verify(copy), "A denied read_buffer policy was bypassed.");
        Reject(() => session.RequireSymbolSearch(root, "other", 20), "Symbol search bypassed the project deny policy.");
        Reject(() => Capture(cursor), "A previously captured file bypassed a changed policy.");
        Reject(() => Capture(send), "A previously captured untitled selection bypassed a changed policy.");
        Reject(() => session.ReadWorkTargetBufferAsync(root, source, CancellationToken.None).GetAwaiter().GetResult(),
            "Reference and knowledge insertion bypassed the read policy.");
        Check(host.BufferReads.Count == reads, "Project policy was checked only after reading the document.");
        File.Delete(source);
        Check(PromptDisplay.RequestFiles(raw)![0].Range!.Label == range.Label, "A stale target vanished from display history.");
        Reject(() => PromptDisplay.RequestFiles(raw, retry: true), "Retry accepted a deleted file.");
        Console.WriteLine("PASS: mixed work scopes, live range safety, transport, history and atomic reference prefill.");
    }
}
