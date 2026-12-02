using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.AgentCli;

/// <summary>
/// `bridge` — command-line client for the AI Browser Bridge loopback API, designed for coding agents (Claude Code, Codex).
/// Output is JSON on stdout; diagnostics go to stderr. The bearer token is stored with Windows DPAPI (current user)
/// and is never printed, logged, or accepted on the command line.
/// </summary>
public static class Program
{
    public static class Exit
    {
        public const int Ok = 0, Error = 1, Usage = 2, NotRunning = 3, Unauthorized = 4, Denied = 5, Pending = 6, Failed = 7, Stale = 8, Timeout = 9, Cancelled = 10;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> Main(string[] argv)
    {
        // MCP server mode: stdout carries only JSON-RPC (UTF-8, no BOM); diagnostics go to stderr.
        if (argv.Length > 0 && argv[0] == "mcp") return await RunMcp();
        Console.OutputEncoding = Encoding.UTF8;
        if (argv.Length == 0 || argv[0] is "-h" or "--help" or "help") { PrintHelp(); return argv.Length == 0 ? Exit.Usage : Exit.Ok; }
        var args = new Args(argv.Skip(1).ToArray());
        try
        {
            var cli = new Cli(args);
            return argv[0] switch
            {
                "pair" => await cli.Pair(),
                "unpair" => cli.Unpair(),
                "health" => await cli.Get("/health", auth: false),
                "status" => await cli.Get("/status"),
                "tabs" => await cli.Get("/tabs"),
                "new-tab" => await cli.Post("/tabs", new JsonObject { ["url"] = args.Positional(0) ?? args.Opt("url"), ["taskId"] = args.Opt("task") ?? TokenStore.CurrentTask }, action: true),
                "snapshot" => await cli.Get($"/tabs/{await cli.Tab()}/snapshot" + Q(("maxText", args.Opt("max-text")))),
                "html" => await cli.Get($"/tabs/{await cli.Tab()}/html"),
                "network" => await cli.Get($"/tabs/{await cli.Tab()}/network" + Q(("filter", args.Opt("filter")), ("max", args.Opt("max")))),
                "console" => await cli.Get($"/tabs/{await cli.Tab()}/console" + Q(("max", args.Opt("max")))),
                "tables" => await cli.Get($"/tabs/{await cli.Tab()}/tables" + Q(("maxRows", args.Opt("max-rows")), ("index", args.Opt("index")))),
                "screenshot" => await cli.Screenshot(),
                "navigate" => await cli.Act("navigate", new JsonObject { ["url"] = args.Positional(0) ?? throw new UsageException("navigate <url>") }),
                "back" => await cli.Act("back", []),
                "forward" => await cli.Act("forward", []),
                "reload" => await cli.Act("reload", []),
                "close-tab" => args.Opt("tab") is null ? throw new UsageException("close-tab --tab <id>  (ids from: bridge tabs)") : await cli.Act("close", []),
                "click" => await cli.Act("click", new JsonObject { ["target"] = cli.Target(required: true) }),
                "dblclick" => await cli.Act("doubleClick", new JsonObject { ["target"] = cli.Target(required: true) }),
                "rightclick" => await cli.Act("rightClick", new JsonObject { ["target"] = cli.Target(required: true) }),
                "hover" => await cli.Act("hover", new JsonObject { ["target"] = cli.Target(required: true) }),
                "dialog" => args.Positional(0) switch
                {
                    "accept" => await cli.Act("dialog", new JsonObject { ["accept"] = true, ["value"] = args.Opt("text") }),
                    "dismiss" => args.Opt("text") is not null ? throw new UsageException("--text only goes with dialog accept.") : await cli.Act("dialog", new JsonObject { ["accept"] = false }),
                    _ => throw new UsageException("dialog accept [--text \"answer\"] | dialog dismiss   (answers the page's open alert/confirm/prompt; see 'dialog' in snapshot)"),
                },
                "drag" => await cli.Act("drag", new JsonObject { ["target"] = cli.Target(required: true), ["destination"] = cli.Target(required: true, prefix: "to-") }),
                "upload" => await cli.Act("upload", new JsonObject { ["target"] = cli.Target(required: true), ["files"] = cli.Files() }),
                "fill" => await cli.Act("fill", new JsonObject { ["target"] = cli.Target(required: true), ["value"] = cli.Value() }),
                "choose" => await cli.Act("choose", new JsonObject { ["target"] = cli.Target(required: true), ["value"] = cli.Value() }),
                "select" => await cli.Act("select", new JsonObject { ["target"] = cli.Target(required: true), ["values"] = new JsonArray(cli.Values()) }),
                "key" => await cli.Act("key", new JsonObject
                {
                    ["key"] = args.Positional(0) ?? throw new UsageException("key <Key> e.g. Enter, Tab, Escape, a"),
                    ["target"] = cli.Target(required: false), ["modifiers"] = args.Opt("modifiers") is { } m ? new JsonArray(m.Split(',').Select(x => (JsonNode)x.Trim()).ToArray()) : null,
                }),
                "scroll" => await cli.Act("scroll", new JsonObject { ["target"] = cli.Target(required: false), ["deltaY"] = args.Double("dy") ?? 600, ["deltaX"] = args.Double("dx") ?? 0 }),
                "wait" => await cli.Act("wait", new JsonObject
                {
                    ["wait"] = new JsonObject
                    {
                        ["textContains"] = args.Opt("text-contains"), ["urlContains"] = args.Opt("url-contains"), ["state"] = args.Opt("state"),
                        ["element"] = cli.Target(required: false), ["gone"] = args.Flag("gone"),
                    },
                    ["timeoutMs"] = args.Int("timeout-ms"),
                }),
                "inspect" => await cli.Act("inspect", new JsonObject { ["target"] = cli.Target(required: true) }),
                "action" => await cli.RawAction(),
                "action-status" => await cli.ActionStatus(),
                "cancel" => await cli.Post($"/actions/{Id(args)}/cancel", new JsonObject()),
                "task-start" => await cli.StartTask(new JsonObject
                {
                    ["goal"] = args.Positional(0) ?? args.Opt("goal") ?? throw new UsageException("task-start <goal>"),
                    ["origins"] = args.Opt("origins") is { } o ? new JsonArray(o.Split(',').Select(x => (JsonNode)x.Trim()).ToArray()) : null,
                }),
                "task-status" => await cli.Get($"/tasks/{args.Positional(0) ?? args.Opt("id") ?? TokenStore.CurrentTask ?? throw new UsageException("task-status <id>")}"),
                "task-complete" => await cli.CompleteTask(args.Positional(0) ?? args.Opt("id") ?? TokenStore.CurrentTask ?? throw new UsageException("task-complete <id>"),
                    new JsonObject { ["summary"] = args.Opt("summary"), ["cancelled"] = args.Flag("cancelled") }),
                "ask" => await cli.Ask(),
                "say" => await cli.Post("/operator/messages", new JsonObject
                {
                    ["text"] = args.Positional(0) ?? throw new UsageException("say <text>"), ["kind"] = args.Opt("kind") ?? "info", ["taskId"] = args.Opt("task"), ["actionId"] = args.Opt("action"),
                }),
                "messages" => await cli.Get("/operator/messages" + Q(("since", args.Opt("since")), ("actionId", args.Opt("action")))),
                "question-status" => await cli.Get($"/operator/questions/{Id(args)}"),
                "knowledge-search" => await cli.Get("/knowledge/search" + Q(("q", args.Positional(0) ?? args.Opt("q")), ("application", args.Opt("application")), ("tags", args.Opt("tags")),
                    ("includeDrafts", args.Flag("include-drafts") ? "true" : null), ("limit", args.Opt("limit")))),
                "knowledge-get" => await cli.Get($"/knowledge/{Uri.EscapeDataString(Id(args))}" + Q(("version", args.Opt("version")), ("includeDrafts", args.Flag("include-drafts") ? "true" : null))),
                "knowledge-propose" => await cli.Post("/knowledge/proposals", ReadJsonFile(args.Opt("file") ?? args.Positional(0) ?? throw new UsageException("knowledge-propose --file proposal.json"))),
                "proposal-status" => await cli.Get($"/knowledge/proposals/{Id(args)}"),
                "recordings" => await cli.Get("/recordings"),
                "recording-get" => await cli.Get($"/recordings/{Id(args)}"),
                "replay" => await cli.Replay(),
                "events" => await cli.Events(),
                _ => throw new UsageException($"Unknown command '{argv[0]}'. Run 'bridge help'."),
            };
        }
        catch (UsageException ex)
        {
            WriteError("USAGE", ex.Message);
            return Exit.Usage;
        }
        catch (HttpRequestException ex)
        {
            WriteError("BRIDGE_NOT_RUNNING", "Cannot reach the AI Browser Bridge API on loopback. Is the desktop app running? " + ex.Message);
            return Exit.NotRunning;
        }
        catch (TaskCanceledException)
        {
            WriteError("TIMEOUT", "The request timed out.");
            return Exit.Timeout;
        }
        catch (NotPairedException ex)
        {
            WriteError("NOT_PAIRED", ex.Message);
            return Exit.Unauthorized;
        }
    }

