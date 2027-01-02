using System.Text.Json.Serialization;

namespace LolDesktop.Core.Domain;

public sealed class PlayerTagSettings
{
    public bool ShowSelfTag { get; set; } = true;
    public bool ShowTaggedTag { get; set; } = true;
    public bool ShowPremadeTeamTag { get; set; } = true;
    public bool ShowWinRateTeamTag { get; set; } = true;
    public bool ShowMetTag { get; set; } = true;
    public bool ShowPrivacyTag { get; set; } = true;
    public bool ShowWinningStreakTag { get; set; } = true;
    public bool ShowLosingStreakTag { get; set; } = true;
    public bool ShowGreatPerformanceTag { get; set; } = true;
    public bool ShowSuspiciousFlashPositionTag { get; set; } = true;
    public bool ShowEasyGankTag { get; set; } = true;
    public bool ShowSoloKillsTag { get; set; } = true;
    public bool ShowAverageKillDamageEfficiencyTag { get; set; } = true;

    public bool ShowAverageTeamDamageTag { get; set; }
    public bool ShowAverageTeamDamageTakenTag { get; set; }
    public bool ShowAverageTeamGoldTag { get; set; }
    public bool ShowAverageCsPerMinuteTag { get; set; }
    public bool ShowAverageDamageGoldEfficiencyTag { get; set; }
    public bool ShowAverageEnemyMissingPingsTag { get; set; }
    public bool ShowAverageVisionScoreTag { get; set; }
    public bool ShowAkariScoreTag { get; set; }
    public bool ShowSurrenderRateTag { get; set; } = true;

    public PlayerTagSettings Clone() => (PlayerTagSettings)MemberwiseClone();
}

public sealed class AppearanceConfig
{
    public string Theme { get; set; } = "mint";
    public string ColorMode { get; set; } = "light";
    public bool Compact { get; set; }
}

public sealed class ConnectionConfig
{
    public string Kind { get; set; } = "local";
    public string SshTarget { get; set; } = "";
    public string IdentityFile { get; set; } = "";
    public int ForwardedPort { get; set; }
}

public sealed class ShortcutDefinition
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Key { get; set; } = "";
    public string Target { get; set; } = "ally";
    public string Template { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public ShortcutDefinition Clone() => new()
    {
        Id = Id,
        Label = Label,
        Key = Key,
        Target = Target,
        Template = Template,
        Enabled = Enabled
    };
}

public sealed class AutomationConfig
{
    public bool Enabled { get; set; }
    public bool AdvisoryMode { get; set; } = true;
    public bool AutoAccept { get; set; }
    public int AutoAcceptDelaySeconds { get; set; }
    public bool AutoPick { get; set; }
    public int AutoPickDelaySeconds { get; set; } = 1;
    public string AutoPickStrategy { get; set; } = "show-and-lock-in";
    public bool AutoBan { get; set; }
    public List<int> PickChampionIds { get; set; } = [];
    public List<int> BanChampionIds { get; set; } = [];
    public bool AramGrab { get; set; }
    public bool AramAutoTrade { get; set; }
    public bool AramShowTeamSide { get; set; } = true;
    public bool FlashOnD { get; set; } = true;
    public List<int> AramChampionIds { get; set; } = [];
    public int AramSwapDelaySeconds { get; set; } = AppConfigDefaults.DefaultAramSwapDelaySeconds;
    public int ShortcutSendIntervalMs { get; set; } = AppConfigDefaults.DefaultShortcutSendIntervalMs;
    public int ShortcutRecentGameCount { get; set; } = AppConfigDefaults.DefaultShortcutRecentGameCount;
    public List<ShortcutDefinition> Shortcuts { get; set; } = AppConfigDefaults.CreateDefaultShortcuts();

    public bool WantsBackgroundTick =>
        Enabled && !AdvisoryMode && (AutoAccept || AutoPick || AutoBan || AramGrab);
}

public sealed class RecordingConfig
{
    public bool Enabled { get; set; }
    public int IntervalSeconds { get; set; } = AppConfigDefaults.DefaultRecordingIntervalSeconds;
    /// <summary>Retention days. 0 = keep forever! Never let a missing field default to 0.</summary>
    public int? RetentionDays { get; set; } = AppConfigDefaults.DefaultRecordingRetentionDays;

    [JsonIgnore]
    public int EffectiveRetentionDays => AppConfigDefaults.NormalizeRetentionDays(RetentionDays);
}

