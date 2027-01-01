using LolDesktop.Core.Domain;

namespace LolDesktop.Core.Logic;

public static class LandingLogic
{
    public static string? ResolveRedirect(bool initialized, string currentPage, DataMode mode, ConnectionStatus status)
    {
        if (!initialized || status == ConnectionStatus.Connecting) return null;
        if (currentPage != "dashboard" || mode != DataMode.Live) return null;
        return status == ConnectionStatus.Connected ? null : "client";
    }
}
