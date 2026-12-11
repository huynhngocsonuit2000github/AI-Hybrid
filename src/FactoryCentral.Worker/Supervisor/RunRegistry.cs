using System;
using System.Diagnostics;
using System.Threading;

namespace WorkerManager.Worker.Supervisor;

public class RunRegistry
{
    private static readonly object Lock = new();
    private static Guid? _currentExecutionId;
    private static CancellationTokenSource? _currentCts;
    private static Process? _currentProcess;

    public static bool TryRegister(Guid executionId, CancellationTokenSource cts)
    {
        lock (Lock)
        {
            if (_currentExecutionId != null)
            {
                return false; // Supervisor only executes one run at a time
            }
            _currentExecutionId = executionId;
            _currentCts = cts;
            return true;
        }
    }

    public static void AttachProcess(Guid executionId, Process proc)
    {
        lock (Lock)
        {
            if (_currentExecutionId == executionId)
            {
                _currentProcess = proc;
            }
        }
    }

    public static bool Cancel(Guid executionId)
    {
        lock (Lock)
        {
            if (_currentExecutionId == executionId && _currentCts != null)
            {
                try
                {
                    _currentCts.Cancel();
                    if (_currentProcess != null && !_currentProcess.HasExited)
                    {
                        try { _currentProcess.Kill(entireProcessTree: true); } catch { }
                    }
                    return true;
                }
                catch { }
            }
            return false;
        }
    }

    public static void Unregister(Guid executionId)
    {
        lock (Lock)
        {
            if (_currentExecutionId == executionId)
            {
                _currentExecutionId = null;
                _currentCts = null;
                _currentProcess = null;
            }
        }
    }
}
