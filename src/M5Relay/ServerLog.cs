using System.Threading.Channels;

namespace BetterConnection.M5Relay;

internal static class ServerLog
{
    private static readonly Channel<string> Events = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
    });
    private static readonly Task Writer = Task.Run(WriteEventsAsync);
    private static int _dropped;
    private static string? _file;
    private static int _limit, _backups;

    public static void EnableFiles(string state, int limit, int backups)
    {
        _limit = limit;
        _backups = backups;
        _file = Path.Combine(state, "server.log");
    }

    private static void WriteLine(string message)
    {
        if (_file is { } path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length + System.Text.Encoding.UTF8.GetByteCount(message + Environment.NewLine) > _limit)
                {
                    for (int i = _backups; i > 0; i--)
                    {
                        string source = i == 1 ? path : $"{path}.{i - 1}";
                        if (File.Exists(source)) File.Move(source, $"{path}.{i}", overwrite: true);
                    }
                }
                File.AppendAllText(path, message + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _file = null;
                Console.Error.WriteLine(Format("WARN", "File log unavailable. Continuing with console logging."));
            }
        }
        Console.WriteLine(message);
    }

    public static void Info(string message) => Enqueue("INFO", message);
    public static void Warn(string message) => Enqueue("WARN", message);

    private static void Enqueue(string level, string message)
    {
        if (!Events.Writer.TryWrite(Format(level, message))) Interlocked.Increment(ref _dropped);
    }

    private static string Format(string level, string message) =>
        FormattableString.Invariant($"[{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC] [{level}] {message}");

    private static async Task WriteEventsAsync()
    {
        try
        {
            await foreach (string message in Events.Reader.ReadAllAsync())
            {
                int dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped != 0) WriteLine(Format("WARN", $"Skipped {dropped} service events while the console was busy"));
                WriteLine(message);
            }
        }
        catch (IOException) { Events.Writer.TryComplete(); }
    }

    public static async Task FinishAsync()
    {
        Events.Writer.TryComplete();
        // A console consumer cannot keep the server alive after its network listeners close.
        try { await Writer.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { }
    }
}
