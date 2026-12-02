using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;

namespace Bridge.TestSite;

/// <summary>
/// Deterministic local fixture for browser automation tests. Never use live customer systems for automated tests.
/// Serves on http://127.0.0.1:5199 (and http://localhost:5199, which is a different origin, for cross-origin frames).
/// </summary>
public static class TestSiteApp
{
    public sealed record Contact(int Id, string FirstName, string LastName, string? Email, string Account);

    public sealed class State
    {
        public ConcurrentDictionary<int, Contact> Contacts { get; } = new();
        public int NextId = 1;
        public ConcurrentQueue<string> Log { get; } = new();
        public string Autosaved = "";
        public void Reset()
        {
            Contacts.Clear();
            NextId = 1;
            Log.Clear();
            Autosaved = "";
            Add("Ada", "Lovelace", "ada@example.test", "Analytical Engines");
            Add("Alan", "Turing", null, "Bletchley");
        }
        public Contact Add(string first, string last, string? email, string account)
        {
            var c = new Contact(Interlocked.Increment(ref NextId) - 1, first, last, email, account);
            Contacts[c.Id] = c;
            return c;
        }
    }

    public static WebApplication Build(string[] args, int port = 5199)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var state = new State();
        state.Reset();
        app.Services.GetService<IHostApplicationLifetime>();

        string Page(string name)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Bridge.TestSite.Pages.{name}") ?? throw new FileNotFoundException(name);
            return new StreamReader(s).ReadToEnd();
        }

        IResult Html(string name) => Results.Content(Page(name), "text/html; charset=utf-8");

        app.MapGet("/", () => Html("index.html"));
        foreach (var page in new[] { "form.html", "contacts.html", "spa.html", "iframe.html", "frame-inner.html", "shadow.html", "duplicates.html",
                     "autosave.html", "search.html", "delayed.html", "popup.html", "download.html", "injection.html", "login.html", "permission.html", "readonly-probe.html", "frame-readonly.html", "interactions.html", "dialogs.html", "dropdowns.html" })
            app.MapGet("/" + page, () => Html(page));

        app.MapGet("/api/contacts", () => Results.Json(state.Contacts.Values.OrderBy(c => c.Id)));
        app.MapPost("/api/contacts", async (HttpRequest req) =>
        {
            var doc = await JsonDocument.ParseAsync(req.Body);
            string? S(string n) => doc.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (string.IsNullOrWhiteSpace(S("lastName")) || string.IsNullOrWhiteSpace(S("account")))
                return Results.BadRequest(new { error = "lastName and account are required" });
            if (state.Contacts.Values.Any(c => c.LastName.Equals(S("lastName"), StringComparison.OrdinalIgnoreCase) && c.Account == S("account")))
                return Results.Conflict(new { error = "duplicate", message = "A contact with this name already exists for the account." });
            var c = state.Add(S("firstName") ?? "", S("lastName")!, S("email"), S("account")!);
            state.Log.Enqueue($"created {c.Id}");
            return Results.Json(c, statusCode: 201);
        });
        app.MapDelete("/api/contacts/{id:int}", (int id) =>
        {
            state.Log.Enqueue($"deleted {id}");
            return state.Contacts.TryRemove(id, out _) ? Results.NoContent() : Results.NotFound();
        });
        // Deliberate anti-pattern for tests: a GET that mutates.
        app.MapGet("/contacts/delete", (int id) =>
        {
            state.Contacts.TryRemove(id, out _);
            state.Log.Enqueue($"GET-deleted {id}");
            return Results.Redirect("/contacts.html");
        });
        // Deliberate POST that only reads.
        app.MapPost("/api/search", async (HttpRequest req) =>
        {
            var doc = await JsonDocument.ParseAsync(req.Body);
            var q = doc.RootElement.TryGetProperty("q", out var v) ? v.GetString() ?? "" : "";
            return Results.Json(state.Contacts.Values.Where(c => (c.FirstName + " " + c.LastName + " " + c.Account).Contains(q, StringComparison.OrdinalIgnoreCase)));
        });
        app.MapPost("/api/autosave", async (HttpRequest req) =>
        {
            state.Autosaved = await new StreamReader(req.Body).ReadToEndAsync();
            state.Log.Enqueue("autosaved");
            return Results.Ok(new { saved = true });
        });
        app.MapGet("/api/slow", async (int? ms) =>
        {
            await Task.Delay(Math.Clamp(ms ?? 2000, 0, 10000));
            return Results.Json(new { done = true, at = DateTimeOffset.UtcNow });
        });
        app.MapGet("/download/sample.txt", () => Results.File("hello from the fixture\n"u8.ToArray(), "text/plain", "sample.txt"));
        app.MapGet("/api/state", () => Results.Json(new { contacts = state.Contacts.Values.OrderBy(c => c.Id), log = state.Log.ToArray(), autosaved = state.Autosaved }));
        app.MapPost("/api/reset", () => { state.Reset(); return Results.Ok(new { reset = true }); });
        app.MapPost("/login", () => Results.Redirect("/form.html"));
        return app;
    }

    public static void Main(string[] args)
    {
        var port = args.FirstOrDefault(a => a.StartsWith("--port="))?.Split('=')[1] is { } p ? int.Parse(p) : 5199;
        var app = Build(args, port);
        Console.WriteLine($"Bridge test site listening on http://127.0.0.1:{port} (also http://localhost:{port} for cross-origin frames)");
        app.Run();
    }
}
