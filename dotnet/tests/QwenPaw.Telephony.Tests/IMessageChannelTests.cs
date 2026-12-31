using System.Diagnostics;
using Microsoft.Data.Sqlite;
using QwenPaw.Channels;

namespace QwenPaw.Telephony.Tests;

public sealed class IMessageChannelTests
{
    private const string Phone = "+15550001111";
    private const string Session = "imessage:" + Phone;
    private static readonly TelephonyAccess Access = new([Phone], [Session]);
    private static readonly ChannelTarget Target = new(Session);

    private sealed class Sink(Action<IncomingMessage> accept) : IChannelHandler
    {
        public Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            accept(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Messages : IDisposable
    {
        private readonly DirectoryInfo _root;
        public string Database { get; }
        public string Program { get; }
        public string Arguments => Program + ".args";
        public string Variable { get; } = $"QWENPAW_TEST_IMSG_{Guid.NewGuid():N}";

        public Messages(string command = "exit 0")
        {
            Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "Unix executable fixture.");
            _root = Directory.CreateTempSubdirectory("imsg-");
            string path = _root.FullName;
            if (OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal))
                path = "/private" + path;
            Database = Path.Combine(path, "chat.db");
            Program = Path.Combine(path, "fake imsg");
            Execute("""
                CREATE TABLE message (text TEXT, is_from_me INTEGER, handle_id INTEGER, service TEXT);
                CREATE TABLE handle (id TEXT, service TEXT);
                CREATE TABLE chat (chat_identifier TEXT, service_name TEXT, style INTEGER);
                CREATE TABLE chat_message_join (message_id INTEGER, chat_id INTEGER);
                CREATE TABLE chat_handle_join (chat_id INTEGER, handle_id INTEGER);
                INSERT INTO handle VALUES ('+15550001111','iMessage'), ('other@example.test','iMessage');
                INSERT INTO chat VALUES ('+15550001111','iMessage',45), ('other@example.test','iMessage',45);
                INSERT INTO chat_handle_join VALUES (1,1),(2,2);
                INSERT INTO message VALUES ('history',0,1,'iMessage');
                INSERT INTO chat_message_join VALUES (1,1);
                """);
            File.WriteAllText(Program, $$"""
                #!/bin/sh
                if [ -n "${{Variable}}" ]; then exit 41; fi
                printf '%s\0' "$@" >> "$0.args"
                {{command}}

                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Execute(string sql)
        {
            var options = new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false };
            using var db = new SqliteConnection(options.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "BEGIN;\n" + sql + "\nCOMMIT;";
            command.ExecuteNonQuery();
        }

        public IMessageChannel Channel(TelephonyAccess? access = null, string prefix = "", TimeSpan? timeout = null) =>
            new(access ?? Access, Database, Program, isMacOS: true, TimeSpan.FromMilliseconds(10), prefix, timeout);

        public string[] ReadArguments() => File.ReadAllText(Arguments).Split('\0')[..^1];

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(Variable, null);
            _root.Delete(recursive: true);
        }
    }

    private static CancellationTokenSource Deadline()
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        return stop;
    }

    [Fact]
    public async Task WatchStartsAboveExistingRowsAndOnlyAcceptsUnambiguousDirectIMessageText()
    {
        using var fixture = new Messages();
        using var channel = fixture.Channel(prefix: "[bot]");
        using var stop = Deadline();
        List<IncomingMessage> events = [];
        var receiver = new Sink(message =>
        {
            events.Add(message);
            stop.Cancel();
        });
        var run = channel.RunAsync(receiver, stop.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.RunAsync(receiver, stop.Token));
        fixture.Execute("""
            INSERT INTO chat VALUES ('+15550001111','iMessage',43), ('+15550001111','iMessage',45),
                ('+15550001111','SMS',45), ('+15550001111','iMessage',45), ('+15550001111','iMessage',45);
            INSERT INTO chat_handle_join VALUES (3,1), (4,1), (4,2), (5,1), (6,2);
            INSERT INTO message VALUES ('self',1,1,'iMessage'), ('',0,1,'iMessage'), ('[bot] response',0,1,'iMessage'),
                ('unknown',0,2,'iMessage'), ('SMS',0,1,'SMS'), ('group',0,1,'iMessage'),
                ('two members',0,1,'iMessage'), ('SMS chat',0,1,'iMessage'), ('mismatched participant',0,1,'iMessage'),
                ('missing participant',0,1,'iMessage'), ('two chats',0,1,'iMessage'), ('  new message  ',0,1,'iMessage');
            INSERT INTO chat_message_join VALUES (2,1),(3,1),(4,1),(5,2),(6,1),(7,3),(8,4),(9,5),(10,6),
                (11,7),(12,1),(12,3),(13,1);
            """);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(new IncomingMessage("imessage", "imessage:row:13:1", Phone, Session, Target,
            "  new message  ", false), Assert.Single(events));
        Assert.False(File.Exists(fixture.Arguments));
    }

    [Fact]
    public async Task HostFailureRetainsTheOriginalEventAndReleasesReadTransaction()
    {
        using var fixture = new Messages();
        using var channel = fixture.Channel();
        using var stop = Deadline();
        List<IncomingMessage> received = [];
        var firstRun = channel.RunAsync(new Sink(message =>
        {
            received.Add(message);
            fixture.Execute("UPDATE message SET text='edited after callback' WHERE ROWID=2;");
            throw new InvalidOperationException("admission");
        }), stop.Token);
        fixture.Execute("""
            INSERT INTO message VALUES ('original',0,1,'iMessage'), ('next',0,1,'iMessage');
            INSERT INTO chat_message_join VALUES (2,1),(3,1);
            """);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => firstRun);
        Assert.Equal("admission", error.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync(new Sink(message =>
        {
            received.Add(message);
            if (message.Text == "next") stop.Cancel();
        }), stop.Token));
        Assert.Equal(["original", "original", "next"], received.Select(m => m.Text));
        Assert.Equal(received[0], received[1]);
        Assert.Equal("imessage:row:3:1", received[2].EventId);
    }

    [Fact]
    public async Task ExactSenderAndSessionAreBothRequiredAcrossPollBatches()
    {
        using var fixture = new Messages();
        var access = new TelephonyAccess([Phone, "Other@example.test"], [Session, "imessage:other@example.test"]);
        using var channel = fixture.Channel(access);
        using var stop = Deadline();
        List<IncomingMessage> events = [];
        var run = channel.RunAsync(new Sink(message =>
        {
            events.Add(message);
            stop.Cancel();
        }), stop.Token);
        fixture.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<70)
                INSERT INTO message SELECT 'other',0,2,'iMessage' FROM n;
            INSERT INTO chat_message_join SELECT ROWID,2 FROM message WHERE ROWID>1;
            INSERT INTO message VALUES ('accepted',0,1,'iMessage');
            INSERT INTO chat_message_join VALUES (72,1);
            """);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal("imessage:row:72:1", Assert.Single(events).EventId);
    }