public sealed class ProvidersConfig
{
    public string StatsProvider { get; set; } = "auto";
    public int RequestTimeoutSeconds { get; set; } = 6;
    public int CacheTtlMinutes { get; set; } = 120;
    public bool HideUnfinishedMatches { get; set; }
    public bool RankedOnly { get; set; }
    public bool ClearLobbyAfterGame { get; set; } = true;
    public bool LobbyRoster { get; set; } = true;
    public RecordingConfig Recording { get; set; } = new();
}

public sealed class AiConfig
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "deepseek";
    public string Protocol { get; set; } = "openai";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string Model { get; set; } = "deepseek-v4-flash";
    public string ApiKey { get; set; } = "";
    public bool AutomaticPregameAnalysis { get; set; }
}

public sealed class PrivacyConfig
{
    public bool StreamerMode { get; set; }
    public bool AutoDetectStreamingApps { get; set; }
    public bool MaskSelfName { get; set; }
}

public sealed class AiCoachConfig
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "deepseek-flash";
    public string DefaultStyle { get; set; } = "report";
    public string Language { get; set; } = "zh-CN";
}

public sealed class AppConfig
{
    public int Version { get; set; } = DomainConstants.CurrentConfigVersion;
    public AppearanceConfig Appearance { get; set; } = new();
    public PlayerTagSettings PlayerTags { get; set; } = new();
    public ConnectionConfig Connection { get; set; } = new();
    public AutomationConfig Automation { get; set; } = new();
    public ProvidersConfig Providers { get; set; } = new();
    public AiConfig Ai { get; set; } = new();
    public PrivacyConfig Privacy { get; set; } = new();
    public AiCoachConfig AiCoach { get; set; } = new();
    public IReadOnlyList<string> StatusMessagePresets { get; set; } = AppConfigDefaults.CreateDefaultStatusMessagePresets();
    public IReadOnlyList<string> LootDisenchantWhitelist { get; set; } = [];
    public IReadOnlyList<MatchFilterPreset> MatchFilterPresets { get; set; } = [];

    public static AppConfig CreateDefault() => new();
}

public sealed record RetentionOption(string Label, int Days);

/// <summary>Single source of truth for all config defaults, limits, and migrations.</summary>
public static class AppConfigDefaults
{
    public const int DefaultRecordingIntervalSeconds = 5;
    public const int MinRecordingIntervalSeconds = 5;
    public const int MaxRecordingIntervalSeconds = 120;
    public const int DefaultRecordingRetentionDays = 30;
    public const int MaxRecordingRetentionDays = 3650;
    public const int MaxFramesPerGame = 720;
    public const int KeptRecordedGames = 3;

    public const int DefaultAramSwapDelaySeconds = 3;
    public const int DefaultShortcutSendIntervalMs = 65;
    public const int MinShortcutSendIntervalMs = 65;
    public const int MaxShortcutSendIntervalMs = 3500;
    public const int DefaultShortcutRecentGameCount = 5;
    public const string DefaultOpenGameShortcutKey = "Ctrl+F1";

    public const string DefaultAssessmentTemplate =
        "{team}{position} {current_champion}：{rank} 主玩{main_position} {recent_wins}胜{recent_losses}负，{recent_games}";

    public const string PreviousAssessmentTemplate =
        "{team}{position} {current_champion}：{rank} {recent_wins}胜{recent_losses}负，{recent_games}";

    public static readonly IReadOnlyList<RetentionOption> RecordingRetentionOptions =
    [
        new("3 天", 3),
        new("7 天", 7),
        new("一个月", 30),
        new("永久保留", 0)
    ];

    public static readonly IReadOnlySet<string> ValidPickStrategies = new HashSet<string>(StringComparer.Ordinal)
    {
        "just-show",
        "show-and-lock-in",
        "lock-in-immediately"
    };

    public static ShortcutDefinition CreateEncounterShortcut() => new()
    {
        Id = "encounter",
        Label = "发送遇到记录",
        Key = "Ctrl+F5",
        Target = "encounter",
        Template = "{encounter}",
        Enabled = true
    };

    public static ShortcutDefinition CreateJunglePreferenceShortcut() => new()
    {
        Id = "jungle-preference",
        Label = "发送打野偏好",
        Key = "Ctrl+F7",
        Target = "jungle",
        Template = "{name}：{jungle_preference}",
        Enabled = true
    };

