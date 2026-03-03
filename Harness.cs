#:package Spectre.Console@0.54.0

using System.Diagnostics;
using System.Text;
using Spectre.Console;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;


var messageHistory = new List<ChatMessage>();

Console.WriteLine("Welcome to the Harness! What's on your mind?");
while (true)
{
    var rawUserMesage = GetUserResponse();
    if (string.IsNullOrWhiteSpace(rawUserMesage))
    {
        continue;
    }

    Console.WriteLine();
    messageHistory.Add(new ChatMessage("user", rawUserMesage));

    await RunAssistantTurnAsync(messageHistory);
}

static string GetUserResponse()
{
    var buffer = new StringBuilder();

    while (true)
    {
        var key = Console.ReadKey(intercept: true);

        // Submit
        if (key.Key == ConsoleKey.Enter && (key.Modifiers & ConsoleModifiers.Shift) == 0 &&
            (key.Modifiers & ConsoleModifiers.Control) == 0)
        {
            Console.WriteLine();
            return buffer.ToString();
        }

        // Newline (modifier-based)
        if (key.Key == ConsoleKey.Enter &&
            (((key.Modifiers & ConsoleModifiers.Shift) != 0) ||
             ((key.Modifiers & ConsoleModifiers.Control) != 0)))
        {
            buffer.AppendLine();
            Console.WriteLine();
            continue;
        }

        // Cancel
        if (key.Key == ConsoleKey.Escape)
        {
            Console.WriteLine();
            return string.Empty;
        }

        // Backspace
        if (key.Key == ConsoleKey.Backspace)
        {
            if (buffer.Length > 0)
            {
                buffer.Length--;
                Console.Write("\b \b");
            }
            continue;
        }

        // Regular character
        if (!char.IsControl(key.KeyChar))
        {
            buffer.Append(key.KeyChar);
            Console.Write(key.KeyChar);
        }
    }
}


static async Task RunAssistantTurnAsync(List<ChatMessage> history, CancellationToken cancellationToken = default)
{
    const int maxTurns = 5;

    for (var turn = 0; turn < maxTurns; turn++)
    {
        var result = await RunCopilotCliAsync(FormatChatHistory(history), echoOutput: false, cancellationToken);
        var output = result.Output.Trim();

        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            AnsiConsole.MarkupLine("[red]Error from Copilot CLI:[/]");
            AnsiConsole.WriteLine(result.Error);
        }

        if (TryParseToolCall(output, out var toolCall))
        {
            DisplayToolCall(toolCall);
            var toolResult = await ExecuteToolCallAsync(toolCall, cancellationToken);
            history.Add(new ChatMessage("tool", toolResult));
            DisplayToolResult(toolResult);
            continue;
        }

        var displayOutput = StripProtocolLines(output);
        if (string.IsNullOrWhiteSpace(displayOutput))
        {
            continue;
        }

        history.Add(new ChatMessage("copilot", displayOutput));
        DisplayAssistantResponse(displayOutput);
        return;
    }

    history.Add(new ChatMessage("system", "RESULT id=loop ok=false error=\"Max tool-call turns reached\""));
}

static void DisplayToolCall(ToolCall call)
{
    var renderedArgs = string.Join(
        ", ",
        call.Args
            .Where(kv => !kv.Key.Equals("id", StringComparison.OrdinalIgnoreCase))
            .Select(kv => $"{kv.Key}={kv.Value}"));

    if (string.IsNullOrWhiteSpace(renderedArgs))
    {
        AnsiConsole.MarkupLine($"[blue]Tool call:[/] {call.Name}");
        return;
    }

    AnsiConsole.MarkupLine($"[blue]Tool call:[/] {call.Name} ({renderedArgs})");
}

static void DisplayToolResult(string toolResult)
{
    if (TryParseToolResult(toolResult, out var ok, out var id, out var details))
    {
        var statusColor = ok ? "green" : "red";
        AnsiConsole.MarkupLine($"[{statusColor}]Tool result:[/] id={id}, ok={ok.ToString().ToLowerInvariant()}");
        if (!string.IsNullOrWhiteSpace(details))
        {
            AnsiConsole.WriteLine(details);
        }
        return;
    }

    AnsiConsole.MarkupLine("[yellow]Tool result (raw):[/]");
    AnsiConsole.WriteLine(toolResult);
}