    private static async Task<int> RunMcp()
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        var version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0";
        Console.Error.WriteLine($"AI Browser Bridge MCP server {version} (token slot '{TokenStore.Slot}', data folder {TokenStore.DataRoot})");
        await new Mcp.McpServer(new CliMcpBackend(), input, output, version).RunAsync();
        return Exit.Ok;
    }

    internal static string Id(Args a) => a.Positional(0) ?? a.Opt("id") ?? throw new UsageException("An id argument is required.");

    internal static string Q(params (string Key, string? Value)[] items)
    {
        var parts = items.Where(i => !string.IsNullOrEmpty(i.Value)).Select(i => $"{i.Key}={Uri.EscapeDataString(i.Value!)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }

    private static JsonObject ReadJsonFile(string path)
    {
        var text = path == "-" ? Console.In.ReadToEnd() : File.ReadAllText(path);
        return JsonNode.Parse(text) as JsonObject ?? throw new UsageException("The file must contain a JSON object.");
    }

    internal static void WriteJson(JsonNode? node) => Console.Out.WriteLine(node?.ToJsonString(Json) ?? "null");

    internal static void WriteError(string code, string message) =>
        WriteJson(new JsonObject { ["status"] = "failed", ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    private static void PrintHelp() => Console.Out.WriteLine("""
        bridge - AI Browser Bridge agent CLI (JSON on stdout; exit code reflects outcome)

        MCP server (stdio) for agents that support MCP; same token slot, policy and approvals as the commands:
          bridge mcp

        Pairing (once per agent; the operator approves the code in the desktop app):
          bridge pair [--name <agent name>] [--scopes browser:read,browser:act,operator,knowledge:read,knowledge:propose,recordings:read]
          bridge unpair                      delete the locally stored token
        Observe:
          bridge status | tabs | health
          bridge snapshot [--tab <id>] [--max-text <n>]     page text + interactive elements (untrusted content)
          bridge html | network [--filter s] | console [--tab <id>]
          bridge tables [--tab <id>] [--max-rows 100] [--index n]   tables and grids as rows of text (untrusted content)
          bridge screenshot [--tab <id>] --out <file.png>
          bridge recordings | recording-get <id>
          bridge replay <recordingId> [--inputs "Field=value;Other field=value"] [--inputs-file f.json] [--from N] [--dry-run]
                                runs a recording again step by step; each step is a normal action, approved as usual.
                                Sign-in and secret values are left to the operator, who answers 'done' in the app.
          bridge knowledge-search <query> [--application a] [--tags t1,t2] [--include-drafts]
          bridge knowledge-get <procedureId> [--version n]
        Tasks (required before any action):
          bridge task-start "<goal>" [--origins https://a,https://b]
          bridge task-status [<id>] | task-complete [<id>] [--summary s] [--cancelled]
          (the CLI remembers the task from task-start and uses it when --task is omitted)
        Act (all pass policy; may wait for operator approval):
          bridge navigate <url> | back | forward | reload        [--task <id>] [--tab <id>]
          bridge hover <target> | dblclick <target> | rightclick <target>
          bridge drag <target> --to-ref g4:e9 | --to-label/--to-name/--to-role/--to-text/--to-css/--to-testid   (drop target)
          bridge upload <target> (--file <path> | --files "a.pdf;b.pdf")   always needs approval; files from Documents,
                                Desktop, Downloads or the bridge's uploads folder only
          bridge close-tab --tab <id>          tabs you or the page opened close without approval; the last tab stays open
          bridge dialog accept [--text "answer"] | dialog dismiss     answer the page's alert/confirm/prompt/leave-page
                                dialog (shown in snapshot as "dialog"; the page is paused until it's answered)
          bridge click  <target>                                [--task <id>]
          bridge fill   <target> (--value <v> | --value-stdin)   (use --value-stdin for anything sensitive)
          bridge select <target> --value <v>[,<v2>]
          bridge choose <target> --value "<option text>"   custom dropdowns (type-ahead boxes, pickers, menus built from
                                divs): opens it, picks the option by its text, reports what it shows (verified)
          bridge key <Enter|Tab|Escape|a...> [<target>] [--modifiers Control,Shift]
          bridge scroll [<target>] [--dy 600] | wait [--text-contains s] [--url-contains s] [--state load|idle] [<target>] [--gone]
          bridge inspect <target>
          bridge action --file action.json      raw typed action (see docs/api.md)
          common: --intent "<why>"  --idempotency-key <k>  --expected-generation <n>  --wait <seconds, default 120; 0 = do not wait>
          target: --ref g3:e12 | --role button --name "Save" | --label "Last name" | --testid id | --css sel | --text "..." [--index n] | --x n --y n
          bridge action-status <id> [--wait <s>] | cancel <id>
        Operator:
          bridge ask "<question>" [--options yes,no] [--kind question|clarification|confirmation|blocker] [--wait <s>]
          bridge say "<text>" [--kind info|progress|blocker] | messages [--since <iso>] | question-status <id>
          bridge knowledge-propose --file proposal.json | proposal-status <id>
          bridge events [--max <n>] [--seconds <s>]    stream server events as JSON lines

        Exit codes: 0 ok, 1 error, 2 usage, 3 bridge not running, 4 unauthorized/not paired, 5 denied,
                    6 pending approval / awaiting operator, 7 failed, 8 stale page state, 9 timeout, 10 cancelled.
        Environment: AIBB_DATA_DIR (data folder), AIBB_AGENT (token slot name, default "default").
        """);
}

public sealed class UsageException(string message) : Exception(message);
public sealed class NotPairedException(string message) : Exception(message);

/// <summary>Tiny argument parser: positionals plus --name value / --flag.</summary>
public sealed class Args
{
    private readonly List<string> _positional = [];
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Flags = ["gone", "cancelled", "include-drafts", "value-stdin", "no-wait", "dry-run"];

    public Args(string[] argv)
    {
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a.StartsWith("--"))
            {
                var name = a[2..];
                string? value = null;
                var eq = name.IndexOf('=');
                if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                else if (!Flags.Contains(name) && i + 1 < argv.Length) value = argv[++i];
                _options[name] = value ?? "true";
            }
            else _positional.Add(a);
        }
    }

    public string? Positional(int i) => i < _positional.Count ? _positional[i] : null;
    public string? Opt(string name) => _options.TryGetValue(name, out var v) ? v : null;
    public bool Has(string name) => _options.ContainsKey(name);
    public bool Flag(string name) => _options.TryGetValue(name, out var v) && v is "true" or "1" or "yes";
    public int? Int(string name) => Opt(name) is { } v ? int.TryParse(v, out var i) ? i : throw new UsageException($"--{name} must be an integer") : null;
    public double? Double(string name) => Opt(name) is { } v ? double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : throw new UsageException($"--{name} must be a number") : null;
}

/// <summary>DPAPI-protected token storage under the bridge data folder (current user only).</summary>
public static class TokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AiBrowserBridge.AgentToken.v1");

    /// <summary>Same resolution as the desktop app (env var, portable folder, %LOCALAPPDATA%).</summary>
    public static string DataRoot => Bridge.Shared.DataRootResolver.Current;

    public static string Slot => Environment.GetEnvironmentVariable("AIBB_AGENT") is { Length: > 0 } s && s.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ? s : "default";

    public static string FilePath => Path.Combine(DataRoot, "secrets", $"agent-{Slot}.token");

    public static void Save(string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(FilePath, blob);
    }

    public static string? Load()
    {
        if (!File.Exists(FilePath)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Id of the task last started by this slot (not secret); used when --task is omitted.</summary>
    public static string? CurrentTask
    {
        get => File.Exists(TaskFile) ? File.ReadAllText(TaskFile).Trim() is { Length: > 0 } t ? t : null : null;
        set
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TaskFile)!);
            if (value is null) { if (File.Exists(TaskFile)) File.Delete(TaskFile); }
            else File.WriteAllText(TaskFile, value);
        }
    }

