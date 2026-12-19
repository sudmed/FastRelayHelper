namespace FastRelayHelper.Core.Models;

public enum BotMessageKind
{
    MainMenu,
    Profile,
    RenewalPrompt,
    RenewalConfirmation,
    ServerStatus,
    ServiceAnnouncement,
    Unknown
}

public enum TrayHealthState
{
    Active,
    Warning,
    Error,
    Paused
}

public enum UrlChangeKind
{
    None,
    InitialSync,
    Changed
}

public enum ProxyType
{
    None,
    Socks5,
    HttpConnect
}
