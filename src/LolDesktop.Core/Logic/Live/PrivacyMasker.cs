namespace LolDesktop.Core.Logic.Live;

/// <summary>
/// Deterministic streamer / privacy mode name masker that never leaks original Riot IDs.
/// </summary>
public static class PrivacyMasker
{
    public static readonly IReadOnlyList<string> KnownStreamingProcessNames =
    [
        "obs64",
        "obs32",
        "obs",
        "Streamlabs OBS",
        "Streamlabs Desktop",
        "TwitchStudio",
        "bilibiliLive",
        "Livehime",
        "DouyuLive",
        "HuyaClient"
    ];

    public static string MaskName(
        string? riotId,
        string? fallbackRole,
        int index,
        bool enabled,
        bool isSelf = false,
        bool maskSelf = false)
    {
        if (!enabled)
            return riotId ?? "";

        if (isSelf && !maskSelf)
            return riotId ?? "";

        if (isSelf && maskSelf)
            return "我（已隐藏）";

        string norm = FormatUtils.NormalizePosition(fallbackRole);
        string lane = norm switch
        {
            "TOP" => "上路",
            "JUNGLE" => "打野",
            "MIDDLE" => "中路",
            "BOTTOM" => "下路",
            "UTILITY" => "辅助",
            _ => ""
        };

        int displayIndex = Math.Max(1, index + 1);
        return lane.Length > 0
            ? $"匿名{lane} {displayIndex}"
            : $"匿名召唤师 {displayIndex}";
    }
}
