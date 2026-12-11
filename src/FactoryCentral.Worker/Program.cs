using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WorkerManager.Worker.Supervisor;

namespace WorkerManager.Worker;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var command = args.Length > 0 ? args[0].ToLowerInvariant() : "self-check";

        switch (command)
        {
            case "self-check":
                Console.WriteLine($"AWM Worker Helper v1.0.0 ({RuntimeInformation.FrameworkDescription} {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture})");
                return 0;

            case "serve":
                Console.WriteLine("AWM Worker Supervisor starting...");
                using (var cts = new CancellationTokenSource())
                {
                    Console.CancelKeyPress += (_, e) =>
                    {
                        e.Cancel = true;
                        cts.Cancel();
                    };

                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        cts.Cancel();
                    };

                    Console.WriteLine("AWM Worker Supervisor ready and serving.");
                    try
                    {
                        var sshTask = Ssh.SshRuntimeSupervisor.RunIfEnabledAsync(cts.Token);
                        await Task.WhenAll(sshTask, Task.Delay(Timeout.Infinite, cts.Token));
                    }
                    catch (OperationCanceledException)
                    {
                        Console.WriteLine("AWM Worker Supervisor shutting down cleanly.");
                    }
                }
                return 0;

            case "workspace-wait":
                var waitSeconds = args.Length > 1 && int.TryParse(args[1], out var s) ? s : 60;
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds));
                return 0;

            case "fs":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("fs command requires a subcommand (list, preview, download, mkdir, upload, delete)");
                    return 1;
                }
                var sub = args[1].ToLowerInvariant();
                switch (sub)
                {
                    case "list":
                        var listDir = args.Length > 2 ? args[2] : string.Empty;
                        return Workspace.WorkspaceCommands.List(listDir);

                    case "preview":
                        if (args.Length < 3)
                        {
                            Console.Error.WriteLine("preview requires relative file path");
                            return 1;
                        }
                        var maxBytes = args.Length > 3 && int.TryParse(args[3], out var mb) ? mb : 65536;
                        return Workspace.WorkspaceCommands.Preview(args[2], maxBytes);

                    case "download":
                        if (args.Length < 3)
                        {
                            Console.Error.WriteLine("download requires relative file path");
                            return 1;
                        }
                        return await Workspace.WorkspaceCommands.DownloadAsync(args[2]);

                    case "mkdir":
                        if (args.Length < 3)
                        {
                            Console.Error.WriteLine("mkdir requires relative directory path");
                            return 1;
                        }
                        return Workspace.WorkspaceCommands.MakeDirectory(args[2]);

                    case "upload":
                        if (args.Length < 4)
                        {
                            Console.Error.WriteLine("upload requires parentDir and fileName");
                            return 1;
                        }
                        var parentDir = args[2];
                        var fileName = args[3];
                        var expectedVer = args.Length > 4 ? args[4] : null;
                        return await Workspace.WorkspaceCommands.UploadAsync(parentDir, fileName, expectedVer);

                    case "delete":
                        if (args.Length < 3)
                        {
                            Console.Error.WriteLine("delete requires relative path");
                            return 1;
                        }
                        var delExpectedVer = args.Length > 3 ? args[3] : null;
                        return Workspace.WorkspaceCommands.Delete(args[2], delExpectedVer);

                    case "snapshot":
                        var snapDir = args.Length > 2 ? args[2] : string.Empty;
                        return Supervisor.FileManifestCollector.PrintSnapshot(snapDir);

                    default:
                        Console.Error.WriteLine($"Unknown fs subcommand: {sub}");
                        return 1;
                }

            case "run":
                // Execution handler (P10)
                ExecutionRunRequest? runReq = null;
                if (args.Length > 1 && args[1].StartsWith("{"))
                {
                    // JSON passed as arg
                    runReq = System.Text.Json.JsonSerializer.Deserialize<Supervisor.ExecutionRunRequest>(args[1]);
                }
                else if (args.Length > 2)
                {
                    // Shorthand: worker run <vocabCase> <prompt>
                    runReq = new Supervisor.ExecutionRunRequest
                    {
                        ExecutionId = Guid.NewGuid(),
                        VocabularyCase = args[1],
                        Prompt = args[2]
                    };
                }
                else
                {
                    // Read from stdin
                    var inputLine = await Console.In.ReadLineAsync();
                    if (!string.IsNullOrEmpty(inputLine))
                    {
                        runReq = System.Text.Json.JsonSerializer.Deserialize<Supervisor.ExecutionRunRequest>(inputLine);
                    }
                }

                if (runReq == null)
                {
                    Console.Error.WriteLine("Invalid or empty run request.");
                    return 1;
                }

                return await Supervisor.RunController.ExecuteAsync(runReq, Console.Out);

            default:
                Console.WriteLine($"Unknown worker command: {command}");
                return 1;
        }
    }
}
