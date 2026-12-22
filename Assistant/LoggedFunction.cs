using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MapleKiosk.Web.Assistant;

/// <summary>
/// Records each call of a tool on its conversation (<see cref="ChatLog.RecordToolCallAsync"/>), so /chats shows
/// what the assistant actually did — which tool, with what, and what it answered — between the lines it said.
/// Recording is best-effort: it never changes the tool's result or hides its error.
/// </summary>
internal sealed class LoggedFunction(AIFunction inner, ChatLog log, string conversationId) : DelegatingAIFunction(inner)
{
    private const int MaxChars = 600;

    /// <summary>Every tool in <paramref name="tools"/>, recorded on conversation <paramref name="id"/>.</summary>
    public static List<AIFunction> All(ChatLog log, string id, IEnumerable<AIFunction> tools) =>
        tools.Select(t => (AIFunction)new LoggedFunction(t, log, id)).ToList();

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var args = Arguments(arguments);
        try
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken);
            await RecordAsync(args, Text(result), failed: false);
            return result;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            await RecordAsync(args, ex.Message, failed: true);
            throw;
        }
    }

    private async Task RecordAsync(string args, string result, bool failed)
    {
        try
        {
            await log.RecordToolCallAsync(conversationId,
                new ChatToolCall(Name, args, Clip(result), DateTimeOffset.UtcNow, failed), CancellationToken.None);
        }
        catch { /* the log must never break the tool */ }
    }

    /// <summary>"name: Eric · phone: +1418…": the values the model passed, blanks left out.</summary>
    internal static string Arguments(AIFunctionArguments arguments) =>
        Clip(string.Join(" · ", arguments
            .Select(a => (a.Key, Value: Text(a.Value)))
            .Where(a => a.Value.Length > 0 && a.Value != "null")
            .Select(a => $"{a.Key}: {a.Value}")));

    internal static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
        JsonElement e => e.GetRawText(),
        _ => value.ToString() ?? "",
    };

    private static string Clip(string text)
    {
        text = text.Trim();
        return text.Length <= MaxChars ? text : text[..MaxChars] + "…";
    }
}
