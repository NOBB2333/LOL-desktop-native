using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using LolDesktop.Core.Domain;
using LolDesktop.Platform.Common;
using Microsoft.Win32;

namespace LolDesktop.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed class Win32ClientLauncher : IClientLauncher
{
    private const int MaxEntries = 8;

    private static readonly string[] PriorityOrder =
    [
        "tcls",
        "wegame-launcher",
        "wegame",
        "league-client",
        "riot-client"
    ];

    public IReadOnlyList<ClientLaunchEntry> DiscoverInstallations()
    {
        var candidates = new List<Candidate>();

        // 1. HKCU\Software\Tencent\LOL (InstallPath)
        string? lolInstall = TryReadRegistryString(Registry.CurrentUser, @"Software\Tencent\LOL", "InstallPath");
        if (!string.IsNullOrWhiteSpace(lolInstall))
            AddLolRootCandidates(candidates, lolInstall, @"注册表 HKCU\Software\Tencent\LOL");

        // 2. HKCU\wegame\DefaultIcon
        string? wegameIcon = TryReadRegistryString(Registry.CurrentUser, @"wegame\DefaultIcon", null);
        if (!string.IsNullOrWhiteSpace(wegameIcon))
        {
            string? wegameExe = ParseExecutableFromIconValue(wegameIcon);
            if (!string.IsNullOrWhiteSpace(wegameExe))
                AddCandidate(candidates, "wegame", "WeGame 客户端", @"注册表 HKCU\wegame\DefaultIcon", wegameExe);
        }

        // 3. %ProgramData%\Riot Games\RiotClientInstalls.json
        AddRiotInstallsFromJson(candidates);

        // 4. Environment paths
        AddEnvironmentCandidates(candidates);

        // 5. Fixed drive scan <X>:\WeGameApps\英雄联盟
        AddFixedDriveCandidates(candidates);

        var result = new List<ClientLaunchEntry>(MaxEntries);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var countsByKind = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string kind in PriorityOrder)
        {
            foreach (Candidate c in candidates)
            {
                if (!string.Equals(c.Kind, kind, StringComparison.Ordinal))
                    continue;

                if (result.Count >= MaxEntries)
                    return result;

                string? fullPath = NormalizeExistingFile(c.Path);
                if (fullPath is null || !seenPaths.Add(fullPath))
                    continue;

                int count = countsByKind.TryGetValue(kind, out int existing) ? existing + 1 : 1;
                countsByKind[kind] = count;
                string id = count == 1 ? kind : $"{kind}-{count}";

                result.Add(new ClientLaunchEntry(id, c.Label, c.Detail, fullPath));
            }
        }

