namespace Prisc.Config
{
    /// <summary>
    /// The value of a settings property that holds nothing itself and exists only to give the
    /// generated settings page a row to place a hand-built control at (the video editor's render
    /// presets, which live in another settings section, on the editor page). One shared instance,
    /// so two fresh settings objects compare equal on it; the property is read-only and
    /// <c>[JsonIgnore]</c>, so it is never reset or written.
    /// </summary>
    public sealed class SettingsPlaceholder
    {
        public static SettingsPlaceholder Instance { get; } = new SettingsPlaceholder();

        private SettingsPlaceholder()
        { }
    }
}
