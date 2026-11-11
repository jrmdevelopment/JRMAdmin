using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace JarvisAdmin.Web.Services;

// "Ask Claude" on MX Reconciliation > EMV Logs. Claude answers questions about paymentservice.log and
// posregister.log - about the analysis currently on screen, or about the logs in general. The logs are
// far too big to send whole, so Claude gets two tools that run here against the files (search by regex
// with an optional time range, and read a block of lines) and pulls in only what it needs.
//
// One conversation per Blazor circuit (the service is scoped). History is kept append-only - every
// assistant turn, thinking blocks included, is sent back unchanged, which the model requires.
//
// API key: "Anthropic:ApiKey" in configuration (user secrets / appsettings on the server), else the
// ANTHROPIC_API_KEY environment variable.
public class EmvLogAssistantService(IConfiguration configuration, IWebHostEnvironment environment, ILogger<EmvLogAssistantService> logger)
{
    private const string Model = "claude-opus-5-5";
    private const int MaxToolRounds = 25;
    private const int MaxSearchResults = 200;
    private const int MaxReadLines = 300;
    private const int MaxLineChars = 1500;
    private const int MaxToolResultChars = 60_000;

    private static readonly Regex TimestampRx = new(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})", RegexOptions.Compiled);

    private readonly List<BetaMessageParam> _history = [];
    private readonly Dictionary<string, CachedLog> _logCache = [];
    private AnthropicClient? _client;

    private sealed record CachedLog(DateTime LastWriteUtc, long Length, string[] Lines);

    public bool HasConversation => _history.Count > 0;

    public void Reset() => _history.Clear();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    private string? ApiKey => configuration["Anthropic:ApiKey"] is { Length: > 0 } key ? key : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");

    // Asks one question. screenContext (the current search and its analysis) is included with the
    // question when the user asked about the current search; null for a general question.
    // onProgress reports each log search/read Claude makes, for the "working..." line on the page.
    public async Task<EmvAssistantReply> AskAsync(string question, int? organizationKey, string? screenContext, Action<string>? onProgress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question))
            return new EmvAssistantReply(null, "Enter a question.");
        if (!IsConfigured)
            return new EmvAssistantReply(null, "No Anthropic API key is configured. Set Anthropic:ApiKey (user secrets or appsettings) or the ANTHROPIC_API_KEY environment variable.");

        _client ??= new AnthropicClient { ApiKey = ApiKey };

        var userText = new StringBuilder();
        // Log coverage goes with each question rather than in the system prompt: it changes as the logs
        // grow, and a changing system prompt would defeat prompt caching of the whole conversation.
        userText.AppendLine("<log_files>");
        userText.Append(await Task.Run(DescribeLogs, cancellationToken));
        userText.AppendLine("</log_files>");
        userText.AppendLine();
        if (screenContext is not null)
        {
            userText.AppendLine("<current_search>");
            userText.AppendLine(screenContext);
            userText.AppendLine("</current_search>");
            userText.AppendLine();
            userText.AppendLine("My question is about the search above:");
        }
        else
        {
            userText.AppendLine(organizationKey is { } org
                ? $"General question about the logs (the organization selected on the page is {org}):"
                : "General question about the logs:");
        }
        userText.Append(question.Trim());

        // Roll back to here if the request fails, so a failed question doesn't leave a dangling user turn.
        var historyMark = _history.Count;
        _history.Add(new BetaUserMessageParam { Content = userText.ToString() });

        try
        {
            for (var round = 0; round < MaxToolRounds; round++)
            {
                var response = await _client.Beta.Messages.Create(new MessageCreateParams
                {
                    Model = Model,
                    MaxTokens = 16000,
                    System = SystemPrompt,
                    OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                    Tools = Tools,
                    Messages = [.. _history],
                    // Re-serves a safety-classifier refusal on a fallback model instead of just stopping.
                    Betas = ["server-side-fallback-2026-07-01"],
                    Fallbacks = new Default(),
                    // Caches the conversation so far; each tool round re-sends it.
                    CacheControl = new BetaCacheControlEphemeral(),
                }, cancellationToken);

                var assistantContent = new List<BetaContentBlockParam>();
                var toolResults = new List<BetaContentBlockParam>();
                var answer = new StringBuilder();

                foreach (var block in response.Content)
                {
                    if (block.TryPickText(out var text))
                    {
                        assistantContent.Add(new BetaTextBlockParam { Text = text.Text });
                        answer.Append(text.Text);
                    }
                    else if (block.TryPickThinking(out var thinking))
                    {
                        assistantContent.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                    }
                    else if (block.TryPickRedactedThinking(out var redacted))
                    {
                        assistantContent.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
                    }
                    else if (block.TryPickFallback(out var fallback))
                    {
                        // Marks where a refusal was re-served by the fallback model; sent back as-is.
                        assistantContent.Add(new BetaFallbackBlockParam
                        {
                            From = new BetaFallbackInfoParam { Model = fallback.From.Model },
                            To = new BetaFallbackInfoParam { Model = fallback.To.Model },
                            Trigger = JsonSerializer.SerializeToElement(fallback.Trigger),
                        });
                    }
                    else if (block.TryPickToolUse(out var toolUse))
                    {
                        assistantContent.Add(new BetaToolUseBlockParam { ID = toolUse.ID, Name = toolUse.Name, Input = toolUse.Input });
                        string result;
                        var isError = false;
                        try
                        {
                            result = await Task.Run(() => RunTool(toolUse.Name, toolUse.Input, onProgress), cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            result = $"Tool error: {ex.Message}";
                            isError = true;
                        }
                        toolResults.Add(new BetaToolResultBlockParam { ToolUseID = toolUse.ID, Content = result, IsError = isError });
                    }
                }

                if (response.StopReason == "refusal")
                {
                    _history.RemoveRange(historyMark, _history.Count - historyMark);
                    return new EmvAssistantReply(null, "Claude declined to answer this question. Try rephrasing it.");
                }

                _history.Add(new BetaAssistantMessageParam { Content = assistantContent });

                if (toolResults.Count == 0)
                {
                    var reply = answer.ToString().Trim();
                    if (response.StopReason == "max_tokens")
                        reply += "\n\n_(The answer was cut off because it reached the length limit.)_";
                    return new EmvAssistantReply(reply.Length > 0 ? reply : "(Claude returned no answer.)", null);
                }

                _history.Add(new BetaUserMessageParam { Content = toolResults });
            }

            _history.RemoveRange(historyMark, _history.Count - historyMark);
            return new EmvAssistantReply(null, $"Claude did not finish within {MaxToolRounds} log searches. Try a narrower question.");
        }
        catch (OperationCanceledException)
        {
            _history.RemoveRange(historyMark, _history.Count - historyMark);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "EMV log assistant request failed");
            _history.RemoveRange(historyMark, _history.Count - historyMark);
            return new EmvAssistantReply(null, $"The request to Claude failed: {ex.GetBaseException().Message}");
        }
    }

    private string DescribeLogs()
    {
        var coverage = new StringBuilder();
        foreach (var (name, path) in LogPaths())
        {
            try
            {
                var lines = GetLines(path);
                var first = lines.Select(l => TimestampRx.Match(l)).FirstOrDefault(m => m.Success)?.Value;
                var last = lines.Reverse().Select(l => TimestampRx.Match(l)).FirstOrDefault(m => m.Success)?.Value;
                coverage.AppendLine($"- {name}: {lines.Length:N0} lines, {first ?? "?"} to {last ?? "?"}");
            }
            catch (Exception ex)
            {
                coverage.AppendLine($"- {name}: could not be read ({ex.Message})");
            }
        }

        return coverage.ToString();
    }

    private const string SystemPrompt = """
            You are helping a Jarvis administrator investigate EMV (card terminal) payments using two log files
            written by the Jarvis2024 web app on its production server. Answer questions by searching and reading
            the logs with the tools provided; base every claim on log lines you actually read, and quote the
            relevant lines (with their timestamps) when they support an answer. If the logs don't contain the
            answer, say so plainly rather than guessing.

            The logs (their current line counts and time coverage come with each question in <log_files>):
            paymentservice.log - PaymentService: terminal sale calls to Valor and the MakeEMVPayment outcome.
            - Each terminal attempt starts with "[ProcessTerminalSale] Start req_txn_id=<base>_<suffix> (base=<base>) epi=<terminal> amount=<amount>".
            - Lines carry req_txn_id / uniqueTxnId / reqTxnId, or the terminal's epi=. REQUEST_JSON bodies carry ORDER_ID
              ("POS-<txnKey>" for register sales). Valor's "in progress" answer names the refused request (REQ_TXN_ID) and the
              sale still running on the terminal (MER_TXN_ID).
            - The MakeEMVPayment outcome block ("===== START: PAYMENTSERVICE" ... "End of ...") only carries "GroupId=<base>".
            - "Before RecordEMVPayment" / "After RecordEMVPayment" bracket writing the payment to the database - EXCEPT for
              register sales (ORDER_ID "POS-..."): there RecordEMVPayment writes nothing, and the POSTransactionPayment row is
              only written when the register page calls CompletePOSTransactionAfterEmv (posregister.log) after the approval.
              An approved register sale with no "CompletePOSTransactionAfterEmv SUCCESS" afterwards has no payment in Jarvis.
            - Timeouts: "[ProcessTerminalSale] EXCEPTION" (TaskCanceledException), E_TIMEOUT_UNRESOLVED, then
              "[LookupTerminalSaleAfterTimeout]" (MATCH_FOUND / NO_MATCH / VALOR_ERROR) as the recovery lookup.
            - Declines: CARD_DECLINED lines carry org=<organization key>.
            - Refunds ([ProcessTerminalRefund], [ProcessEMVRefund]) go through the same terminals but are not sales.

            posregister.log - the POS register page. Every line ends with sessionId=; lines carry user=, org=, shift=, txnKey=, totalDue=.
            - InsertPOSTransactionForRegisterEmv START/SUCCESS (gives txnKey), MakeEMVPayment ENTRY/EXIT (EXIT's returnClip
              carries RegistrationNbr / ValorTxnId on approval), CompletePOSTransactionAfterEmv.

            RegistrationNbr is the Valor RRN (what MX Merchant calls the reference #). It's only logged once Jarvis has received an
            approval. The RRN encodes the UTC processing time as Y DDD HH nnnnnn (last digit of year, day of year, hour).
            Log timestamps are server-local time; "requestStartUtc=" lines show the server's UTC offset.

            The logs cover every organization; org= on a line is the organization key. When a question is about the
            selected organization, keep to its activity unless asked otherwise.

            Search tips: search_logs takes a .NET regular expression (case-insensitive). Narrow searches with from/to
            times when you can - an unbounded search on a common term returns only the first matches. Use read_log_lines
            to see the lines around a hit (a search result gives the line number).

            Keep answers concise and practical for an administrator; use short paragraphs or bullet lists (Markdown).
            """;

    private static readonly List<BetaToolUnion> Tools =
    [
        new BetaTool
        {
            Name = "search_logs",
            Description = "Search one or both EMV log files with a regular expression (case-insensitive). Returns matching lines as " +
                "'<log>:<line number> | <text>' plus the total match count. Optionally limit to a time range (log time).",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["pattern"] = JsonSerializer.SerializeToElement(new { type = "string", description = ".NET regular expression to search for, e.g. \"req_txn_id=ABC123\" or \"CARD_DECLINED.*org=12\"." }),
                    ["log"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "paymentservice", "posregister", "both" }, description = "Which log to search. Default both." }),
                    ["from"] = JsonSerializer.SerializeToElement(new { type = "string", description = "Optional start of the time range, \"yyyy-MM-dd HH:mm:ss\" (log time)." }),
                    ["to"] = JsonSerializer.SerializeToElement(new { type = "string", description = "Optional end of the time range, \"yyyy-MM-dd HH:mm:ss\" (log time)." }),
                    ["max_results"] = JsonSerializer.SerializeToElement(new { type = "integer", description = $"Maximum lines to return (default 50, max {MaxSearchResults})." }),
                },
                Required = ["pattern"],
            },
        },
        new BetaTool
        {
            Name = "read_log_lines",
            Description = "Read a block of consecutive lines from one log file, by line number. Use it to see the context around a search hit.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["log"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "paymentservice", "posregister" } }),
                    ["start_line"] = JsonSerializer.SerializeToElement(new { type = "integer", description = "First line number to read (1-based)." }),
                    ["count"] = JsonSerializer.SerializeToElement(new { type = "integer", description = $"Number of lines to read (default 50, max {MaxReadLines})." }),
                },
                Required = ["log", "start_line"],
            },
        },
    ];

    private string RunTool(string name, IReadOnlyDictionary<string, JsonElement> input, Action<string>? onProgress)
    {
        string? Str(string key) => input.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? Int(string key) => input.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

        switch (name)
        {
            case "search_logs":
            {
                var pattern = Str("pattern") ?? throw new ArgumentException("pattern is required.");
                var which = Str("log") ?? "both";
                var from = ParseTime(Str("from"), "from");
                var to = ParseTime(Str("to"), "to");
                var max = Math.Clamp(Int("max_results") ?? 50, 1, MaxSearchResults);
                onProgress?.Invoke($"Searching {which} for \"{pattern}\"" + (from.HasValue || to.HasValue ? $" ({from:g} - {to:g})" : ""));
                return Search(pattern, which, from, to, max);
            }
            case "read_log_lines":
            {
                var which = Str("log") ?? throw new ArgumentException("log is required.");
                var start = Math.Max(1, Int("start_line") ?? 1);
                var count = Math.Clamp(Int("count") ?? 50, 1, MaxReadLines);
                onProgress?.Invoke($"Reading {which}.log lines {start:N0}-{start + count - 1:N0}");
                return ReadLines(which, start, count);
            }
            default:
                throw new ArgumentException($"Unknown tool {name}.");
        }
    }

    private static DateTime? ParseTime(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return t;
        throw new ArgumentException($"{field} '{value}' is not a valid date/time - use yyyy-MM-dd HH:mm:ss.");
    }

    private string Search(string pattern, string which, DateTime? from, DateTime? to, int max)
    {
        Regex rx;
        try
        {
            rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid regular expression: {ex.Message}");
        }

        var output = new StringBuilder();
        var total = 0;
        var shown = 0;

        foreach (var (name, path) in LogPaths().Where(l => which == "both" || l.Name == which))
        {
            var lines = GetLines(path);
            DateTime? lineTime = null;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // Continuation lines (multi-line JSON bodies) take the time of the line they belong to.
                var ts = TimestampRx.Match(line);
                if (ts.Success && DateTime.TryParseExact(ts.Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                    lineTime = t;

                if (from.HasValue && (lineTime is null || lineTime < from))
                    continue;
                if (to.HasValue && lineTime > to)
                {
                    if (ts.Success)
                        break; // logs are in time order
                    continue;
                }

                bool match;
                try
                {
                    match = rx.IsMatch(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new ArgumentException("The regular expression took too long - simplify it.");
                }
                if (!match)
                    continue;

                total++;
                if (shown < max && output.Length < MaxToolResultChars)
                {
                    output.Append(name).Append(':').Append(i + 1).Append(" | ").AppendLine(Clip(line));
                    shown++;
                }
            }
        }

        if (total == 0)
            return "No matching lines.";
        return $"{total:N0} matching line(s), showing {shown:N0}{(shown < total ? " (narrow the search or use a time range to see the rest)" : "")}:\n{output}";
    }

    private string ReadLines(string which, int start, int count)
    {
        var path = LogPaths().FirstOrDefault(l => l.Name == which).Path ?? throw new ArgumentException($"Unknown log '{which}'.");
        var lines = GetLines(path);
        if (start > lines.Length)
            return $"{which}.log has only {lines.Length:N0} lines.";

        var output = new StringBuilder();
        var end = Math.Min(lines.Length, start + count - 1);
        for (var i = start; i <= end && output.Length < MaxToolResultChars; i++)
            output.Append(i).Append(" | ").AppendLine(Clip(lines[i - 1]));
        return $"{which}.log lines {start:N0}-{end:N0} of {lines.Length:N0}:\n{output}";
    }

    private static string Clip(string line) => line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "…";

    // Same locations EmvLogAnalysisService reads.
    private IEnumerable<(string Name, string Path)> LogPaths()
    {
        var folder = configuration["EmvLogs:Folder"] ?? "JarvisData/EMVLogs";
        if (!Path.IsPathRooted(folder))
            folder = Path.Combine(environment.ContentRootPath, folder);

        yield return ("paymentservice", Path.Combine(folder, configuration["EmvLogs:PaymentServiceLog"] ?? "paymentservice.log"));
        yield return ("posregister", Path.Combine(folder, configuration["EmvLogs:PosRegisterLog"] ?? "posregister.log"));
    }

    // Re-read only when the file has changed (the production app keeps appending to it).
    private string[] GetLines(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException($"{path} not found.");

        if (_logCache.TryGetValue(path, out var cached) && cached.LastWriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
            return cached.Lines;

        var lines = new List<string>();
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
                lines.Add(line);
        }

        var array = lines.ToArray();
        _logCache[path] = new CachedLog(info.LastWriteTimeUtc, info.Length, array);
        return array;
    }
}

public record EmvAssistantReply(string? Answer, string? Error);