    public static List<ShortcutDefinition> CreateDefaultShortcuts() =>
    [
        CreateEncounterShortcut(),
        new() { Id = "premade", Label = "发送已知组队", Key = "Ctrl+F9", Target = "premade", Template = "{position} {name}：组队 {premade}", Enabled = true },
        CreateJunglePreferenceShortcut(),
        new() { Id = "enemy", Label = "发送敌方评估", Key = "Ctrl+F11", Target = "enemy", Template = DefaultAssessmentTemplate, Enabled = true },
        new() { Id = "ally", Label = "发送我方评估", Key = "Ctrl+F12", Target = "ally", Template = DefaultAssessmentTemplate, Enabled = true },
        new() { Id = "open-game", Label = "打开对局速看", Key = DefaultOpenGameShortcutKey, Target = "lobby", Template = "对局速看：{team} {name}", Enabled = true }
    ];

    /// <summary>
    /// Normalizes retentionDays safely: null (missing in legacy configs) or negative => 30 (default).
    /// Zero is explicitly preserved as "keep forever".
    /// </summary>
    public static int NormalizeRetentionDays(int? raw)
    {
        if (raw is null || raw.Value < 0) return DefaultRecordingRetentionDays;
        if (raw.Value == 0) return 0;
        return Math.Min(MaxRecordingRetentionDays, raw.Value);
    }

    public static int ClampRecordingInterval(int raw) =>
        Math.Clamp(raw <= 0 ? DefaultRecordingIntervalSeconds : raw, MinRecordingIntervalSeconds, MaxRecordingIntervalSeconds);

    public static int ClampShortcutInterval(int raw) =>
        Math.Clamp(raw <= 0 ? DefaultShortcutSendIntervalMs : raw, MinShortcutSendIntervalMs, MaxShortcutSendIntervalMs);

    public static int ClampShortcutRecentGames(int raw) =>
        Math.Clamp(raw <= 0 ? DefaultShortcutRecentGameCount : raw, 1, 10);

    public static IReadOnlyList<string> CreateDefaultStatusMessagePresets() =>
    [
        "冲分中，欢迎组队",
        "大乱斗娱乐局，不压力",
        "暂离一会儿，马上回来"
    ];

