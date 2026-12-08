using MessengerLoc.Core;
using MessengerLoc.Core.Models;
using MessengerLoc.Tui.Ui;

var options = LaunchOptions.Parse(args);
if (options.ShowHelp)
{
    Console.WriteLine(
        """
        MessengerLoc - Serverless P2P LAN Messenger (TUI)

        Usage: MessengerLoc [options]

        Options:
          -p, --profile <slot>         Profile slot name (default: default)
          -n, --name <name>            Override display name
              --port <port>            TCP listening port (0 = auto)
              --discovery-port <port>  UDP discovery port (default: 45888)
              --glyphs <mode>          Glyph mode: auto | rich | compat | ascii
              --compat                 Force Consolas/CP437-compatible borders & icons
              --ascii                  Force pure 7-bit ASCII borders & icons
          -h, --help                   Show this help message
        """);
    return;
}

await using var node = new MessengerNode(options, ClientKind.Tui);
await node.StartAsync();

await using var app = new TuiApp(node, options.GlyphMode);
try
{
    await app.RunAsync();
}
catch (OperationCanceledException)
{
    // Clean exit.
}
