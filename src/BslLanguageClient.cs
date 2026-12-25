using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

sealed class Position { public int line { get; set; } public int character { get; set; } }
sealed class Span { public Position start { get; set; } public Position end { get; set; } }
sealed class ModuleSymbol
{
    public int kind { get; set; }
    public Span range { get; set; }
    public string name { get; set; }
    public string detail { get; set; }
    public Span selectionRange { get; set; }
    public ModuleSymbol[] children { get; set; }
}
sealed class MethodMetric
{
    internal ModuleSymbol Symbol;
    internal int Lines, Remarks;
    internal int? Cognitive, Cyclomatic;

    static IEnumerable<ModuleSymbol> Methods(IEnumerable<ModuleSymbol> items)
    {
        foreach (var item in items)
        {
            if (item == null) continue;
            if ((item.kind == 6 || item.kind == 12) && item.range != null && item.range.start != null &&
                item.range.end != null && item.selectionRange != null && item.selectionRange.start != null) yield return item;
            if (item.children != null)
                foreach (var nested in Methods(item.children)) yield return nested;
        }
    }

    internal static MethodMetric[] Collect(ModuleSymbol[] symbols, Diagnostic[] diagnostics)
    {
        var counts = diagnostics.Where(d => d.range != null && d.range.start != null)
            .ToLookup(d => d.range.start.line);
        return Methods(symbols).Select(s => {
            int first = s.range.start.line, last = s.range.end.line;
            if (last > first && s.range.end.character == 0) last--;
            return new MethodMetric { Symbol = s, Lines = last - first + 1,
                Remarks = Enumerable.Range(first, last - first + 1).Sum(line => counts[line].Count()) };
        }).ToArray();
    }

    internal MethodMetric Copy() { return (MethodMetric)MemberwiseClone(); }

    internal void Set(string id, string title)
    {
        int number;
        if (!int.TryParse(Regex.Match(title ?? "", @"\d+\s*$").Value, out number)) return;
        if (id == "cognitiveComplexity") Cognitive = number;
        if (id == "cyclomaticComplexity") Cyclomatic = number;
    }
}

sealed class Diagnostic
{
    internal bool HoverOnly { get; set; }
    public string code { get; set; }
    public string message { get; set; }
    public string explanation { get; set; }
    public object severity { get; set; }
    public string source { get; set; }
    public object data { get; set; }
    public Span range { get; set; }
}
sealed class ModuleTextEdit
{
    public Span range { get; set; }
    public string newText { get; set; }
}
sealed class ModuleEditOption
{
    internal readonly string Title;
    internal readonly ModuleTextEdit[] Edits;
    internal ModuleEditOption(string title, ModuleTextEdit[] edits) { Title = title; Edits = edits; }
}
sealed class ModuleSymbolInfo
{
    internal readonly string Text;
    internal readonly Span Definition;
    internal ModuleSymbolInfo(string text, Span definition) { Text = text; Definition = definition; }
}
sealed class ModuleSignatureHelp
{
    internal readonly string Label;
    internal readonly string Parameter;
    internal readonly string Documentation;
    internal ModuleSignatureHelp(string label, string parameter, string documentation)
    {
        Label = label;
        Parameter = parameter;
        Documentation = documentation;
    }
}
sealed class Report
{
    internal Diagnostic[] TableHints = new Diagnostic[0];
    public int revision { get; set; }
    public int serverPid { get; set; }
    public Diagnostic[] diagnostics { get; set; }
}
sealed class DiagnosticNotification
{
    public string uri { get; set; }
    public Diagnostic[] diagnostics { get; set; }
}

sealed class PullDiagnostics
{
    public Diagnostic[] items { get; set; }
}

