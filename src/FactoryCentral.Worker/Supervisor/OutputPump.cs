using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace WorkerManager.Worker.Supervisor;

public class OutputPump
{
    private readonly TextWriter _writer;
    private readonly object _writeLock = new();

    public OutputPump(TextWriter writer)
    {
        _writer = writer;
    }

    public void Emit(SupervisorFrame frame)
    {
        var json = JsonSerializer.Serialize(frame);
        lock (_writeLock)
        {
            _writer.WriteLine(json);
            _writer.Flush();
        }
    }

    public void EmitStarted(Guid executionId)
    {
        Emit(new SupervisorFrame
        {
            V = 1,
            Kind = "started",
            ExecutionId = executionId
        });
    }

    public void EmitOutput(string stream, string text)
    {
        Emit(new SupervisorFrame
        {
            V = 1,
            Kind = "output",
            Stream = stream,
            Text = text
        });
    }

    public void EmitExit(int exitCode, string providerStatus, string? error = null, string? manifestJson = null)
    {
        Emit(new SupervisorFrame
        {
            V = 1,
            Kind = "exit",
            ExitCode = exitCode,
            ProviderStatus = providerStatus,
            Error = error,
            ManifestJson = manifestJson
        });
    }
}
