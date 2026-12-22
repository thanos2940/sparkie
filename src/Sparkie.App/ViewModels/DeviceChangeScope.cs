namespace Sparkie.App.ViewModels;

/// <summary>Classifies which downstream UI and layout subsystems need to react to a <see cref="DeviceViewModel"/> change.</summary>
[Flags]
public enum DeviceChangeScope
{
    None = 0,
    ConfigOnly = 1 << 0,
    LightingState = 1 << 1,
    GeometryLayout = 1 << 2,
    IdentityRoom = 1 << 3,
    All = ConfigOnly | LightingState | GeometryLayout | IdentityRoom,
}
