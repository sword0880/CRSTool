#:project ../src/Worker/CRS.Worker.Ipc/CRS.Worker.Ipc.csproj
#:property TargetFramework=net10.0-windows
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false
using CRS.Worker.Ipc;
using System.Text.Json;
// 用法：ipc <Command> [PluginId] [JobId] [Payload] [queue]
var client = new BackgroundPipeClient();
string? A(int i) => args.Length > i && args[i] != "-" ? args[i] : null;
var request = new BackgroundRequest(WorkerProtocol.Version, Guid.NewGuid(), args[0], A(1), A(2), Payload: A(3)) { QueueIfRunning = A(4) == "queue" };
var reply = await client.SendAsync(request);
Console.WriteLine(reply.Code);
Console.WriteLine(reply.Payload ?? JsonSerializer.Serialize(reply));