static void DisplayAssistantResponse(string output)
{
    AnsiConsole.MarkupLine("[green]Assistant:[/]");
    AnsiConsole.WriteLine(output);
}

static string FormatChatHistory(List<ChatMessage> history)
{
    var sb = new StringBuilder();
    sb.AppendLine("You are a helpful assistant with the ability to search wikipedia for answers to questions. For every answer that you give, you should seek to have at least one reference to a wikipedia article. If you don't know the answer, use the tools at your disposal to find it. You can call tools multiple times in a conversation, but try to be efficient and avoid unnecessary calls.");
    sb.AppendLine("Tool-call protocol:");
    sb.AppendLine("- If a tool is needed, output exactly one line and nothing else:");
    sb.AppendLine("  CALL <tool-name> id=<token> <arg>=<value> <arg>=<value>");
    sb.AppendLine("- Strings must be double-quoted. Numbers and booleans are unquoted.");
    sb.AppendLine("- After receiving a [tool] RESULT message, continue and provide the final answer.");
    sb.AppendLine("- Never include CALL/RESULT/[tool] protocol text in a final user-facing answer.");
    sb.AppendLine("Available tools:");
    sb.AppendLine("- wikipedia.search query=\"<text>\" limit=<int>");
    sb.AppendLine("- wikipedia.page title=\"<text>\" OR pageId=<int>");
    sb.AppendLine("Here is the conversation history so far:");
    foreach (var message in history)
    {
        sb.Append($"[{message.Role}]: ");
        sb.AppendLine(message.Content);
        sb.AppendLine();
    }
    return sb.ToString();
}

