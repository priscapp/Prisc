using System;
using Avalonia.Controls;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>How a preset's fields are laid out where they are built. The fields never include
    /// the name: the options dialog names a preset in its own "save as a new preset" box, and the
    /// settings list (<see cref="CustomPresetsList{T}"/>) owns the Name box, which renames on commit
    /// and keeps names unique for every editor alike. Nor a description: only a built-in has one
    /// (what it is for), and a custom preset is described by its values.</summary>
    /// <param name="LabelWidth">The label column's width, so the fields line up with the rows
    /// around them (the dialog's "Save to" and "Preset").</param>
    /// <param name="RowGap">The space above every row but the first.</param>
    public sealed record PresetFieldOptions(double LabelWidth = 110, double RowGap = 8);

    /// <summary>
    /// One editor's preset fields (the image editor's format and quality, the video editor's CRF
    /// and caps), built for whichever place edits a preset: the options dialog and the settings
    /// list. The fields never hold the preset: they read it through <c>current</c> and change it
    /// through <c>edit</c>, which replaces it with the copy the function returns, so the place that
    /// owns the preset decides where the change goes (the dialog's values, a settings list write).
    /// </summary>
    public interface IPresetFieldEditor<T> where T : class
    {
        /// <summary>The fields for the preset <paramref name="current"/> returns, as one control.</summary>
        Control Build(Func<T> current, Action<Func<T, T>> edit, PresetFieldOptions options);
    }
}
