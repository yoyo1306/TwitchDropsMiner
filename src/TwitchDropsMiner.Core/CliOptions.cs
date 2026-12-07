namespace TwitchDropsMiner.Core;

public sealed class CliOptions
{
    public bool StartInTray { get; init; }
    public bool EnableLogFile { get; init; }
    public bool DumpMode { get; init; }
    public bool DebugWebSocket { get; init; }
    public bool DebugGql { get; init; }
    public bool ShowVersion { get; init; }
    public bool PreviewStress { get; init; }
    public int Verbosity { get; init; }

    public static CliOptions Parse(string[] args)
    {
        bool tray = false;
        bool log = false;
        bool dump = false;
        bool debugWs = false;
        bool debugGql = false;
        bool showVersion = false;
        bool previewStress = false;
        int verbosity = 0;

        foreach (string raw in args)
        {
            string arg = raw.Trim();
            if (string.IsNullOrEmpty(arg)) continue;

            if (arg.Equals("--tray", StringComparison.OrdinalIgnoreCase))
            {
                tray = true;
            }
            else if (arg.Equals("--log", StringComparison.OrdinalIgnoreCase))
            {
                log = true;
            }
            else if (arg.Equals("--dump", StringComparison.OrdinalIgnoreCase))
            {
                dump = true;
            }
            else if (arg.Equals("--debug-ws", StringComparison.OrdinalIgnoreCase))
            {
                debugWs = true;
            }
            else if (arg.Equals("--debug-gql", StringComparison.OrdinalIgnoreCase))
            {
                debugGql = true;
            }
            else if (arg.Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                showVersion = true;
            }
            else if (arg.Equals("--preview-stress", StringComparison.OrdinalIgnoreCase))
            {
                previewStress = true;
            }
            else if (arg.Length >= 2 && arg[0] == '-' && arg.Skip(1).All(c => c == 'v' || c == 'V'))
            {
                verbosity = Math.Min(4, verbosity + arg.Length - 1);
            }
        }

        return new CliOptions
        {
            StartInTray = tray,
            EnableLogFile = log,
            DumpMode = dump,
            DebugWebSocket = debugWs,
            DebugGql = debugGql,
            ShowVersion = showVersion,
            PreviewStress = previewStress,
            Verbosity = verbosity,
        };
    }
}