    [Fact]
    public async Task DirectSendUsesOneArgumentPerValueDrainsBothPipesAndClearsInheritedEnvironment()
    {
        using var fixture = new Messages("printf '%090000d' 0\nprintf '%090000d' 0 >&2");
        Environment.SetEnvironmentVariable(fixture.Variable, Guid.NewGuid().ToString("N"));
        using var channel = fixture.Channel();
        using var stop = Deadline();
        string text = "  $(touch MUST_NOT_EXIST) \"quoted\" 'single'\nline 🚀  ";
        var id = Assert.Single(await channel.SendAsync(Target, text, stop.Token));
        Assert.StartsWith("imessage:send:", id);
        Assert.Equal(["send", "--service", "imessage", "--to", Phone, "--text", text], fixture.ReadArguments());
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Program)!, "MUST_NOT_EXIST")));
    }

    [Fact]
    public async Task InvalidOrUnauthorizedArgumentsNeverLaunchTheCommand()
    {
        using var fixture = new Messages();
        var access = new TelephonyAccess([Phone, "--file", "+1,+2", "5550001111"],
            [Session, "imessage:--file", "imessage:+1,+2", "imessage:other@example.test", "imessage:5550001111", Phone]);
        using var channel = fixture.Channel(access);
        using var stop = Deadline();
        foreach (var target in new ChannelTarget[]
        {
            new(Phone), new(Session, "thread"), new("imessage:--file"), new("imessage:+1,+2"),
            new("imessage:other@example.test"), new("imessage:+15550002222"), new("imessage:5550001111")
        })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(target, "denied", stop.Token));
        foreach (var text in new[] { " ", "nul\0suffix", new string('é', 32769), "\ud800" })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => channel.SendAsync(Target, text, stop.Token));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.SendAsync(Target, "late", stop.Token));
        Assert.False(File.Exists(fixture.Arguments));
    }

    [Fact]
    public async Task FailureIsNotRetriedAndDoesNotIncludeProcessOutput()
    {
        using var fixture = new Messages("echo 'private output' >&2\nexit 4");
        using var channel = fixture.Channel();
        using var stop = Deadline();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            channel.SendAsync(Target, "--file", stop.Token));
        Assert.Contains("unknown", error.Message);
        Assert.DoesNotContain("private output", error.ToString());
        Assert.Equal(["send", "--service", "imessage", "--to", Phone, "--text=--file"], fixture.ReadArguments());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutAndCancellationTerminateTheOwnedCommand(bool cancel)
    {
        using var fixture = new Messages("printf '%s' \"$$\" > \"$0.pid\"\nwhile :; do :; done");
        using var channel = fixture.Channel(timeout: cancel ? null : TimeSpan.FromMilliseconds(500));
        using var stop = Deadline();
        var send = channel.SendAsync(Target, "once", stop.Token);
        string file = fixture.Program + ".pid";
        while (!File.Exists(file) || new FileInfo(file).Length == 0) await Task.Delay(10, stop.Token);
        int pid = int.Parse(await File.ReadAllTextAsync(file, stop.Token));
        using var process = Process.GetProcessById(pid);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        }
        else
            await Assert.ThrowsAsync<TimeoutException>(() => send);
        Assert.True(process.HasExited);
        Assert.Equal(7, fixture.ReadArguments().Length);
    }

    [Fact]
    public async Task ReplacedDatabaseAndMutatedExecutableFailClosed()
    {
        using var fixture = new Messages();
        using var channel = fixture.Channel();
        using var stop = Deadline();
        await File.AppendAllTextAsync(fixture.Program, "echo changed\n", stop.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => channel.SendAsync(Target, "blocked", stop.Token));
        using var watcher = fixture.Channel();
        var run = watcher.RunAsync(new Sink(_ => Assert.Fail("Unexpected callback.")), stop.Token);
        File.Move(fixture.Database, fixture.Database + ".old");
        File.Copy(fixture.Database + ".old", fixture.Database);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => run);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => watcher.SendAsync(Target, "blocked", stop.Token));
        Assert.False(File.Exists(fixture.Arguments));
    }

    [Fact]
    public void RequiresAbsoluteExistingRegularFilesAndMacOS()
    {
        using var fixture = new Messages();
        Assert.Throws<PlatformNotSupportedException>(() =>
            new IMessageChannel(Access, fixture.Database, fixture.Program, isMacOS: false));
        if (!OperatingSystem.IsMacOS())
            Assert.Throws<PlatformNotSupportedException>(() =>
                new IMessageChannel(Access, fixture.Database, fixture.Program));
        Assert.Throws<ArgumentException>(() => new IMessageChannel(Access, "chat.db", fixture.Program, true));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new IMessageChannel(Access, fixture.Database, fixture.Program, true, TimeSpan.Zero));
        string missing = fixture.Database + ".missing";
        Assert.Throws<UnauthorizedAccessException>(() => new IMessageChannel(Access, missing, fixture.Program, true));
        Assert.False(File.Exists(missing));
        File.CreateSymbolicLink(fixture.Program + ".link", fixture.Program);
        Assert.Throws<UnauthorizedAccessException>(() =>
            new IMessageChannel(Access, fixture.Database, fixture.Program + ".link", true));
        Assert.False(File.Exists(fixture.Arguments));
    }
}
