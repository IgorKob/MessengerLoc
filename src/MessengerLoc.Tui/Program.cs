using MessengerLoc.Core;
using MessengerLoc.Core.Models;
using MessengerLoc.Tui.Ui;

var options = LaunchOptions.Parse(args);
await using var node = new MessengerNode(options, ClientKind.Tui);
await node.StartAsync();

await using var app = new TuiApp(node);
try
{
    await app.RunAsync();
}
catch (OperationCanceledException)
{
    // Clean exit.
}
