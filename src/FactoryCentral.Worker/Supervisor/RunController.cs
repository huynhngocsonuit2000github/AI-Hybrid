using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WorkerManager.Worker.Workspace;

namespace WorkerManager.Worker.Supervisor;

public static class RunController
{
    public static async Task<int> ExecuteAsync(ExecutionRunRequest request, TextWriter outputWriter, CancellationToken externalCt = default)
    {
        var pump = new OutputPump(outputWriter);
        var workspaceRoot = WorkspaceCommands.GetRoot();
        if (!Directory.Exists(workspaceRoot))
        {
            Directory.CreateDirectory(workspaceRoot);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        if (request.DeadlineUtc > 0)
        {
            var remainingMs = request.DeadlineUtc - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (remainingMs > 0)
            {
                linkedCts.CancelAfter((int)Math.Min(remainingMs, int.MaxValue));
            }
            else
            {
                linkedCts.Cancel();
            }
        }

        if (!RunRegistry.TryRegister(request.ExecutionId, linkedCts))
        {
            pump.EmitExit(1, "Failed", "Supervisor already has an active run.", null);
            return 1;
        }

        try
        {
            // 1. Capture before-manifest
            var beforeManifest = FileManifestCollector.CaptureSnapshot(workspaceRoot);

            // 2. Emit started frame
            pump.EmitStarted(request.ExecutionId);

            int exitCode = 0;
            string providerStatus = "Succeeded";
            string? errorMessage = null;

            // 3. Check for test vocabulary case
            if (!string.IsNullOrEmpty(request.VocabularyCase))
            {
                var vocab = request.VocabularyCase.ToLowerInvariant();
                switch (vocab)
                {
                    case "write_marker":
                        var markerPath = Path.Combine(workspaceRoot, "marker.txt");
                        pump.EmitOutput("stdout", "Writing marker file...\n");
                        await File.WriteAllTextAsync(markerPath, request.Prompt, linkedCts.Token);
                        pump.EmitOutput("stdout", "Marker file written successfully.\n");
                        exitCode = 0;
                        providerStatus = "Succeeded";
                        break;

                    case "stream_lines":
                        pump.EmitOutput("stdout", "First stream line from worker.\n");
                        await Task.Delay(100, linkedCts.Token);
                        pump.EmitOutput("stdout", "Second stream line from worker.\n");
                        exitCode = 0;
                        providerStatus = "Succeeded";
                        break;

                    case "wait_cancelled":
                        pump.EmitOutput("stdout", "Waiting until cancelled...\n");
                        try
                        {
                            await Task.Delay(Timeout.Infinite, linkedCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            pump.EmitOutput("stderr", "Process received cancellation signal.\n");
                            exitCode = 130;
                            providerStatus = "Cancelled";
                        }
                        break;

                    case "fail_exit":
                        pump.EmitOutput("stderr", "Simulated fixture failure.\n");
                        exitCode = 42;
                        providerStatus = "Failed";
                        errorMessage = "Simulated fixture failure with exit code 42.";
                        break;

                    case "spawn_child":
                        pump.EmitOutput("stdout", "Spawning child process...\n");
                        var childPath = Path.Combine(workspaceRoot, "child_created.txt");
                        await File.WriteAllTextAsync(childPath, "Child process output", linkedCts.Token);
                        exitCode = 0;
                        providerStatus = "Succeeded";
                        break;

                    default:
                        pump.EmitOutput("stderr", $"Unknown vocabulary case: {vocab}\n");
                        exitCode = 1;
                        providerStatus = "Failed";
                        break;
                }
            }
            else
            {
                // Real provider invocation:
                // Google AI Pro wrapping constraint applies to production 'agy' provider
                if (request.ProviderKey.Equals("agy", StringComparison.OrdinalIgnoreCase))
                {
                    exitCode = 1;
                    providerStatus = "Failed";
                    errorMessage = "ConsumerPlanApplicationWrappingUnsupported";
                    pump.EmitOutput("stderr", "Provider 'agy' is unavailable under Google AI Pro consumer plan wrapping restriction.\n");
                }
                else
                {
                    pump.EmitOutput("stdout", $"Executing job: {request.Prompt}\n");
                    exitCode = 0;
                    providerStatus = "Succeeded";
                }
            }

            // 4. Capture after-manifest and compute diff
            var afterManifest = FileManifestCollector.CaptureSnapshot(workspaceRoot);
            var diffJson = FileManifestCollector.ComputeDiffJson(beforeManifest, afterManifest);

            // 5. Emit exit frame
            pump.EmitExit(exitCode, providerStatus, errorMessage, diffJson);
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            var afterManifest = FileManifestCollector.CaptureSnapshot(workspaceRoot);
            pump.EmitExit(130, "Cancelled", "Execution was cancelled.", null);
            return 130;
        }
        catch (Exception ex)
        {
            pump.EmitExit(1, "Failed", ex.Message, null);
            return 1;
        }
        finally
        {
            RunRegistry.Unregister(request.ExecutionId);
        }
    }
}
