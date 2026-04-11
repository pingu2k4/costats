namespace costats.Application.Settings;

public sealed class AppSettings
{
    public int RefreshMinutes { get; set; } = 5;
    public string Hotkey { get; set; } = "Ctrl+Alt+U";
    public bool StartAtLogin { get; set; } = false;
    public bool DualCodexEnabled { get; set; } = false;
    public CodexAccountSettings CodexAccountOne { get; set; } = new("Pingu", string.Empty);
    public CodexAccountSettings CodexAccountTwo { get; set; } = new("Panda", string.Empty);

    /// <summary>
    /// Whether multicc integration is enabled. Default true when multicc is detected.
    /// </summary>
    public bool MulticcEnabled { get; set; } = true;

    /// <summary>
    /// When set, only show this single profile instead of all profiles stacked.
    /// Null means "show all profiles" (stacked mode).
    /// </summary>
    public string? MulticcSelectedProfile { get; set; }

    /// <summary>
    /// Override path for multicc config directory. Null means auto-detect (~/.multicc or $MULTICC_DIR).
    /// </summary>
    public string? MulticcConfigPath { get; set; }

    /// <summary>
    /// Whether the GitHub Copilot personal usage provider is enabled.
    /// </summary>
    public bool CopilotEnabled { get; set; } = false;
}

public sealed class CodexAccountSettings
{
    public CodexAccountSettings()
    {
    }

    public CodexAccountSettings(string name, string authFilePath)
    {
        Name = name;
        AuthFilePath = authFilePath;
    }

    public string Name { get; set; } = string.Empty;

    public string AuthFilePath { get; set; } = string.Empty;
}