static bool TryParseToolCall(string output, out ToolCall toolCall)
{
    toolCall = new ToolCall(string.Empty, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    var match = Regex.Match(output, "(?m)^\\s*CALL\\s+(?<name>[A-Za-z0-9_.-]+)(?<args>.*)$");
    if (!match.Success)
    {
        return false;
    }

    var name = match.Groups["name"].Value;
    var argsText = match.Groups["args"].Value;
    var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    var argMatches = Regex.Matches(argsText, "(?<key>[A-Za-z_][A-Za-z0-9_]*)=(?<value>\"(?:\\\\.|[^\"])*\"|\\S+)");
    foreach (Match argMatch in argMatches)
    {
        var key = argMatch.Groups["key"].Value;
        var rawValue = argMatch.Groups["value"].Value;

        string value;
        if (rawValue.StartsWith("\"", StringComparison.Ordinal) && rawValue.EndsWith("\"", StringComparison.Ordinal) && rawValue.Length >= 2)
        {
            var inner = rawValue[1..^1];
            value = Regex.Unescape(inner);
        }
        else
        {
            value = rawValue;
        }

        args[key] = value;
    }

    toolCall = new ToolCall(name, args);
    return true;
}

static string StripProtocolLines(string output)
{
    var lines = output
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Where(line => !Regex.IsMatch(line, "^\\s*(CALL\\s+|RESULT\\s+|\\[tool\\]:)", RegexOptions.IgnoreCase))
        .ToList();

    return string.Join(Environment.NewLine, lines).Trim();
}

static bool TryParseToolResult(string output, out bool ok, out string id, out string details)
{
    ok = false;
    id = string.Empty;
    details = string.Empty;

    var line = output.Trim();
    var match = Regex.Match(line, "^RESULT\\s+id=(?<id>\\S+)\\s+ok=(?<ok>true|false)\\s*(?<tail>.*)$", RegexOptions.IgnoreCase);
    if (!match.Success)
    {
        return false;
    }

    id = match.Groups["id"].Value;
    ok = bool.TryParse(match.Groups["ok"].Value, out var parsedOk) && parsedOk;

    var tail = match.Groups["tail"].Value.Trim();
    if (tail.StartsWith("error=\"", StringComparison.OrdinalIgnoreCase) && tail.EndsWith("\"", StringComparison.Ordinal) && tail.Length >= 8)
    {
        details = tail[7..^1];
    }
    else if (tail.StartsWith("data=", StringComparison.OrdinalIgnoreCase))
    {
        details = "Data received";
    }

    return true;
}

static async Task<string> ExecuteToolCallAsync(ToolCall call, CancellationToken cancellationToken)
{
    var id = call.Args.TryGetValue("id", out var idValue) ? idValue : "tool";

    try
    {
        return call.Name switch
        {
            "wikipedia.search" => await ExecuteWikipediaSearchToolAsync(call, id, cancellationToken),
            "wikipedia.page" => await ExecuteWikipediaPageToolAsync(call, id, cancellationToken),
            _ => $"RESULT id={id} ok=false error=\"Unknown tool '{call.Name}'\""
        };
    }
    catch (Exception ex)
    {
        var safeError = ex.Message.Replace("\"", "'");
        return $"RESULT id={id} ok=false error=\"{safeError}\"";
    }
}

static async Task<string> ExecuteWikipediaSearchToolAsync(ToolCall call, string id, CancellationToken cancellationToken)
{
    if (!call.Args.TryGetValue("query", out var query) || string.IsNullOrWhiteSpace(query))
    {
        return $"RESULT id={id} ok=false error=\"Missing required arg: query\"";
    }

    var limit = 5;
    if (call.Args.TryGetValue("limit", out var limitRaw) && int.TryParse(limitRaw, out var parsedLimit))
    {
        limit = parsedLimit;
    }

    var result = await WikipediaSearchAsync(query, limit, cancellationToken);
    var json = ToJsonSearchResult(result);
    return $"RESULT id={id} ok=true data={json}";
}

static async Task<string> ExecuteWikipediaPageToolAsync(ToolCall call, string id, CancellationToken cancellationToken)
{
    if (call.Args.TryGetValue("pageId", out var pageIdRaw) && int.TryParse(pageIdRaw, out var pageId))
    {
        var byPageIdResult = await WikipediaGetPageContentByPageIdAsync(pageId, cancellationToken);
        var byPageIdJson = ToJsonPageContentResult(byPageIdResult);
        return $"RESULT id={id} ok=true data={byPageIdJson}";
    }

    if (call.Args.TryGetValue("title", out var title) && !string.IsNullOrWhiteSpace(title))
    {
        var byTitleResult = await WikipediaGetPageContentByTitleAsync(title, cancellationToken);
        var byTitleJson = ToJsonPageContentResult(byTitleResult);
        return $"RESULT id={id} ok=true data={byTitleJson}";
    }

    return $"RESULT id={id} ok=false error=\"Provide either pageId or title\"";
}

static async Task<ProcessResult> RunCopilotCliAsync(string prompt, bool echoOutput, CancellationToken cancellationToken = default)
{
    var psi = new ProcessStartInfo
    {
        FileName = "copilot",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    psi.ArgumentList.Add("-p");
    psi.ArgumentList.Add(prompt);
    psi.ArgumentList.Add("-s");
    psi.ArgumentList.Add("--stream");
    psi.ArgumentList.Add("on");

    using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
    if(!process.Start())
    {
        throw new InvalidOperationException("Failed to start Copilot CLI process.");
    }

    var stdout = new StringBuilder();
    var stderr = new StringBuilder();
    var stdoutWriter = echoOutput ? Console.Out : TextWriter.Null;
    var stderrWriter = echoOutput ? Console.Error : TextWriter.Null;
    var stdoutTask = StreamCharsAsync(process.StandardOutput.BaseStream, stdoutWriter, stdout, cancellationToken);
    var stderrTask = StreamCharsAsync(process.StandardError.BaseStream, stderrWriter, stderr, cancellationToken);

    await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(cancellationToken));
    return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
}

static async Task StreamCharsAsync(Stream stream, TextWriter writer, StringBuilder sink, CancellationToken ct)
{
    var buffer = new byte[256];
    var charBuffer = new char[512];
    var decoder = Encoding.UTF8.GetDecoder();

    while (true)
    {
        int bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
        if (bytesRead == 0) break;

        int charsDecoded = decoder.GetChars(buffer, 0, bytesRead, charBuffer, 0, flush: false);
        if (charsDecoded > 0)
        {
            await writer.WriteAsync(charBuffer.AsMemory(0, charsDecoded), ct); // character/chunk streaming
            await writer.FlushAsync(ct);
            lock (sink)
            {
                sink.Append(charBuffer, 0, charsDecoded);
            }
        }
    }

    int finalChars = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, flush: true);
    if (finalChars > 0)
    {
        await writer.WriteAsync(charBuffer.AsMemory(0, finalChars), ct);
        await writer.FlushAsync(ct);
        lock (sink)
        {
            sink.Append(charBuffer, 0, finalChars);
        }
    }
}

