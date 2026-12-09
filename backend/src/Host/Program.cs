using DbxMySqlDebugger;
using DbxMySqlDebugger.Build;
using DbxMySqlDebugger.Protocol;
using DbxMySqlDebugger.Tools;

// The same executable doubles as the `cargo` stand-in used while packaging; see CargoShim.
if (args.Length > 0 && args[0] == "build") return CargoShim.Run(args, Console.Error);

// `instrument` turns a CREATE PROCEDURE/FUNCTION statement on stdin into its instrumented form.
if (args.Length > 0 && args[0] == "instrument") return await InstrumentCommand.RunAsync(args[1..], Console.Error);

// stdout belongs to the protocol; every diagnostic goes to stderr and the log file.
var plugin = new Plugin();
using var server = new JsonRpcServer(Console.OpenStandardInput(), Console.OpenStandardOutput(), plugin.Log);
plugin.Attach(server);
await server.ServeAsync(plugin.HandleAsync, plugin.ShutdownAsync);
return 0;
