using DeskBot.Agent.Mcp;

namespace DeskBot;

/// <summary>
/// Entry point. Normally starts the DeskBot window. With "--mcp-bridge &lt;pipe&gt;" it runs as a
/// small MCP tool server for Codex / Claude Code instead, forwarding every tool call to the
/// running DeskBot window (which applies the safety checks and performs the action).
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == McpBridge.Argument)
            return McpBridge.Run(args[1]);
        if (args.Length >= 1 && args[0] == Api.McpStdioProxy.Argument)
            return Api.McpStdioProxy.Run(args);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
