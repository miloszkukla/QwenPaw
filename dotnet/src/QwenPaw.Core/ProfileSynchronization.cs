namespace QwenPaw.Core;

public static class ProfileSynchronization
{
    // The desktop, a detached service and a terminal can share one profile
    // while belonging to three different OS login or process sessions.
    public static NamedWaitHandleOptions Scope => new() { CurrentUserOnly = true, CurrentSessionOnly = false };
}
