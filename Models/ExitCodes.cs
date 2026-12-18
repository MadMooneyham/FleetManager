namespace FleetConsole.Models;

/// <summary>
/// Plain-English meaning for the exit codes an operator actually meets when pushing installers.
/// A bare "1603" is useless at 2am; this is why the step grid shows the meaning next to it.
/// The list is deliberately short — Windows Installer plus the generic codes — and anything
/// else just shows its number, since a wrong guess is worse than no guess.
/// </summary>
public static class ExitCodes
{
    /// <summary>What counts as success when a step does not say otherwise.</summary>
    public static readonly int[] DefaultSuccess = { 0, 3010 };

    private static readonly Dictionary<int, string> Known = new()
    {
        [0] = "success",
        [1] = "generic failure",
        [2] = "file not found / bad usage",
        [5] = "access denied",
        [87] = "invalid parameter",
        [1602] = "cancelled by the user",
        [1603] = "fatal error during installation",
        [1605] = "product is not installed",
        [1618] = "another installation is already in progress",
        [1619] = "installer package could not be opened",
        [1620] = "installer package is invalid",
        [1625] = "blocked by system policy",
        [1638] = "another version is already installed",
        [1641] = "success — the installer started a restart",
        [3010] = "success — restart required",
    };

    public static string Describe(int code) => Known.TryGetValue(code, out var d) ? d : "";

    public static bool IsSuccess(int code, IEnumerable<int>? accepted) =>
        (accepted ?? DefaultSuccess).Contains(code);

    public static bool NeedsRestart(int code) => code is 3010 or 1641;
}
