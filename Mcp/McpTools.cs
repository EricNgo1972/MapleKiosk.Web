using MapleKiosk.Web.Services;
using ModelContextProtocol;

namespace MapleKiosk.Web.Mcp;

internal static class McpTools
{
    /// <summary>Only a <see cref="ToolRequestException"/> is written for the agent; any other exception stays a generic error.</summary>
    public static async Task<T> Run<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (ToolRequestException ex) { throw new McpException(ex.Message); }
    }
}