    public static bool MigrateInPlace(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        bool changed = false;

        config.Appearance ??= new();
        config.PlayerTags ??= new();
        config.Connection ??= new();
        config.Automation ??= new();
        config.Providers ??= new();
        config.Providers.Recording ??= new();
        config.Ai ??= new();
        if (config.Privacy is null) { config.Privacy = new(); changed = true; }
        if (config.AiCoach is null) { config.AiCoach = new(); changed = true; }
        if ((string.IsNullOrWhiteSpace(config.AiCoach.Provider) ||
             string.Equals(config.AiCoach.Provider.Trim(), "deepseek", StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(config.AiCoach.Model?.Trim(), "deepseek-chat", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(config.AiCoach.Model?.Trim(), "deepseek-reasoner", StringComparison.OrdinalIgnoreCase)))
        {
            config.AiCoach.Model = "deepseek-flash";
            changed = true;
        }
        if (config.AiCoach.DefaultStyle is "pro" or "blame")
        {
            config.AiCoach.DefaultStyle = "report";
            changed = true;
        }
        else if (config.AiCoach.DefaultStyle is "comedy" or "lpl")
        {
            config.AiCoach.DefaultStyle = "desk";
            changed = true;
        }
        if (config.StatusMessagePresets is null) { config.StatusMessagePresets = CreateDefaultStatusMessagePresets(); changed = true; }
        if (config.LootDisenchantWhitelist is null) { config.LootDisenchantWhitelist = []; changed = true; }
        if (config.MatchFilterPresets is null) { config.MatchFilterPresets = []; changed = true; }

        int originalVersion = config.Version;

        // Clamp numeric bounds
        int reqTimeout = Math.Clamp(config.Providers.RequestTimeoutSeconds <= 0 ? 6 : config.Providers.RequestTimeoutSeconds, 1, 30);
        if (reqTimeout != config.Providers.RequestTimeoutSeconds) { config.Providers.RequestTimeoutSeconds = reqTimeout; changed = true; }

        int cacheTtl = Math.Clamp(config.Providers.CacheTtlMinutes <= 0 ? 120 : config.Providers.CacheTtlMinutes, 1, 7 * 24 * 60);
        if (cacheTtl != config.Providers.CacheTtlMinutes) { config.Providers.CacheTtlMinutes = cacheTtl; changed = true; }

        int accDelay = Math.Clamp(config.Automation.AutoAcceptDelaySeconds, 0, 5);
        if (accDelay != config.Automation.AutoAcceptDelaySeconds) { config.Automation.AutoAcceptDelaySeconds = accDelay; changed = true; }

        int pickDelay = Math.Clamp(config.Automation.AutoPickDelaySeconds, 0, 10);
        if (pickDelay != config.Automation.AutoPickDelaySeconds) { config.Automation.AutoPickDelaySeconds = pickDelay; changed = true; }

        int aramDelay = Math.Clamp(config.Automation.AramSwapDelaySeconds, 0, 30);
        if (aramDelay != config.Automation.AramSwapDelaySeconds) { config.Automation.AramSwapDelaySeconds = aramDelay; changed = true; }

        if (!ValidPickStrategies.Contains(config.Automation.AutoPickStrategy))
        {
            config.Automation.AutoPickStrategy = "show-and-lock-in";
            changed = true;
        }

        int sendInterval = ClampShortcutInterval(config.Automation.ShortcutSendIntervalMs);
        if (sendInterval != config.Automation.ShortcutSendIntervalMs) { config.Automation.ShortcutSendIntervalMs = sendInterval; changed = true; }

        int recentCount = ClampShortcutRecentGames(config.Automation.ShortcutRecentGameCount);
        if (recentCount != config.Automation.ShortcutRecentGameCount) { config.Automation.ShortcutRecentGameCount = recentCount; changed = true; }

        // Recording migration: preserve explicit 0, backfill missing (null) to 30
        if (config.Providers.Recording.RetentionDays is null)
        {
            config.Providers.Recording.RetentionDays = DefaultRecordingRetentionDays;
            changed = true;
        }
        else
        {
            int normRet = NormalizeRetentionDays(config.Providers.Recording.RetentionDays);
            if (normRet != config.Providers.Recording.RetentionDays)
            {
                config.Providers.Recording.RetentionDays = normRet;
                changed = true;
            }
        }

        int normInt = ClampRecordingInterval(config.Providers.Recording.IntervalSeconds);
        if (normInt != config.Providers.Recording.IntervalSeconds)
        {
            config.Providers.Recording.IntervalSeconds = normInt;
            changed = true;
        }

        if (originalVersion < 21 && config.Automation.ShortcutSendIntervalMs == 250)
        {
            config.Automation.ShortcutSendIntervalMs = DefaultShortcutSendIntervalMs;
            changed = true;
        }

        if (originalVersion < 22 && config.Automation.AramSwapDelaySeconds == 0)
        {
            config.Automation.AramSwapDelaySeconds = DefaultAramSwapDelaySeconds;
            changed = true;
        }

        if (originalVersion < 23 && !config.Providers.LobbyRoster)
        {
            config.Providers.LobbyRoster = true;
            changed = true;
        }

        // Shortcut normalization
        config.Automation.Shortcuts ??= CreateDefaultShortcuts();
        var shortcuts = config.Automation.Shortcuts;

        if (!shortcuts.Any(s => s.Id == "encounter"))
        {
            int premadeIdx = shortcuts.FindIndex(s => s.Id == "premade");
            if (premadeIdx >= 0) shortcuts.Insert(premadeIdx, CreateEncounterShortcut());
            else shortcuts.Insert(0, CreateEncounterShortcut());
            changed = true;
        }

        var jungleShortcut = shortcuts.FirstOrDefault(s => s.Id == "jungle-preference");
        if (jungleShortcut is null)
        {
            int premadeIdx = shortcuts.FindIndex(s => s.Id == "premade");
            if (premadeIdx >= 0) shortcuts.Insert(premadeIdx + 1, CreateJunglePreferenceShortcut());
            else shortcuts.Add(CreateJunglePreferenceShortcut());
            changed = true;
        }
        else if (jungleShortcut.Target != "jungle")
        {
            jungleShortcut.Target = "jungle";
            changed = true;
        }

        foreach (ShortcutDefinition sc in shortcuts)
        {
            if (sc.Id == "open-game" && sc.Key == "CommandOrControl+Shift+G")
            {
                sc.Key = DefaultOpenGameShortcutKey;
                changed = true;
            }
            if (sc.Id == "encounter" && sc.Key == "Ctrl+F8")
            {
                sc.Key = "Ctrl+F5";
                changed = true;
            }
            if (sc.Id == "jungle-preference" && sc.Key == "Ctrl+F10")
            {
                sc.Key = "Ctrl+F7";
                changed = true;
            }
            if (sc.Id is "ally" or "enemy")
            {
                if (sc.Template.Contains("{premade}", StringComparison.Ordinal) ||
                    originalVersion < 16 ||
                    (originalVersion < 20 && sc.Template.Trim() == PreviousAssessmentTemplate))
                {
                    sc.Template = DefaultAssessmentTemplate;
                    changed = true;
                }
            }
        }

        if (config.Version != DomainConstants.CurrentConfigVersion)
        {
            config.Version = DomainConstants.CurrentConfigVersion;
            changed = true;
        }

        return changed;
    }
}