static async Task<WikipediaSearchResult> WikipediaSearchAsync(
    string query,
    int limit = 5,
    CancellationToken cancellationToken = default)
{
    if (string.IsNullOrWhiteSpace(query))
        throw new ArgumentException("Query is required.", nameof(query));

    limit = Math.Clamp(limit, 1, 20);

    var encodedQuery = Uri.EscapeDataString(query);
    var url =
        $"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={encodedQuery}&format=json&srlimit={limit}&utf8=1";

    using var http = CreateWikipediaHttpClient();
    using var response = await http.GetAsync(url, cancellationToken);
    response.EnsureSuccessStatusCode();

    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

    if (!doc.RootElement.TryGetProperty("query", out var queryNode) ||
        !queryNode.TryGetProperty("search", out var searchNode) ||
        searchNode.ValueKind != JsonValueKind.Array)
    {
        return new WikipediaSearchResult(query, Array.Empty<WikipediaSearchItem>());
    }

    var items = new List<WikipediaSearchItem>();

    foreach (var item in searchNode.EnumerateArray())
    {
        var title = item.TryGetProperty("title", out var titleNode)
            ? titleNode.GetString() ?? "(untitled)"
            : "(untitled)";

        var snippetRaw = item.TryGetProperty("snippet", out var snippetNode)
            ? snippetNode.GetString() ?? string.Empty
            : string.Empty;

        int? pageId = null;
        if (item.TryGetProperty("pageid", out var pageIdNode) && pageIdNode.TryGetInt32(out var id))
            pageId = id;

        var snippet = CleanWikipediaSnippet(snippetRaw);
        var articleUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";

        items.Add(new WikipediaSearchItem(
            Title: title,
            Snippet: snippet,
            Url: articleUrl,
            PageId: pageId));
    }

    return new WikipediaSearchResult(query, items);
}

static async Task<WikipediaPageContentResult> WikipediaGetPageContentByPageIdAsync(
    int pageId,
    CancellationToken cancellationToken = default)
{
    var url =
        $"https://en.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&format=json&pageids={pageId}";

    using var http = CreateWikipediaHttpClient();
    using var response = await http.GetAsync(url, cancellationToken);
    response.EnsureSuccessStatusCode();

    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

    if (!doc.RootElement.TryGetProperty("query", out var queryNode) ||
        !queryNode.TryGetProperty("pages", out var pagesNode) ||
        !pagesNode.TryGetProperty(pageId.ToString(), out var pageNode))
    {
        throw new InvalidOperationException("Wikipedia response did not contain expected page content.");
    }

    var title = pageNode.TryGetProperty("title", out var titleNode)
        ? titleNode.GetString() ?? "(untitled)"
        : "(untitled)";

    var content = pageNode.TryGetProperty("extract", out var extractNode)
        ? extractNode.GetString() ?? string.Empty
        : string.Empty;

    var articleUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}";
    return new WikipediaPageContentResult(title, pageId, articleUrl, content);
}