        return result;
    }

    public ClientLaunchResult Launch(string? id)
    {
        IReadOnlyList<ClientLaunchEntry> entries = DiscoverInstallations();
        if (entries.Count == 0)
            return new ClientLaunchResult(false, "未检测到可用的客户端安装", id ?? "", "");

        ClientLaunchEntry? entry = string.IsNullOrWhiteSpace(id)
            ? entries[0]
            : entries.FirstOrDefault(e => string.Equals(e.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            return new ClientLaunchResult(false, "未找到对应的客户端启动项", id ?? "", "");

        if (!File.Exists(entry.Path))
            return new ClientLaunchResult(false, "客户端可执行文件已不存在", entry.Id, entry.Label);

        try
        {
            string? workingDir = Path.GetDirectoryName(entry.Path);
            var startInfo = new ProcessStartInfo
            {
                FileName = entry.Path,
                UseShellExecute = false,
                WorkingDirectory = string.IsNullOrEmpty(workingDir) ? "" : workingDir
            };

            using Process? started = Process.Start(startInfo);
            if (started is null)
                return new ClientLaunchResult(false, "启动进程失败", entry.Id, entry.Label);

            return new ClientLaunchResult(true, "已启动客户端", entry.Id, entry.Label);
        }
        catch (Win32Exception ex)
        {
            return new ClientLaunchResult(false, ex.Message, entry.Id, entry.Label);
        }
        catch (InvalidOperationException ex)
        {
            return new ClientLaunchResult(false, ex.Message, entry.Id, entry.Label);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ClientLaunchResult(false, ex.Message, entry.Id, entry.Label);
        }
    }

    private static void AddLolRootCandidates(List<Candidate> candidates, string rawDir, string detail)
    {
        string dir = rawDir.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(dir))
            return;

        string root = dir;
        if (string.Equals(Path.GetFileName(dir), "LeagueClient", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent))
                root = parent;

            AddCandidate(candidates, "league-client", "英雄联盟客户端 (LeagueClient)", detail, Path.Combine(dir, "LeagueClient.exe"));
        }

        AddCandidate(candidates, "tcls", "WeGame 英雄联盟启动器", detail, Path.Combine(root, "Launcher", "Client.exe"));
        AddCandidate(candidates, "wegame-launcher", "WeGame 无缝启动器", detail, Path.Combine(root, "WeGameLauncher", "launcher.exe"));
        AddCandidate(candidates, "league-client", "英雄联盟客户端 (LeagueClient)", detail, Path.Combine(root, "LeagueClient", "LeagueClient.exe"));
        AddCandidate(candidates, "league-client", "英雄联盟客户端 (LeagueClient)", detail, Path.Combine(root, "LeagueClient.exe"));
    }

    private static void AddRiotInstallsFromJson(List<Candidate> candidates)
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrEmpty(programData))
            return;

        string jsonPath = Path.Combine(programData, "Riot Games", "RiotClientInstalls.json");
        if (!File.Exists(jsonPath))
            return;

        try
        {
            using FileStream stream = File.OpenRead(jsonPath);
            using JsonDocument doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            const string detail = "RiotClientInstalls.json";

            if (doc.RootElement.TryGetProperty("rc_default", out JsonElement rcDefault) &&
                rcDefault.ValueKind == JsonValueKind.String)
            {
                string? p = rcDefault.GetString();
                if (!string.IsNullOrWhiteSpace(p))
                    AddCandidate(candidates, "riot-client", "Riot Client", detail, p);
            }

            if (doc.RootElement.TryGetProperty("rc_live", out JsonElement rcLive) &&
                rcLive.ValueKind == JsonValueKind.String)
            {
                string? p = rcLive.GetString();
                if (!string.IsNullOrWhiteSpace(p))
                    AddCandidate(candidates, "riot-client", "Riot Client", detail, p);
            }

            if (doc.RootElement.TryGetProperty("associated_client", out JsonElement associated) &&
                associated.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in associated.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(prop.Name))
                    {
                        AddCandidate(
                            candidates,
                            "league-client",
                            "英雄联盟客户端 (LeagueClient)",
                            detail,
                            Path.Combine(prop.Name, "LeagueClient.exe"));
                    }

                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string? p = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(p))
                            AddCandidate(candidates, "riot-client", "Riot Client", detail, p);
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private static void AddEnvironmentCandidates(List<Candidate> candidates)
    {
        string[] envRoots =
        [
            Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "",
            Environment.GetEnvironmentVariable("ProgramFiles") ?? "",
            Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? ""
        ];

        foreach (string envRoot in envRoots)
        {
            if (string.IsNullOrWhiteSpace(envRoot))
                continue;

            AddCandidate(candidates, "wegame", "WeGame 客户端", "默认安装路径", Path.Combine(envRoot, "WeGame", "wegame.exe"));
            AddCandidate(candidates, "riot-client", "Riot Client", "默认安装路径", Path.Combine(envRoot, "Riot Games", "Riot Client", "RiotClientServices.exe"));
            AddCandidate(candidates, "league-client", "英雄联盟客户端 (LeagueClient)", "默认安装路径", Path.Combine(envRoot, "Riot Games", "League of Legends", "LeagueClient.exe"));
        }
    }

    private static void AddFixedDriveCandidates(List<Candidate> candidates)
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (DriveInfo drive in drives)
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    continue;

                string root = Path.Combine(drive.RootDirectory.FullName, "WeGameApps", "英雄联盟");
                AddLolRootCandidates(candidates, root, "扫盘探测");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void AddCandidate(List<Candidate> candidates, string kind, string label, string detail, string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            candidates.Add(new Candidate(kind, label, detail, path.Trim().Trim('"')));
    }

    private static string? TryReadRegistryString(RegistryKey hive, string subKey, string? valueName)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch (SecurityException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal static string? ParseExecutableFromIconValue(string rawValue)
    {
        string value = rawValue.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        if (value.StartsWith('"'))
        {
            int closing = value.IndexOf('"', 1);
            if (closing > 1)
                value = value[1..closing].Trim();
        }

        int comma = value.LastIndexOf(',');
        if (comma > 0 && int.TryParse(value[(comma + 1)..].Trim(), out _))
            value = value[..comma].Trim();

        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.EndsWith("wegame.exe", StringComparison.OrdinalIgnoreCase) ? value : null;
    }

    private static string? NormalizeExistingFile(string rawPath)
    {
        try
        {
            string fullPath = Path.GetFullPath(rawPath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(fullPath) ? fullPath : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (PathTooLongException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private readonly record struct Candidate(string Kind, string Label, string Detail, string Path);
}