sealed class BslLanguageClient : IDisposable
{
    internal const string JarName = "bsl-language-server-1.0.7-exec.jar";
    readonly string java;
    readonly string runtime;
    readonly string configuration;
    readonly string workspace;
    readonly string platformBin;
    const string ProfileName = ".bsl-language-server.json";
    readonly Action<string> log;
    readonly int coldTimeout;
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    readonly BlockingCollection<string> messages = new BlockingCollection<string>();
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    readonly Dictionary<string, string> explanations = new Dictionary<string, string>();
    readonly object lifecycle = new object();
    const int WarmupRequestId = 2;
    readonly object writeLock = new object();
    readonly JavaScriptSerializer writer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    string warmupWorkspace;
    string warmupLanguage;
    int nextRequestId = WarmupRequestId;
    Process server;
    Stream input;
    bool initialized;
    bool firstReport = true;
    string moduleUri;
    int moduleRevision;
    readonly Dictionary<string, object> diagnosticParameters;
    bool usePullDiagnostics;

    public BslLanguageClient(string java, string runtime, string configuration, Action<string> log, string platformBin = null,
        Dictionary<string, object> diagnosticParameters = null)
    {
        if (configuration != null &&
            !string.Equals(Path.GetExtension(configuration), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Укажите профиль BSL Language Server в формате JSON.");
        this.java = java;
        this.runtime = runtime;
        this.configuration = configuration;
        this.log = log;
        string configuredTimeout = Environment.GetEnvironmentVariable("BSL_REVIEW_COLD_TIMEOUT");
        coldTimeout = configuredTimeout == null ? 150 : int.Parse(configuredTimeout, CultureInfo.InvariantCulture);
        if (coldTimeout <= 0 || coldTimeout > 3600) throw new ArgumentOutOfRangeException("BSL_REVIEW_COLD_TIMEOUT");
        this.platformBin = platformBin;
        this.diagnosticParameters = diagnosticParameters;
        workspace = configuration == null && platformBin == null ? null :
            Path.Combine(runtime, "lsp-workspace-" + Guid.NewGuid().ToString("N"));
    }

    public bool HasStarted
    {
        get { lock (lifecycle) { return server != null; } }
    }

    public int? ExitCode
    {
        get
        {
            lock (lifecycle)
                return server != null && !stop.IsCancellationRequested && server.HasExited
                    ? (int?)server.ExitCode : null;
        }
    }

    public Report Analyze(int revision, string source)
    {
        stop.Token.ThrowIfCancellationRequested();
        Initialize();
        if (moduleUri != null)
            Send("textDocument/didClose", new { textDocument = new { uri = moduleUri } });
        string uri = workspace == null
            ? "file:///C:/BSL-LS-Preview-" + Process.GetCurrentProcess().Id + "/Revision" + revision + ".bsl"
            : new Uri(Path.Combine(workspace, "Revision" + revision + ".bsl")).AbsoluteUri;
        Send("textDocument/didOpen", new { textDocument = new {
            uri, languageId = "bsl", version = 1, text = source } });
        moduleUri = uri;
        moduleRevision = revision;
        Diagnostic[] diagnostics;
        int timeout = firstReport ? coldTimeout : 70;
        if (usePullDiagnostics)
        {
            int requestId = ++nextRequestId;
            RequestDiagnostics(requestId, uri);
            string id = requestId.ToString(CultureInfo.InvariantCulture);
            var response = ReadUntil(message => Field(message, "id") == id, timeout,
                "diagnostics for revision " + revision);
            object result;
            if (!response.TryGetValue("result", out result) || result == null)
                throw new IOException("BSL LS rejected diagnostics for revision " + revision + ".");
            diagnostics = json.ConvertToType<PullDiagnostics>(result).items;
            if (diagnostics == null)
                throw new IOException("BSL LS response missing diagnostics for revision " + revision + ".");
        }
        else
        {
            var notification = ReadUntil(
                message => Field(message, "method") == "textDocument/publishDiagnostics"
                    && SameUri(Field(Parameters(message), "uri"), uri),
                timeout, "diagnostics for revision " + revision);
            diagnostics = json.ConvertToType<DiagnosticNotification>(Parameters(notification)).diagnostics;
        }
        firstReport = false;
        foreach (var diagnostic in diagnostics) diagnostic.explanation = Explain(diagnostic.code);
        return new Report { revision = revision, serverPid = server.Id, diagnostics = diagnostics };
    }

    public ModuleSymbol[] GetModuleSymbols(int revision)
    {
        return ConvertArray<ModuleSymbol>(RequestModule(revision, "documentSymbol", uri => new { textDocument = new { uri } }));
    }

    internal MethodMetric[] GetMethodMetrics(int revision, ModuleSymbol[] symbols, Diagnostic[] diagnostics,
        CancellationToken cancel = default(CancellationToken), Action<MethodMetric[]> progress = null)
    {
        var rows = MethodMetric.Collect(symbols, diagnostics);
        if (rows.Length == 0) return rows;
        cancel.ThrowIfCancellationRequested();
        if (progress != null) progress(rows.Select(row => row.Copy()).ToArray());
        var byLine = rows.ToLookup(r => r.Symbol.selectionRange.start.line);
        try
        {
            var lenses = ConvertArray<Dictionary<string, object>>(RequestModule(revision, "codeLens",
                uri => new { textDocument = new { uri } }));
            var elapsed = Stopwatch.StartNew();
            long nextUpdate = 350;
            var pending = new Dictionary<string, Tuple<MethodMetric, string>>();
            foreach (var lens in lenses)
            {
                cancel.ThrowIfCancellationRequested();
                var data = Value(lens, "data") as Dictionary<string, object>;
                string id = Value(data, "id") as string;
                if (id != "cognitiveComplexity" && id != "cyclomaticComplexity") continue;
                var range = json.ConvertToType<Span>(Value(lens, "range"));
                if (range == null || range.start == null) continue;
                var row = byLine[range.start.line].FirstOrDefault(r =>
                    r.Symbol.selectionRange.start.character == range.start.character &&
                    string.Equals(r.Symbol.name, Value(data, "methodName") as string, StringComparison.OrdinalIgnoreCase));
                if (row == null) continue;
                var command = Value(lens, "command") as Dictionary<string, object>;
                if (command == null)
                {
                    if (elapsed.ElapsedMilliseconds > 3000) break;
                    int request = ++nextRequestId;
                    pending.Add(request.ToString(CultureInfo.InvariantCulture), Tuple.Create(row, id));
                    Write(new { jsonrpc = "2.0", id = request, method = "codeLens/resolve", @params = lens });
                    if (pending.Count < 16) continue;
                    ResolveMetrics(pending, cancel);
                    if (progress != null && elapsed.ElapsedMilliseconds >= nextUpdate)
                    {
                        progress(rows.Select(item => item.Copy()).ToArray());
                        nextUpdate = elapsed.ElapsedMilliseconds + 500;
                    }
                }
                else row.Set(id, Value(command, "title") as string);
            }
            ResolveMetrics(pending, cancel);
        }
        catch (TimeoutException) { log("Method metrics timed out"); }
        catch (IOException) { log("Method metrics unavailable"); }
        return rows;
    }

    // Only the current request owns the reader. Never assume server reply order.
    void ResolveMetrics(Dictionary<string, Tuple<MethodMetric, string>> pending, CancellationToken cancel)
    {
        if (pending.Count == 0) return;
        ReadUntil(message => {
            cancel.ThrowIfCancellationRequested();
            var key = Field(message, "id");
            Tuple<MethodMetric, string> target;
            if (key == null || !pending.TryGetValue(key, out target)) return false;
            var result = Value(message, "result") as Dictionary<string, object>;
            var command = Value(result, "command") as Dictionary<string, object>;
            target.Item1.Set(target.Item2, Value(command, "title") as string);
            pending.Remove(key);
            return pending.Count == 0;
        }, 3, "codeLens/resolve");
    }

    public ModuleSymbolInfo GetSymbolInfo(int revision, Position position)
    {
        Func<string, object> parameters = uri => new { textDocument = new { uri }, position };
        var hover = RequestModule(revision, "hover", parameters) as Dictionary<string, object>;
        object definitions = RequestModule(revision, "definition", parameters);
        var single = definitions as Dictionary<string, object>;
        var locations = single == null ? ConvertArray<Dictionary<string, object>>(definitions) : new[] { single };
        foreach (var location in locations)
        {
            if (!SameUri((Value(location, "uri") ?? Value(location, "targetUri")) as string, moduleUri)) continue;
            var target = Value(location, "targetSelectionRange") ?? Value(location, "range");
            if (target != null) return new ModuleSymbolInfo(ReadableHover(Value(hover, "contents")), json.ConvertToType<Span>(target));
        }
        return new ModuleSymbolInfo(ReadableHover(Value(hover, "contents")), null);
    }

    static string ReadableHover(object contents)
    {
        var lines = HoverText(contents).Replace("\r\n", "\n").Split('\n');
        string text = string.Join("\n", lines.Where(line => line.Trim() != "---" &&
            !line.TrimStart().StartsWith("```", StringComparison.Ordinal) &&
            !line.TrimStart().StartsWith("[file:", StringComparison.OrdinalIgnoreCase)));
        return Regex.Replace(text.Trim(), "\n{3,}", "\n\n");
    }

    static string HoverText(object contents)
    {
        var text = contents as string;
        if (text != null) return text;
        var markup = contents as Dictionary<string, object>;
        if (markup != null) return Field(markup, "value") ?? "";
        var parts = contents as System.Collections.IEnumerable;
        return parts == null ? "" : string.Join("\n\n", parts.Cast<object>().Select(HoverText));
    }

    public ModuleEditOption[] GetQuickFixes(int revision, Diagnostic item)
    {
        var result = RequestModule(revision, "codeAction", uri => new {
            textDocument = new { uri }, range = item.range, context = new {
                diagnostics = new[] { new { item.range, item.code, item.message, item.severity, item.source, item.data } },
                only = new[] { "quickfix" }
            }
        });
        var options = new List<ModuleEditOption>();
        foreach (var action in ConvertArray<Dictionary<string, object>>(result))
        {
            string title = Field(action, "title");
            if (string.IsNullOrWhiteSpace(title) || Value(action, "disabled") != null || Value(action, "command") != null) continue;
            var workspaceEdit = Value(action, "edit") as Dictionary<string, object>;
            var edits = LocalEdits(workspaceEdit);
            if (edits.Length > 0) options.Add(new ModuleEditOption(title, edits));
        }
        return options.ToArray();
    }

    ModuleTextEdit[] LocalEdits(Dictionary<string, object> edit)
    {
        var changes = Value(edit, "changes") as Dictionary<string, object>;
        var documents = Value(edit, "documentChanges");
        if (documents == null && changes != null && changes.Count == 1)
        {
            var change = changes.Single();
            if (SameUri(change.Key, moduleUri)) return ConvertArray<ModuleTextEdit>(change.Value);
        }
        if (changes == null && documents != null)
        {
            var entries = ConvertArray<Dictionary<string, object>>(documents);
            if (entries.Length == 1)
            {
                var entry = entries[0];
                var document = Value(entry, "textDocument") as Dictionary<string, object>;
                object version = Value(document, "version");
                if (SameUri(Field(document, "uri"), moduleUri) && (version == null || Equals(version, 1)))
                    return ConvertArray<ModuleTextEdit>(Value(entry, "edits"));
            }
        }
        return new ModuleTextEdit[0];
    }

    public ModuleTextEdit[] FormatSelection(int revision, Span range, bool insertSpaces)
    {
        return ConvertArray<ModuleTextEdit>(RequestModule(revision, "rangeFormatting", uri => new {
            textDocument = new { uri }, range, options = new { tabSize = 4, insertSpaces }
        }));
    }

    public ModuleTextEdit[] FormatModule(int revision, bool insertSpaces)
    {
        return ConvertArray<ModuleTextEdit>(RequestModule(revision, "formatting", uri => new {
            textDocument = new { uri }, options = new { tabSize = 4, insertSpaces }
        }));
    }

    public Span[] GetHighlights(int revision, Position position)
    {
        return ConvertArray<Dictionary<string, object>>(RequestModule(revision, "documentHighlight",
            uri => new { textDocument = new { uri }, position }))
            .Select(item => Value(item, "range")).Where(range => range != null)
            .Select(range => json.ConvertToType<Span>(range)).ToArray();
    }

    public ModuleSignatureHelp GetSignatureHelp(int revision, Position position)
    {
        var result = RequestModule(revision, "signatureHelp", uri => new { textDocument = new { uri }, position })
            as Dictionary<string, object>;
        var signatures = ConvertArray<Dictionary<string, object>>(Value(result, "signatures"));
        if (signatures.Length == 0) return null;
        int index;
        if (!int.TryParse(Field(result, "activeSignature"), out index) || index < 0 || index >= signatures.Length)
            index = 0;
        var signature = signatures[index];
        string label = Field(signature, "label");
        if (label.Length == 0) return null;
        var parameters = ConvertArray<Dictionary<string, object>>(Value(signature, "parameters"));
        string parameter = "";
        string documentation = HoverText(Value(signature, "documentation"));
        object active = Value(signature, "activeParameter") ?? Value(result, "activeParameter");
        int parameterIndex = 0;
        if ((active == null || int.TryParse(Convert.ToString(active, CultureInfo.InvariantCulture), out parameterIndex)) &&
            parameterIndex >= 0 && parameterIndex < parameters.Length)
        {
            object parameterLabel = Value(parameters[parameterIndex], "label");
            parameter = parameterLabel as string;
            if (parameter == null)
            {
                var offsets = ConvertArray<int>(parameterLabel);
                parameter = offsets.Length == 2 && offsets[0] >= 0 && offsets[1] >= offsets[0] && offsets[1] <= label.Length
                    ? label.Substring(offsets[0], offsets[1] - offsets[0]) : "";
            }
            var parameterDocumentation = HoverText(Value(parameters[parameterIndex], "documentation"));
            if (parameterDocumentation.Length != 0)
                documentation = documentation.Length == 0 ? parameterDocumentation : documentation + "\n\n" + parameterDocumentation;
        }
        return new ModuleSignatureHelp(label, parameter, documentation);
    }

    T[] ConvertArray<T>(object result) { return result == null ? new T[0] : json.ConvertToType<T[]>(result); }

    object RequestModule(int revision, string method, Func<string, object> parameters)
    {
        if (moduleUri == null || moduleRevision != revision)
            throw new InvalidOperationException("The requested module revision is no longer open.");
        return RequestResult("textDocument/" + method, parameters(moduleUri), revision);
    }

    object RequestResult(string method, object parameters, int revision)
    {
        int id = ++nextRequestId;
        Write(new { jsonrpc = "2.0", id, method, @params = parameters });
        string request = id.ToString(CultureInfo.InvariantCulture);
        var response = ReadUntil(message => Field(message, "id") == request, 3, method + " for revision " + revision);
        object result;
        if (!response.TryGetValue("result", out result))
            throw new IOException("BSL LS rejected " + method + " for revision " + revision + ".");
        return result;
    }

    public void Initialize()
    {
        stop.Token.ThrowIfCancellationRequested();
        if (initialized) return;
        Start();
        initialized = true;
        BeginWarmup();
    }

    static object Value(Dictionary<string, object> values, string key)
    {
        object value;
        return values != null && values.TryGetValue(key, out value) ? value : null;
    }

    void PrepareWarmupWorkspace(string editorProfile)
    {
        if (platformBin == null || Equals(Value(diagnosticParameters, "Typo"), false)) return;
        string bin = platformBin;
        string language = "ru";
        if (configuration != null)
        {
            Dictionary<string, object> options;
            try
            {
                options = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(editorProfile));
            }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }

            var diagnostics = Value(options, "diagnostics") as Dictionary<string, object>;
            var parameters = Value(diagnostics, "parameters") as Dictionary<string, object>;
            var typo = Value(parameters, "Typo");
            var mode = Value(diagnostics, "mode") as string;
            var platform = Value(options, "v8platform") as Dictionary<string, object>;
            if ((!Equals(typo, true) && !(typo is Dictionary<string, object>))
                || string.Equals(mode, "OFF", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "EXCEPT", StringComparison.OrdinalIgnoreCase)
                || !Equals(Value(platform, "enabled"), true)) return;

            language = (Value(options, "language") as string ?? "ru").ToLowerInvariant();
            bin = Value(platform, "binPath") as string;
            if ((language != "ru" && language != "en") || string.IsNullOrWhiteSpace(bin)) return;
        }

        string directory = workspace + "-warm";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, ProfileName), json.Serialize(new
            {
                language,
                diagnostics = new { mode = "ONLY", parameters = new { Typo = true } },
                v8platform = new { enabled = true, binPath = bin }
            }));
            warmupLanguage = language;
            warmupWorkspace = directory;
        }
        catch (IOException error)
        {
            log("BSL LS warmup profile unavailable: " + error.Message);
            DeleteWorkspaceProfile(directory);
        }
        catch (UnauthorizedAccessException error)
        {
            log("BSL LS warmup profile unavailable: " + error.Message);
            DeleteWorkspaceProfile(directory);
        }
    }

    string WarmupUri()
    {
        return new Uri(Path.Combine(warmupWorkspace, "Warmup.bsl")).AbsoluteUri;
    }

    void RequestDiagnostics(int id, string uri)
    {
        Write(new { jsonrpc = "2.0", id, method = "textDocument/diagnostic",
            @params = new { textDocument = new { uri } } });
    }

    void BeginWarmup()
    {
        if (warmupWorkspace == null) return;
        string uri = WarmupUri();
        string text = warmupLanguage == "en"
            ? "Procedure Warmup()\r\n    Message(\"Eror recieve\");\r\nEndProcedure\r\n"
            : "Процедура Тест()\r\n    Сообщить(\"Неправелный резултат\");\r\nКонецПроцедуры\r\n";
        log("BSL LS warmup started (" + warmupLanguage + ")");
        Send("textDocument/didOpen", new { textDocument = new { uri, languageId = "bsl", version = 1, text } });
        RequestDiagnostics(WarmupRequestId, uri);
    }

    static string WorkspaceUri(string directory)
    {
        return new Uri(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
    }

    void Start()
    {
        stop.Token.ThrowIfCancellationRequested();
        string profile = configuration;
        lock (lifecycle)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (workspace != null)
            {
                Directory.CreateDirectory(workspace);
                string workspaceProfile = Path.Combine(workspace, ProfileName);
                if (configuration != null)
                    File.Copy(configuration, workspaceProfile);
                else
                {
                    File.WriteAllText(workspaceProfile, json.Serialize(new
                    {
                        diagnostics = new { parameters = diagnosticParameters ?? new Dictionary<string, object> { { "Typo", true } } },
                        v8platform = new { enabled = true, binPath = platformBin }
                    }));
                    profile = workspaceProfile;
                    log("platform context=" + platformBin + " Typo=" + !Equals(Value(diagnosticParameters, "Typo"), false));
                }
                PrepareWarmupWorkspace(workspaceProfile);
            }
        }
        string jar = Path.Combine(runtime, JarName);
        var settings = new ProcessStartInfo(java, "-jar \"" + jar + "\" lsp"
            + (profile == null ? "" : " -c \"" + profile + "\""))
        {
            WorkingDirectory = runtime, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        stop.Token.ThrowIfCancellationRequested();
        log("starting Java directly");
        var started = Process.Start(settings);
        lock (lifecycle)
        {
            if (stop.IsCancellationRequested)
            {
                StopProcess(started);
                stop.Token.ThrowIfCancellationRequested();
            }
            server = started;
        }
        log("Java started pid=" + started.Id);
        input = started.StandardInput.BaseStream;
        var output = started.StandardOutput.BaseStream;
        Task.Factory.StartNew(() => ReadMessages(output), TaskCreationOptions.LongRunning);
        Task.Factory.StartNew(() => ReadErrors(started), TaskCreationOptions.LongRunning);

        string rootUri = workspace == null ? null : WorkspaceUri(workspace);
        object[] folders = rootUri == null ? new object[0] :
            new object[] { new { uri = rootUri, name = "BSL Live Review" } };
        usePullDiagnostics = warmupWorkspace != null || (workspace != null && configuration == null);
        object capabilities = new { };
        if (warmupWorkspace != null)
            folders = new object[] { new { uri = rootUri, name = "BSL Live Review" },
                new { uri = WorkspaceUri(warmupWorkspace), name = "Warmup" } };
        if (usePullDiagnostics)
        {
            capabilities = new
            {
                textDocument = new { diagnostic = new { }, documentSymbol = new { hierarchicalDocumentSymbolSupport = true } },
                workspace = new { diagnostics = new { refreshSupport = true } }
            };
        }
        Write(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new {
            processId = Process.GetCurrentProcess().Id, capabilities,
            rootUri, workspaceFolders = folders } });
        var initialized = ReadUntil(message => Field(message, "id") == "1", coldTimeout, "initialize");
        if (initialized.ContainsKey("error")) throw new IOException("BSL LS rejected initialize.");
        Send("initialized", new { });
        log("LSP initialized");
    }

    static bool SameUri(string actual, string expected)
    {
        return !string.IsNullOrEmpty(actual) && !string.IsNullOrEmpty(expected) &&
            string.Equals(Uri.UnescapeDataString(actual), Uri.UnescapeDataString(expected),
            StringComparison.OrdinalIgnoreCase);
    }

    static string Field(Dictionary<string, object> message, string key)
    {
        object value;
        return message != null && message.TryGetValue(key, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }

    static Dictionary<string, object> Parameters(Dictionary<string, object> notification)
    {
        return (Dictionary<string, object>)notification["params"];
    }

    void Send(string method, object parameters)
    {
        Write(new { jsonrpc = "2.0", method, @params = parameters });
    }

    void Write(object message)
    {
        lock (writeLock)
        {
            stop.Token.ThrowIfCancellationRequested();
            byte[] body = Encoding.UTF8.GetBytes(writer.Serialize(message));
            byte[] header = Encoding.ASCII.GetBytes("Content-Length: " + body.Length + "\r\n\r\n");
            input.Write(header, 0, header.Length);
            input.Write(body, 0, body.Length);
            input.Flush();
        }
    }

    Dictionary<string, object> ReadUntil(Func<Dictionary<string, object>, bool> predicate,
        int timeoutSeconds, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var remaining = TimeSpan.FromSeconds(timeoutSeconds) - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            string body;
            if (!messages.TryTake(out body, (int)Math.Ceiling(remaining.TotalMilliseconds), stop.Token))
            {
                if (messages.IsCompleted) throw new IOException("BSL LS closed stdout during " + stage);
                break;
            }
            var message = json.Deserialize<Dictionary<string, object>>(body);
            if (message.ContainsKey("id") && message.ContainsKey("method"))
            {
                Write(new { jsonrpc = "2.0", id = message["id"], result = (object)null });
                continue;
            }
            if (predicate(message)) return message;
        }
        throw new TimeoutException("BSL LS timed out during " + stage + " after " + timeoutSeconds + "s.");
    }

    static byte[] ReadPayload(Stream stream)
    {
        var header = new StringBuilder();
        while (header.Length < 8192)
        {
            int value = stream.ReadByte();
            if (value < 0)
            {
                if (header.Length == 0) return null;
                throw new EndOfStreamException("Incomplete LSP header.");
            }
            header.Append((char)value);
            int n = header.Length;
            if (n >= 4 && header[n-4] == '\r' && header[n-3] == '\n'
                && header[n-2] == '\r' && header[n-1] == '\n') break;
        }
        var length = Regex.Match(header.ToString(), @"^Content-Length:\s*(\d+)\r?$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        int count;
        if (!length.Success || !int.TryParse(length.Groups[1].Value, out count)
            || count <= 0 || count > 64 * 1024 * 1024)
            throw new IOException("Invalid LSP content length.");
        byte[] body = new byte[count];
        for (int offset = 0; offset < body.Length;)
        {
            int read = stream.Read(body, offset, body.Length - offset);
            if (read == 0) throw new EndOfStreamException("Incomplete LSP body.");
            offset += read;
        }
        return body;
    }

    void ReadMessages(Stream stream)
    {
        try
        {
            var reader = warmupWorkspace == null ? null : new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            byte[] body;
            while ((body = ReadPayload(stream)) != null)
            {
                string payload = Encoding.UTF8.GetString(body);
                if (reader == null || !HandleBackgroundMessage(reader, payload))
                    messages.Add(payload, stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException error) { if (!stop.IsCancellationRequested) log(error.Message); }
        catch (ObjectDisposedException) { }
        finally { messages.CompleteAdding(); }
    }

    bool HandleBackgroundMessage(JavaScriptSerializer reader, string payload)
    {
        var message = reader.Deserialize<Dictionary<string, object>>(payload);
        if (message.ContainsKey("id") && message.ContainsKey("method"))
        {
            Write(new { jsonrpc = "2.0", id = message["id"], result = (object)null });
            return true;
        }
        if (Field(message, "id") != WarmupRequestId.ToString(CultureInfo.InvariantCulture)) return false;

        var result = Value(message, "result");
        var diagnostics = result == null ? null : reader.ConvertToType<PullDiagnostics>(result).items;
        if (diagnostics != null && diagnostics.Length == 2 &&
            diagnostics[0].code == "Typo" && diagnostics[1].code == "Typo")
            log("BSL LS warmup completed (" + warmupLanguage + ")");
        else
            log("BSL LS warmup returned an unexpected report (" + warmupLanguage + ")");
        Send("textDocument/didClose", new { textDocument = new { uri = WarmupUri() } });
        return true;
    }

    static void TrimErrorLogs(string root)
    {
        try
        {
            var old = new DirectoryInfo(root).EnumerateFiles("live-bsl-*.stderr.log")
                .Where(file => Regex.IsMatch(file.Name, @"^live-bsl-\d+\.stderr\.log$") &&
                    (file.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(2).ToList();
            foreach (var file in old)
                if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)) file.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ReadErrors(Process started)
    {
        StreamWriter file = null;
        try
        {
            try
            {
                TrimErrorLogs(runtime);
                file = File.CreateText(Path.Combine(runtime, "live-bsl-" + started.Id + ".stderr.log"));
                file.AutoFlush = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            string line;
            while ((line = started.StandardError.ReadLine()) != null)
            {
                if (file == null) continue;
                try
                {
                    if (file.BaseStream.Position >= 5 * 1024 * 1024) { CloseErrorLog(file); file = null; }
                    else file.WriteLine(line);
                }
                catch (IOException) { CloseErrorLog(file); file = null; }
                catch (UnauthorizedAccessException) { CloseErrorLog(file); file = null; }
            }
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        finally { CloseErrorLog(file); }
    }

    static void CloseErrorLog(StreamWriter file)
    {
        if (file == null) return;
        try { file.Dispose(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    string Explain(string code)
    {
        if (code == null || !Regex.IsMatch(code, @"\A[A-Za-z0-9]+\z")) return "";
        string known;
        if (explanations.TryGetValue(code, out known)) return known;
        string summary = ReadExplanation(runtime, code);
        explanations[code] = summary;
        return summary;
    }

    internal static string ReadExplanation(string runtime, string code)
    {
        string path = Path.Combine(runtime, "rule-docs", code + ".md");
        string summary = "";
        if (File.Exists(path))
        {
            var section = Regex.Match(File.ReadAllText(path).Replace("\r\n", "\n"),
                @"^## Описание диагностики[^\S\n]*\n(.*?)(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline);
            summary = Regex.Replace(section.Groups[1].Value, @"<!--.*?-->", "", RegexOptions.Singleline);
            summary = Regex.Replace(summary, @"\[([^\]]+)\]\([^)]+\)", "$1");
            summary = Regex.Replace(Regex.Replace(summary, @"[\x60*]", ""), @"\s+", " ").Trim();
            if (summary.Length > 450)
            {
                int space = summary.LastIndexOf(' ', 447);
                summary = summary.Substring(0, space > 0 ? space : 447) + "…";
            }
        }
        return summary;
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (stop.IsCancellationRequested) return;
            stop.Cancel();
            if (server != null) StopProcess(server);
        }
        DeleteWorkspaceProfile(warmupWorkspace);
        DeleteWorkspaceProfile(workspace);
    }

    void DeleteWorkspaceProfile(string directory)
    {
        if (directory == null) return;
        try
        {
            File.Delete(Path.Combine(directory, ProfileName));
            Directory.Delete(directory);
        }
        catch (DirectoryNotFoundException) { }
        catch (IOException error) { log(error.Message); }
        catch (UnauthorizedAccessException error) { log(error.Message); }
    }

    static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit(3000);
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
}