    private static string TaskFile => Path.Combine(DataRoot, "secrets", $"agent-{Slot}.task");

    public static bool Delete()
    {
        if (!File.Exists(FilePath)) return false;
        File.Delete(FilePath);
        return true;
    }
}

internal sealed class Cli
{
    private readonly Args _a;
    private readonly HttpClient _http;

    public Cli(Args a)
    {
        _a = a;
        _http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(DiscoverBaseUrl() + "/api/v1/"), Timeout = TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("aibb-cli/1.0");
    }

    /// <summary>Reads the discovery file written by the desktop app (port only; never a token). Loopback is enforced.</summary>
    internal static string DiscoverBaseUrl()
    {
        var port = 9876;
        try
        {
            var path = Path.Combine(TokenStore.DataRoot, "bridge.discovery.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var v) && v is > 0 and < 65536) port = v;
            }
        }
        catch (Exception) { }
        return $"http://127.0.0.1:{port}";
    }

    private void Authorize(HttpRequestMessage req)
    {
        var token = TokenStore.Load() ?? throw new NotPairedException($"No agent token found for slot '{TokenStore.Slot}'. Run 'bridge pair' and ask the operator to approve the code.");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> Send(HttpMethod method, string path, JsonNode? body = null, bool auth = true, Dictionary<string, string>? headers = null)
    {
        using var req = new HttpRequestMessage(method, path.TrimStart('/'));
        if (auth) Authorize(req);
        if (headers is not null) foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        if (body is not null) req.Content = new StringContent(StripNulls(body).ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        JsonNode? node;
        try { node = text.Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { node = new JsonObject { ["status"] = "failed", ["error"] = new JsonObject { ["code"] = "BAD_RESPONSE", ["message"] = Truncate(text, 500) } }; }
        return (res.StatusCode, node);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    private static JsonNode StripNulls(JsonNode node)
    {
        if (node is JsonObject o)
        {
            foreach (var k in o.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) o.Remove(k);
            foreach (var kv in o.ToList()) if (kv.Value is not null) StripNulls(kv.Value);
        }
        return node;
    }

    public static int ExitFor(HttpStatusCode code, JsonNode? body)
    {
        var status = body?["status"]?.GetValue<string>();
        var error = body?["error"]?["code"]?.GetValue<string>();
        if (code == HttpStatusCode.Unauthorized) return Program.Exit.Unauthorized;
        return status switch
        {
            "completed" => Program.Exit.Ok,
            "pendingApproval" or "awaitingOperator" or "executing" => Program.Exit.Pending,
            "denied" => Program.Exit.Denied,
            "cancelled" => Program.Exit.Cancelled,
            _ when error is "STALE_STATE" or "STALE_ELEMENT" => Program.Exit.Stale,
            _ when error is "TIMEOUT" || code == HttpStatusCode.GatewayTimeout => Program.Exit.Timeout,
            // GET /actions/{id} answers 200 with status "failed": the action failed even though the HTTP call worked.
            "failed" => Program.Exit.Failed,
            _ when (int)code is >= 200 and < 300 => Program.Exit.Ok,
            _ when code == HttpStatusCode.Forbidden => Program.Exit.Denied,
            _ => Program.Exit.Failed,
        };
    }

    private static int Emit(HttpStatusCode code, JsonNode? body)
    {
        Program.WriteJson(body);
        return ExitFor(code, body);
    }

    public async Task<int> Get(string path, bool auth = true) { var (c, b) = await Send(HttpMethod.Get, path, auth: auth); return Emit(c, b); }

    public async Task<int> Post(string path, JsonObject body, bool action = false)
    {
        var (c, b) = await Send(HttpMethod.Post, path, body);
        if (action && b?["actionId"]?.GetValue<string>() is { } id && b["status"]?.GetValue<string>() is "pendingApproval" or "awaitingOperator" or "executing")
            return await WaitForAction(id, c, b);
        return Emit(c, b);
    }

    /// <summary>The tab to use: --tab, else the active tab reported by the bridge.</summary>
    public async Task<string> Tab()
    {
        if (_a.Opt("tab") is { } t) return Uri.EscapeDataString(t);
        var (c, b) = await Send(HttpMethod.Get, "/tabs");
        var tabs = b?["result"] as JsonArray;
        var active = tabs?.FirstOrDefault(x => x?["isActive"]?.GetValue<bool>() == true) ?? tabs?.FirstOrDefault();
        return active?["tabId"]?.GetValue<string>() ?? throw new UsageException(c == HttpStatusCode.Unauthorized ? "Unauthorized: pair first." : "No tab is open; pass --tab or open one.");
    }

    public JsonObject? Target(bool required, string prefix = "")
    {
        var t = new JsonObject
        {
            ["ref"] = _a.Opt(prefix + "ref"), ["role"] = _a.Opt(prefix + "role"), ["name"] = _a.Opt(prefix + "name"), ["label"] = _a.Opt(prefix + "label"),
            ["testId"] = _a.Opt(prefix + "testid"), ["css"] = _a.Opt(prefix + "css"), ["text"] = _a.Opt(prefix + "text"), ["index"] = _a.Int(prefix + "index"),
        };
        if (prefix.Length == 0) { t["x"] = _a.Double("x"); t["y"] = _a.Double("y"); }
        StripNulls(t);
        if (t.Count == 0)
        {
            if (required)
                throw new UsageException(prefix.Length == 0
                    ? "A target is required: --ref, --role/--name, --label, --testid, --css, --text or --x/--y."
                    : $"A drop target is required: --{prefix}ref, --{prefix}role/--{prefix}name, --{prefix}label, --{prefix}testid, --{prefix}css or --{prefix}text.");
            return null;
        }
        return t;
    }

    /// <summary>--file &lt;path&gt; or --files "a.pdf;b.pdf"; relative paths are made absolute from the current folder.</summary>
    public JsonArray Files()
    {
        var list = new List<string>();
        if (_a.Opt("file") is { } one) list.Add(one);
        if (_a.Opt("files") is { } many) list.AddRange(many.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (list.Count == 0) throw new UsageException("upload needs --file <path> or --files \"a.pdf;b.pdf\".");
        return new JsonArray(list.Select(f => (JsonNode)Path.GetFullPath(f)).ToArray());
    }

    public string Value()
    {
        if (_a.Flag("value-stdin")) return Console.In.ReadToEnd().TrimEnd('\r', '\n');
        return _a.Opt("value") ?? throw new UsageException("--value <text> or --value-stdin is required.");
    }

    public JsonNode[] Values() => Value().Split(',').Select(v => (JsonNode)JsonValue.Create(v.Trim())!).ToArray();

    public async Task<int> Act(string type, JsonObject fields)
    {
        fields["type"] = type;
        fields["tabId"] = _a.Opt("tab");
        fields["taskId"] = _a.Opt("task") ?? TokenStore.CurrentTask;
        fields["intent"] = _a.Opt("intent");
        fields["expectedDocumentGeneration"] = _a.Int("expected-generation");
        fields["timeoutMs"] ??= _a.Int("timeout-ms");
        var key = _a.Opt("idempotency-key") ?? Guid.NewGuid().ToString("N");
        var (c, b) = await Send(HttpMethod.Post, "/actions", fields, headers: new() { ["Idempotency-Key"] = key });
        var status = b?["status"]?.GetValue<string>();
        if (status is "pendingApproval" or "awaitingOperator" or "executing" && b?["actionId"]?.GetValue<string>() is { } id)
        {
            if (WaitSeconds() <= 0)
            {
                Console.Error.WriteLine($"Not waiting. Check later with: bridge action-status {id} --wait 300");
                return Emit(c, b);
            }
            if (status == "pendingApproval") Console.Error.WriteLine($"Waiting for operator approval of {id} in the AI Browser Bridge window...");
            return await WaitForAction(id, c, b);
        }
        return Emit(c, b);
    }

    public async Task<int> StartTask(JsonObject body)
    {
        var (c, b) = await Send(HttpMethod.Post, "/tasks", body);
        if (b?["status"]?.GetValue<string>() == "completed" && b["result"]?["id"]?.GetValue<string>() is { } id) TokenStore.CurrentTask = id;
        return Emit(c, b);
    }

    public async Task<int> CompleteTask(string id, JsonObject body)
    {
        var (c, b) = await Send(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(id)}/complete", body);
        if (TokenStore.CurrentTask == id && (int)c < 500) TokenStore.CurrentTask = null;
        return Emit(c, b);
    }

    public async Task<int> RawAction()
    {
        var body = ReadJson(_a.Opt("file") ?? _a.Positional(0) ?? throw new UsageException("action --file action.json"));
        var type = body["type"]?.GetValue<string>() ?? throw new UsageException("The action JSON needs a 'type'.");
        body.Remove("type");
        return await Act(type, body);
    }

    private static JsonObject ReadJson(string path)
    {
        var text = path == "-" ? Console.In.ReadToEnd() : File.ReadAllText(path);
        return JsonNode.Parse(text) as JsonObject ?? throw new UsageException("Expected a JSON object.");
    }

    private int WaitSeconds() => _a.Flag("no-wait") ? 0 : _a.Int("wait") ?? 120;

    private async Task<int> WaitForAction(string id, HttpStatusCode code, JsonNode? body)
    {
        (code, body) = await PollAction(id, code, body);
        return Emit(code, body);
    }

    private async Task<(HttpStatusCode, JsonNode?)> PollAction(string id, HttpStatusCode code, JsonNode? body)
    {
        var deadline = DateTime.UtcNow.AddSeconds(WaitSeconds());
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            (code, body) = await Send(HttpMethod.Get, $"/actions/{Uri.EscapeDataString(id)}");
            if (body?["status"]?.GetValue<string>() is not ("pendingApproval" or "awaitingOperator" or "executing")) break;
        }
        return (code, body);
    }

    /// <summary>
    /// Replays a recording step by step. Each action step is submitted as an ordinary action (the operator approves it
    /// as usual); operator steps are asked in the app and the replay waits for "done". Stops at the first step that
    /// doesn't complete and says how to resume.
    /// </summary>
    public async Task<int> Replay()
    {
        var id = _a.Positional(0) ?? _a.Opt("id") ?? throw new UsageException("replay <recordingId> [--inputs \"Field=value;Other field=value\"] [--inputs-file f.json] [--from N] [--dry-run]");
        var inputs = new JsonObject();
        if (_a.Opt("inputs-file") is { } file)
            foreach (var (k, v) in ReadJson(file)) inputs[k] = v is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : v?.ToJsonString();
        if (_a.Opt("inputs") is { } list)
            foreach (var pair in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) throw new UsageException($"--inputs takes \"Field=value;Other field=value\"; '{pair}' has no field name.");
                inputs[pair[..eq].Trim()] = pair[(eq + 1)..];
            }
        var (c, b) = await Send(HttpMethod.Post, $"/recordings/{Uri.EscapeDataString(id)}/replay-plan", new JsonObject { ["inputs"] = inputs });
        if (b?["status"]?.GetValue<string>() != "completed" || _a.Flag("dry-run")) return Emit(c, b);
        var plan = b["result"]!;
        if (plan["unknownInputs"] is JsonArray { Count: > 0 } unknown)
            throw new UsageException($"These inputs match no recorded field: {string.Join(", ", unknown)}. See the field names with: bridge replay {id} --dry-run");
        var name = plan["name"]?.GetValue<string>() ?? id;
        var steps = (plan["steps"] as JsonArray ?? []).Select(s => s!).ToList();
        if (steps.Count == 0) throw new UsageException("This recording has no steps that can be replayed.");
        var from = _a.Int("from") ?? 1;
        if (from < 1 || from > steps.Count) throw new UsageException($"--from must be between 1 and {steps.Count}.");

        var task = _a.Opt("task") ?? TokenStore.CurrentTask;
        var ownTask = false;
        if (task is null)
        {
            var (tc, tb) = await Send(HttpMethod.Post, "/tasks", new JsonObject { ["goal"] = Truncate($"Replay the recording '{name}'", 300) });
            task = tb?["result"]?["id"]?.GetValue<string>();
            if (task is null) return Emit(tc, tb);
            ownTask = true;
        }

        var ran = new JsonArray();
        async Task<int> Stop(int n, string summary, HttpStatusCode code, JsonNode? body, string reason)
        {
            if (ownTask) await Send(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(task)}/complete", new JsonObject { ["cancelled"] = true, ["summary"] = Truncate($"Replay stopped at step {n}: {reason}", 1000) });
            var outBody = body is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject { ["status"] = "failed" };
            outBody["replay"] = new JsonObject
            {
                ["recordingId"] = id, ["stoppedAt"] = n, ["step"] = summary, ["reason"] = reason, ["ran"] = ran.DeepClone(),
                ["resume"] = $"bridge replay {id} --from {n}" + (inputs.Count > 0 ? " (with the same --inputs)" : ""),
            };
            Console.Error.WriteLine($"Replay stopped at step {n}: {reason}");
            return Emit(code, outBody);
        }

        var operatorWait = _a.Int("operator-wait") ?? 900;
        foreach (var step in steps)
        {
            var n = step["number"]!.GetValue<int>();
            if (n < from) continue;
            var summary = step["summary"]?.GetValue<string>() ?? "";
            var note = step["note"]?.GetValue<string>();
            Console.Error.WriteLine($"Step {n}/{steps.Count}: {summary}" + (note is null ? "" : $"  ({note})"));
            if (step["kind"]?.GetValue<string>() == "operator")
            {
                var text = $"Replay of '{name}', step {n} of {steps.Count}: {summary}" + (note is null ? "" : $" Note: {note}") +
                           " Answer 'done' when you've done it, or 'stop' to end the replay.";
                var (qc, qb) = await Send(HttpMethod.Post, "/operator/questions", new JsonObject
                {
                    ["text"] = Truncate(text, 2000), ["kind"] = "question", ["taskId"] = task, ["timeoutSeconds"] = operatorWait,
                });
                var qid = qb?["result"]?["id"]?.GetValue<string>();
                if (qid is null) return await Stop(n, summary, qc, qb, "the question to the operator couldn't be asked");
                Console.Error.WriteLine("Waiting for the operator to do this step and answer in the AI Browser Bridge window...");
                var deadline = DateTime.UtcNow.AddSeconds(operatorWait + 5);
                string? state = "open";
                while (state == "open" && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1500);
                    (qc, qb) = await Send(HttpMethod.Get, $"/operator/questions/{qid}");
                    state = qb?["result"]?["state"]?.GetValue<string>();
                }
                var answer = qb?["result"]?["answer"]?.GetValue<string>()?.Trim() ?? "";
                if (state != "answered" || answer.StartsWith("stop", StringComparison.OrdinalIgnoreCase) || answer.StartsWith("no", StringComparison.OrdinalIgnoreCase))
                    return await Stop(n, summary, qc, new JsonObject
                    {
                        ["status"] = "cancelled",
                        ["error"] = new JsonObject { ["code"] = "REPLAY_STOPPED", ["message"] = $"The operator didn't confirm this step (state: {state}; answer: '{Truncate(answer, 100)}')." },
                    }, "the operator didn't confirm it");
                ran.Add(n);
                continue;
            }
            var fields = (JsonObject)step["action"]!.DeepClone();
            fields["taskId"] = task;
            fields["tabId"] = _a.Opt("tab");
            fields["intent"] = Truncate($"Replay '{name}' step {n}/{steps.Count}: {summary}", 500);
            var (ac, ab) = await Send(HttpMethod.Post, "/actions", fields, headers: new() { ["Idempotency-Key"] = Guid.NewGuid().ToString("N") });
            if (ab?["actionId"]?.GetValue<string>() is { } actionId && ab["status"]?.GetValue<string>() is "pendingApproval" or "awaitingOperator" or "executing")
            {
                if (ab["status"]?.GetValue<string>() == "pendingApproval") Console.Error.WriteLine($"Waiting for operator approval of {actionId}...");
                (ac, ab) = await PollAction(actionId, ac, ab);
            }
            if (ab?["status"]?.GetValue<string>() != "completed")
                return await Stop(n, summary, ac, ab, ab?["error"]?["message"]?.GetValue<string>() ?? ab?["status"]?.GetValue<string>() ?? "the action didn't complete");
            ran.Add(n);
        }

        if (ownTask) await Send(HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(task)}/complete", new JsonObject { ["summary"] = Truncate($"Replayed '{name}': {ran.Count} steps.", 1000) });
        return Emit(HttpStatusCode.OK, new JsonObject
        {
            ["status"] = "completed",
            ["result"] = new JsonObject
            {
                ["recordingId"] = id, ["name"] = name, ["steps"] = steps.Count, ["ran"] = ran, ["taskId"] = task,
                ["verify"] = "Check the outcome with a snapshot: replay repeats the steps, it doesn't confirm the result.",
            },
        });
    }

    public async Task<int> ActionStatus()
    {
        var id = Program.Id(_a);
        var (c, b) = await Send(HttpMethod.Get, $"/actions/{Uri.EscapeDataString(id)}");
        if (_a.Int("wait") is > 0 && b?["status"]?.GetValue<string>() is "pendingApproval" or "awaitingOperator" or "executing") return await WaitForAction(id, c, b);
        return Emit(c, b);
    }

    public async Task<int> Screenshot()
    {
        var outPath = _a.Opt("out") ?? throw new UsageException("screenshot --out <file.png>");
        var tab = await Tab();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"tabs/{tab}/screenshot");
        Authorize(req);
        using var res = await _http.SendAsync(req);
        if (res.Content.Headers.ContentType?.MediaType == "image/png")
        {
            var bytes = await res.Content.ReadAsByteArrayAsync();
            await File.WriteAllBytesAsync(outPath, bytes);
            Program.WriteJson(new JsonObject { ["status"] = "completed", ["result"] = new JsonObject { ["path"] = Path.GetFullPath(outPath), ["bytes"] = bytes.Length } });
            return Program.Exit.Ok;
        }
        var text = await res.Content.ReadAsStringAsync();
        var node = JsonNode.Parse(text);
        return Emit(res.StatusCode, node);
    }

    public async Task<int> Ask()
    {
        var text = _a.Positional(0) ?? throw new UsageException("ask \"<question>\"");
        var body = new JsonObject
        {
            ["text"] = text, ["kind"] = _a.Opt("kind") ?? "question", ["taskId"] = _a.Opt("task"), ["actionId"] = _a.Opt("action"),
            ["options"] = _a.Opt("options") is { } o ? new JsonArray(o.Split(',').Select(x => (JsonNode)x.Trim()).ToArray()) : null,
            ["timeoutSeconds"] = _a.Int("timeout"),
        };
        var (c, b) = await Send(HttpMethod.Post, "/operator/questions", body);
        var id = b?["result"]?["id"]?.GetValue<string>();
        var wait = _a.Int("wait") ?? 300;
        if (id is null || wait <= 0) return Emit(c, b);
        Console.Error.WriteLine("Waiting for the operator's answer...");
        var deadline = DateTime.UtcNow.AddSeconds(wait);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1500);
            (c, b) = await Send(HttpMethod.Get, $"/operator/questions/{id}");
            if (b?["result"]?["state"]?.GetValue<string>() is { } s && s != "open") break;
        }
        return Emit(c, b);
    }

    public async Task<int> Events()
    {
        var max = _a.Int("max") ?? int.MaxValue;
        var seconds = _a.Int("seconds") ?? 0;
        using var req = new HttpRequestMessage(HttpMethod.Get, "events");
        Authorize(req);
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (_a.Opt("last-event-id") is { } last) req.Headers.TryAddWithoutValidation("Last-Event-ID", last);
        using var cts = seconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(seconds)) : new CancellationTokenSource();
        _http.Timeout = Timeout.InfiniteTimeSpan;
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!res.IsSuccessStatusCode) return Emit(res.StatusCode, JsonNode.Parse(await res.Content.ReadAsStringAsync()));
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        var count = 0;
        string? id = null, type = null;
        try
        {
            while (count < max && await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.StartsWith("id:")) id = line[3..].Trim();
                else if (line.StartsWith("event:")) type = line[6..].Trim();
                else if (line.StartsWith("data:"))
                {
                    var data = line[5..].Trim();
                    JsonNode? parsed;
                    try { parsed = JsonNode.Parse(data); } catch (JsonException) { parsed = data; }
                    Console.Out.WriteLine(new JsonObject { ["id"] = id, ["type"] = type, ["data"] = parsed }.ToJsonString());
                    Console.Out.Flush();
                    count++;
                }
            }
        }
        catch (OperationCanceledException) { }
        return Program.Exit.Ok;
    }

    public async Task<int> Pair()
    {
        var name = _a.Opt("name") ?? $"agent-{Environment.UserName}";
        var scopes = (_a.Opt("scopes") ?? "browser:read,browser:act,operator,knowledge:read,knowledge:propose,recordings:read")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
        var (c, b) = await Send(HttpMethod.Post, "/pairing/requests",
            new JsonObject { ["agentName"] = name, ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode)s).ToArray()), ["pollSecretHash"] = hash }, auth: false);
        var id = b?["result"]?["pairingId"]?.GetValue<string>();
        var code = b?["result"]?["code"]?.GetValue<string>();
        if (id is null) return Emit(c, b);
        Console.Error.WriteLine($"Pairing code: {code}");
        Console.Error.WriteLine("Confirm this code in the AI Browser Bridge window (Diagnostics > Agents). Waiting...");
        var deadline = DateTime.UtcNow.AddSeconds(_a.Int("wait") ?? 300);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(2000);
            (c, b) = await Send(HttpMethod.Get, $"/pairing/requests/{id}", auth: false, headers: new() { ["X-Pairing-Secret"] = secret });
            var state = b?["result"]?["state"]?.GetValue<string>();
            if (state == "approved" && b?["result"]?["token"]?.GetValue<string>() is { } token)
            {
                TokenStore.Save(token);
                var result = (JsonObject)b!["result"]!.DeepClone();
                result.Remove("token"); // never print the token
                result["tokenStored"] = $"DPAPI (current user) slot '{TokenStore.Slot}'";
                Program.WriteJson(new JsonObject { ["status"] = "completed", ["result"] = result });
                return Program.Exit.Ok;
            }
            var status = b?["status"]?.GetValue<string>();
            if (status is "denied" or "cancelled" or "failed") return Emit(c, b);
        }
        Program.WriteError("TIMEOUT", "Pairing was not approved in time.");
        return Program.Exit.Timeout;
    }

    public int Unpair()
    {
        var deleted = TokenStore.Delete();
        Program.WriteJson(new JsonObject { ["status"] = "completed", ["result"] = new JsonObject { ["deleted"] = deleted, ["note"] = "Ask the operator to revoke the agent in the app as well." } });
        return Program.Exit.Ok;
    }
}

/// <summary>MCP backend for the real CLI: same discovery file, DPAPI token slot and current-task file as the commands.</summary>
internal sealed class CliMcpBackend : Mcp.IMcpBackend
{
    public string BaseUrl() => Cli.DiscoverBaseUrl();
    public string? LoadToken() => TokenStore.Load();
    public void SaveToken(string token) => TokenStore.Save(token);
    public string? CurrentTask { get => TokenStore.CurrentTask; set => TokenStore.CurrentTask = value; }
    public string Slot => TokenStore.Slot;
}
