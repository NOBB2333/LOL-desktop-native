using System.Globalization;
using System.Text.RegularExpressions;

namespace LolDesktop.Lcu;

/// <summary>Credentials needed to connect to the local League Client and optional Riot Client services.</summary>
public sealed record LockfileCredentials(
    int Port,
    string Password,
    string Protocol,
    int Pid,
    string? SourcePath,
    string? RiotClientPort,
    string? RiotClientAuthToken,
    string? PlatformId);

/// <summary>Discovers LCU credentials from an optional process probe callback or standard lockfile locations.</summary>
public static partial class LockfileDiscovery
{
    private static readonly string[] StaticCandidatePaths =
    [
        "C:/Riot Games/League of Legends/lockfile",
        "C:/ProgramData/Riot Games/Metadata/league_of_legends.live/lockfile",
        "C:/Program Files/Riot Games/League of Legends/lockfile",
        "C:/Program Files (x86)/Riot Games/League of Legends/lockfile",
        "lockfile"
    ];

    private static readonly (string EnvVar, string RelativePath)[] EnvCandidateSpecs =
    [
        ("PROGRAMDATA", "Riot Games/Metadata/league_of_legends.live/lockfile"),
        ("LOCALAPPDATA", "Riot Games/League of Legends/lockfile"),
        ("PROGRAMFILES", "Riot Games/League of Legends/lockfile"),
        ("PROGRAMFILES(X86)", "Riot Games/League of Legends/lockfile")
    ];

    /// <summary>
    /// Discovers credentials using an optional process command-line probe callback first,
    /// followed by custom paths, known Windows install locations, environment directories, and <c>lockfile</c>.
    /// </summary>
    public static LockfileCredentials? Discover(
        IEnumerable<string>? customPaths = null,
        Func<(int Port, string Token, string? RiotPort, string? RiotToken, string? PlatformId, string? Dir)?>? processProbe = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        (int Port, string Token, string? RiotPort, string? RiotToken, string? PlatformId, string? Dir)? probe = null;
        if (processProbe is not null)
        {
            probe = processProbe();
            if (probe is { } p && IsValidPort(p.Port) && !string.IsNullOrWhiteSpace(p.Token))
            {
                return new LockfileCredentials(
                    p.Port,
                    p.Token.Trim(),
                    "https",
                    0,
                    NormalizeOptional(p.Dir),
                    NormalizePort(p.RiotPort),
                    NormalizeOptional(p.RiotToken),
                    NormalizeOptional(p.PlatformId));
            }
        }

        List<string> candidates = BuildCandidateList(customPaths, probe?.Dir, environment);
        foreach (string path in candidates)
        {
            string? content = TryReadLockfile(path);
            if (content is null) continue;

            LockfileCredentials? parsed = TryParseLockfile(content, path);
            if (parsed is null) continue;

            if (probe is { } p)
            {
                return parsed with
                {
                    RiotClientPort = parsed.RiotClientPort ?? NormalizePort(p.RiotPort),
                    RiotClientAuthToken = parsed.RiotClientAuthToken ?? NormalizeOptional(p.RiotToken),
                    PlatformId = parsed.PlatformId ?? NormalizeOptional(p.PlatformId)
                };
            }

            return parsed;
        }

        return null;
    }

    /// <summary>Returns the deduplicated ordered list of lockfile candidate paths.</summary>
    public static IReadOnlyList<string> GetCandidatePaths(
        IEnumerable<string>? customPaths = null,
        IReadOnlyDictionary<string, string?>? environment = null) =>
        BuildCandidateList(customPaths, null, environment);

    /// <summary>Parses a lockfile string in <c>name:pid:port:password:protocol</c> format.</summary>
    public static LockfileCredentials? TryParseLockfile(string? content, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        string trimmed = content.Trim().TrimStart('\uFEFF');
        string[] parts = trimmed.Split(':');
        if (parts.Length != 5) return null;

        string name = parts[0].Trim();
        string pidText = parts[1].Trim();
        string portText = parts[2].Trim();
        string password = parts[3].Trim();
        string protocol = parts[4].Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(password) || string.IsNullOrEmpty(protocol))
            return null;
        if (!int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid < 0)
            return null;
        if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || !IsValidPort(port))
            return null;
        if (protocol is not ("https" or "http"))
            return null;

        return new LockfileCredentials(port, password, protocol, pid, sourcePath, null, null, null);
    }

    /// <summary>Extracts LCU and Riot Client parameters from a <c>LeagueClientUx</c> command line.</summary>
    public static (int Port, string Token, string? RiotPort, string? RiotToken, string? PlatformId, string? Dir)? TryParseCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;

        string? portText = ExtractArg(commandLine, AppPortRegex());
        string? token = ExtractArg(commandLine, AuthTokenRegex());
        string? riotPort = NormalizePort(ExtractArg(commandLine, RiotClientPortRegex()));
        string? riotToken = NormalizeOptional(ExtractArg(commandLine, RiotClientTokenRegex()));
        string? platformId = NormalizeOptional(ExtractArg(commandLine, RegionRegex()));
        string? dir = NormalizeOptional(ExtractArg(commandLine, InstallDirRegex()));

        int port = 0;
        if (portText is not null && int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) && IsValidPort(parsedPort))
            port = parsedPort;

        if (port == 0 && string.IsNullOrEmpty(token) && dir is null)
            return null;

        return (port, token ?? "", riotPort, riotToken, platformId, dir);
    }

    /// <summary>Reads a lockfile using shared read/write/delete access so active game clients do not block reads.</summary>
    public static string? TryReadLockfile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static List<string> BuildCandidateList(
        IEnumerable<string>? customPaths,
        string? probeDir,
        IReadOnlyDictionary<string, string?>? environment)
    {
        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var result = new List<string>(16);

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            string trimmed = candidate.Trim();
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(probeDir))
            Add(Path.Combine(probeDir.Trim(), "lockfile"));

        if (customPaths is not null)
        {
            foreach (string path in customPaths)
                Add(path);
        }

        foreach (string path in StaticCandidatePaths)
            Add(path);

        foreach ((string envVar, string relativePath) in EnvCandidateSpecs)
        {
            string? baseDir = environment is not null && environment.TryGetValue(envVar, out string? value)
                ? value
                : Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(baseDir))
                Add(Path.Combine(baseDir.Trim(), relativePath));
        }

        return result;
    }

    private static string? ExtractArg(string commandLine, Regex regex)
    {
        Match match = regex.Match(commandLine);
        if (!match.Success) return null;
        string raw = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups.Count > 2 && match.Groups[2].Success
                ? match.Groups[2].Value
                : "";
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static bool IsValidPort(int port) => port is > 0 and <= 65535;

    private static string? NormalizePort(string? raw)
    {
        string? trimmed = NormalizeOptional(raw);
        if (trimmed is null) return null;
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && IsValidPort(port)
            ? port.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("--app-port=\"?(\\d+)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppPortRegex();

    [GeneratedRegex("--remoting-auth-token=\"?([^\"\\s]+)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthTokenRegex();

    [GeneratedRegex("--riotclient-app-port=\"?(\\d+)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RiotClientPortRegex();

    [GeneratedRegex("--riotclient-auth-token=\"?([^\"\\s]+)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RiotClientTokenRegex();

    [GeneratedRegex("--region=\"?([^\"\\s]+)\"?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegionRegex();

    [GeneratedRegex("--install-directory=(?:\"([^\"]+)\"|([^\\s\"]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstallDirRegex();
}