static async Task<WikipediaPageContentResult> WikipediaGetPageContentByTitleAsync(
    string title,
    CancellationToken cancellationToken = default)
{
    if (string.IsNullOrWhiteSpace(title))
    {
        throw new ArgumentException("Title is required.", nameof(title));
    }

    var encodedTitle = Uri.EscapeDataString(title);
    var url =
        $"https://en.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&format=json&titles={encodedTitle}";

    using var http = CreateWikipediaHttpClient();
    using var response = await http.GetAsync(url, cancellationToken);
    response.EnsureSuccessStatusCode();

    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

    if (!doc.RootElement.TryGetProperty("query", out var queryNode) ||
        !queryNode.TryGetProperty("pages", out var pagesNode))
    {
        throw new InvalidOperationException("Wikipedia response did not contain expected page content.");
    }

    foreach (var pageProperty in pagesNode.EnumerateObject())
    {
        var pageNode = pageProperty.Value;
        if (pageNode.TryGetProperty("missing", out _))
        {
            continue;
        }

        var resolvedTitle = pageNode.TryGetProperty("title", out var titleNode)
            ? titleNode.GetString() ?? title
            : title;

        int? pageId = null;
        if (int.TryParse(pageProperty.Name, out var parsedId))
        {
            pageId = parsedId;
        }

        var content = pageNode.TryGetProperty("extract", out var extractNode)
            ? extractNode.GetString() ?? string.Empty
            : string.Empty;

        var articleUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(resolvedTitle.Replace(' ', '_'))}";
        return new WikipediaPageContentResult(resolvedTitle, pageId, articleUrl, content);
    }

    throw new InvalidOperationException($"Wikipedia page not found for title '{title}'.");
}

static string CleanWikipediaSnippet(string snippet)
{
    var withoutHtml = Regex.Replace(snippet, "<.*?>", string.Empty);
    return WebUtility.HtmlDecode(withoutHtml).Trim();
}

static HttpClient CreateWikipediaHttpClient()
{
    var http = new HttpClient();
    http.DefaultRequestHeaders.UserAgent.ParseAdd("Demo-LLM-Harness/1.0 (+https://github.com/awebre/Demo-LLM-Harness)");
    return http;
}

static string ToJsonSearchResult(WikipediaSearchResult result)
{
    var sb = new StringBuilder();
    sb.Append('{');
    sb.Append("\"query\":\"").Append(JsonEscape(result.Query)).Append("\",");
    sb.Append("\"items\":[");

    for (var i = 0; i < result.Items.Count; i++)
    {
        if (i > 0)
        {
            sb.Append(',');
        }

        var item = result.Items[i];
        sb.Append('{');
        sb.Append("\"title\":\"").Append(JsonEscape(item.Title)).Append("\",");
        sb.Append("\"snippet\":\"").Append(JsonEscape(item.Snippet)).Append("\",");
        sb.Append("\"url\":\"").Append(JsonEscape(item.Url)).Append("\",");
        sb.Append("\"pageId\":").Append(item.PageId is int pageId ? pageId : "null");
        sb.Append('}');
    }

    sb.Append("]}");
    return sb.ToString();
}

static string ToJsonPageContentResult(WikipediaPageContentResult result)
{
    var sb = new StringBuilder();
    sb.Append('{');
    sb.Append("\"title\":\"").Append(JsonEscape(result.Title)).Append("\",");
    sb.Append("\"pageId\":").Append(result.PageId is int pageId ? pageId : "null").Append(',');
    sb.Append("\"url\":\"").Append(JsonEscape(result.Url)).Append("\",");
    sb.Append("\"content\":\"").Append(JsonEscape(result.Content)).Append("\"");
    sb.Append('}');
    return sb.ToString();
}

static string JsonEscape(string value)
{
    return value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal);
}

record ChatMessage(string Role, string Content);
record ProcessResult(int ExitCode, string Output, string Error);

public sealed record WikipediaSearchResult(
    string Query,
    IReadOnlyList<WikipediaSearchItem> Items);

public sealed record WikipediaSearchItem(
    string Title,
    string Snippet,
    string Url,
    int? PageId);

public sealed record WikipediaPageContentResult(
    string Title,
    int? PageId,
    string Url,
    string Content);

public sealed record ToolCall(
    string Name,
    Dictionary<string, string> Args);