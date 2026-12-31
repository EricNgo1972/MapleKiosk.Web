namespace MapleKiosk.Web.Services;

/// <summary>A request that can't be done as asked, with a message written for whoever asked (an agent on /mcp, or staff).</summary>
public sealed class ToolRequestException(string message) : Exception(message);
