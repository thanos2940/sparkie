namespace Sparkie.Core.Color;

/// <summary>How the lights follow the screen. Member names are saved in the settings file, so never rename them.</summary>
public enum SyncMode
{
    /// <summary>Each segment follows the screen area mapped to it.</summary>
    Part,

    /// <summary>Every segment of every enabled light shows the average colour of the whole screen (black bars trimmed).</summary>
    All,
}
