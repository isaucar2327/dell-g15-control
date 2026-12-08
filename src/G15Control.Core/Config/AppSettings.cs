using G15Control.Core.Models;

namespace G15Control.Core.Config;

public sealed record ServicePersistedSettings
{
    public ProfileId ActiveProfile { get; init; } = ProfileId.Balanced;
    public ProfileId LastNonGModeProfile { get; init; } = ProfileId.Balanced;
    public CustomProfileSettings CustomSettings { get; init; } = new();
}

public sealed record UiUserPreferences
{
    public bool StartWithWindows { get; init; } = false;
    public bool StartMinimized { get; init; } = true;
    public bool EnablePhysicalGKey { get; init; } = true;
    public bool EnableGModeHotkey { get; init; } = false;
}
