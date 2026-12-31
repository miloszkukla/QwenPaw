using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using QwenPaw.Hub;

namespace QwenPaw.Cli;

internal static class Hub
{
    private const string Usage = """
        hub init-admin <username> --root <directory> [--password-stdin]
        hub serve --root <directory> --trusted-local [--port <0-65535>] [--capacity <1-128>]
            [--local-endpoint http://127.0.0.1:PORT/v1 --model <name> [--context-tokens <count>] [--max-tokens <count>]]

        Use a dedicated private Hub directory. The initial password must be entered twice.
        --password-stdin reads two lines from a pipe. Never put passwords in arguments.
        The service binds to 127.0.0.1 and shares one OS identity across trusted members.
        Offline status is the default. Local inference allows text chat without tools or file access.
        For finite budgets, --context-tokens must be the operator-verified server input limit.
        """;

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args is [] or ["--help"] or ["-h"] or ["help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        bool init = args is ["init-admin", _, ..];
        if (!init && args[0] != "serve" || init && args[1].StartsWith('-'))
            throw new ArgumentException(Usage);

        bool trusted = false, stdin = false;
        int port = 8000, capacity = 20;
        string? root = null, endpoint = null, model = null;
        int? contextTokens = null, maxTokens = null;
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (int i = init ? 2 : 1; i < args.Length; i++)
        {
            string key = args[i];
            if (!seen.Add(key)) throw new ArgumentException(Usage);
            string Value()
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                    throw new ArgumentException(Usage);
                return args[i];
            }
            switch (key)
            {
                case "--root": root = Path.GetFullPath(Value()); break;
                case "--password-stdin" when init: stdin = true; break;
                case "--trusted-local" when !init: trusted = true; break;
                case "--local-endpoint" when !init: endpoint = Value(); break;
                case "--model" when !init: model = Value(); break;
                case "--context-tokens" when !init: contextTokens = Number(Value(), 256, 1048576); break;
                case "--max-tokens" when !init: maxTokens = Number(Value(), 1, 65536); break;
                case "--port" when !init: port = Number(Value(), 0, 65535); break;
                case "--capacity" when !init: capacity = Number(Value(), 1, 128); break;
                default: throw new ArgumentException(Usage);
            }
        }

        if (root == null || !init && !trusted)
            throw new ArgumentException(Usage);
        HubLauncher launcher = LocalHubRuntime.LaunchAsync;
        if (endpoint != null || model != null || contextTokens != null || maxTokens != null)
        {
            if (model == null || !Uri.TryCreate(endpoint, UriKind.Absolute, out var address))
                throw new ArgumentException(Usage);
            launcher = LocalHubRuntime.WithInference(address, model, contextTokens, maxTokens ?? 512);
            if (address.Port == port)
                throw new ArgumentException("Choose different ports for the Hub and model server.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        bool existing = File.Exists(Path.Combine(root, "control.db")) && File.Exists(Path.Combine(root, "hub.lock"));
        if (!existing && Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new ArgumentException("Choose a dedicated empty Hub directory.");
        if (!init && !existing)
            throw new InvalidOperationException("Run hub init-admin for this directory first.");

        await using var hub = new PawHub(root, launcher, capacity);
        if (init)
        {
            if (hub.Accounts.HasUsers())
                throw new InvalidOperationException("This Hub is already initialized.");
            if (stdin != Console.IsInputRedirected)
                throw new ArgumentException("Use an interactive terminal or pipe two lines with --password-stdin.");
            var password = ReadPassword("Initial password", stdin, cancellationToken);
            if (password != ReadPassword("Confirm password", stdin, cancellationToken))
                throw new ArgumentException("The passwords did not match.");
            cancellationToken.ThrowIfCancellationRequested();
            hub.Accounts.InitializeAdmin(args[1], password);
            Console.WriteLine("Hub administrator initialized.");
            return 0;
        }

        if (!hub.Accounts.HasUsers())
            throw new InvalidOperationException("Run hub init-admin for this directory first.");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var terminate = OperatingSystem.IsWindows() ? null :
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
            {
                signal.Cancel = true;
                stop.Cancel();
            });
        await using var app = hub.Build(port);
        using var stopping = app.Lifetime.ApplicationStopping.Register(stop.Cancel);
        try
        {
            await app.StartAsync(stop.Token);
            Console.WriteLine($"Trusted local Hub listening on {app.Urls.Single()}");
            Console.WriteLine(model == null
                ? "Offline status only. Model inference and external tools are disabled."
                : $"Local inference with {model}. Workspace access and tools are disabled.");
            await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            // Cancel active subscriptions and launches before waiting for Kestrel to drain.
            var drain = hub.Profiles.DisposeAsync().AsTask();
            try { await app.StopAsync(); }
            finally { await drain; }
        }
        return 0;
    }

    private static int Number(string value, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result) ||
            result < min || result > max)
            throw new ArgumentException(Usage);
        return result;
    }

    private static string ReadPassword(string label, bool stdin, CancellationToken cancellationToken) =>
        SecretInput.Read(label, stdin, cancellationToken);
}

internal static class SecretInput
{
    internal static string Read(string label, bool stdin, CancellationToken cancellationToken, bool variable = false)
    {
        if (!stdin) Console.Error.Write($"{label} > ");
        var secret = new StringBuilder();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                char c;
                if (stdin)
                {
                    int input = Console.In.Read();
                    if (input < 0 && secret.Length == 0 && variable)
                        throw new ArgumentException("Supply the value on standard input.");
                    if (input < 0 && secret.Length == 0)
                        throw new ArgumentException("Supply the password and confirmation on separate lines.");
                    if (input < 0 || input == '\n') break;
                    if (input == '\r' && Console.In.Peek() == '\n') continue;
                    c = (char)input;
                }
                else
                {
                    if (!Console.KeyAvailable)
                    {
                        cancellationToken.WaitHandle.WaitOne(50);
                        continue;
                    }
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Enter) break;
                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (secret.Length > 0) secret.Length--;
                        continue;
                    }
                    if (char.IsControl(key.KeyChar)) continue;
                    c = key.KeyChar;
                }
                if (secret.Length >= (variable ? 8192 : 1024))
                    throw new ArgumentException(variable ? "The value is too long." : "The password is too long.");
                secret.Append(c);
            }
            if (!variable && secret.Length < 8) throw new ArgumentException("Use a password of at least eight characters.");
            return secret.ToString();
        }
        finally
        {
            secret.Clear();
            if (!stdin) Console.Error.WriteLine();
        }
    }
}
