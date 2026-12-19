using FactoryCentral.Application.Contracts;
using FactoryCentral.Infrastructure.Connectivity;

namespace FactoryCentral.Infrastructure.Execution;

public static class AgentVerification
{
    public const string EnvironmentBlocked = "environment_blocked";

    public static bool IsEnvironmentFailure(WorkerResult result)
    {
        if (result.Success) return false;
        var output = $"{result.Stdout}\n{result.Stderr}";
        return output.Contains("RUNNER_VERIFICATION:environment_blocked", StringComparison.Ordinal) ||
            output.Contains("NETSDK1045:", StringComparison.OrdinalIgnoreCase) ||
            (output.Contains("You must install or update .NET to run this application", StringComparison.OrdinalIgnoreCase) &&
             output.Contains("Framework:", StringComparison.OrdinalIgnoreCase));
    }

    public static bool Supported(string? profile) => profile is null or "python-health";

    public const string PythonHealthContract = "The verification profile starts app.py with Python 3. " +
        "Use port 8080 and return HTTP 200 with JSON {\"status\":\"ok\"} for GET /health. " +
        "The worker uses an isolated network and cannot download dependencies during verification.";

    public static Task<WorkerResult> Check(WorkerSshClient ssh, StoredWorkerRef worker, string path, int seconds,
        CancellationToken stop)
    {
        var command = "set -- '" + path.Replace("'", "'\"'\"'") + "' '" + seconds + "'\n" +
            PythonHealthScript.ReplaceLineEndings("\n");
        return ssh.Run(worker, command, "/", seconds + 3, stop);
    }

    private const string PythonHealthScript = """
        set -eu
        path=$1 seconds=$2
        command -v bwrap >/dev/null && command -v python3 >/dev/null || exit 78
        exec timeout --kill-after=2s "${seconds}s" bwrap --unshare-all --die-with-parent --new-session --clearenv \
            --ro-bind /usr /usr --ro-bind /bin /bin --ro-bind-try /lib /lib --ro-bind-try /lib64 /lib64 \
            --proc /proc --dev /dev --tmpfs /tmp --ro-bind "$path" /app --tmpfs /app/.git --chdir /app \
            --setenv HOME /tmp --setenv PATH /usr/bin:/bin --setenv LANG C.UTF-8 --setenv PORT 8080 \
            /usr/bin/python3 -I -B - <<'RUNNER_VERIFY'
        import json
        import subprocess
        import sys
        import tempfile
        import time
        from pathlib import Path
        from urllib.error import URLError
        from urllib.request import urlopen

        source = Path('app.py')
        compile(source.read_bytes(), str(source), 'exec')
        with tempfile.TemporaryFile() as output:
            with subprocess.Popen([sys.executable, '-E', '-s', '-B', str(source)],
                                  stdin=subprocess.DEVNULL, stdout=output, stderr=output) as service:
                try:
                    for _ in range(20):
                        if service.poll() is not None:
                            output.seek(0)
                            raise SystemExit('app.py exited during startup.\n' + output.read(2000).decode(errors='replace'))
                        try:
                            with urlopen('http://127.0.0.1:8080/health', timeout=0.25) as response:
                                data = json.loads(response.read(4096))
                                if response.status != 200 or not isinstance(data, dict) or data.get('status') != 'ok':
                                    raise SystemExit('Expected HTTP 200 and JSON status ok from GET /health.')
                                break
                        except URLError:
                            time.sleep(0.25)
                    else:
                        raise SystemExit('GET /health did not return a successful response on port 8080.')
                finally:
                    if service.poll() is None:
                        service.kill()
        print('Python syntax and GET /health passed.')
        RUNNER_VERIFY
        """;
}
