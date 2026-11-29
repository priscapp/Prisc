using System.Collections.Generic;

namespace Prisc.Config.Presets
{
    /// <summary>
    /// The per-editor rules the shared preset code needs (<see cref="CustomPresets"/>, the preset
    /// menu, the options dialogs' "save as a new preset", the settings list), so the image
    /// editor's save presets and the video editor's render presets are listed, named, saved,
    /// matched and deleted by the same code. <typeparamref name="T"/> is the editor's own preset
    /// type; the kind is a thin view over the settings object the custom list lives in.
    /// </summary>
    /// <remarks>
    /// A preset is identified by a string key (<see cref="IdOf"/>): built-ins have fixed keys, so a
    /// "last used" or a session's preset can name one as easily as a custom preset. Whether a
    /// preset is built in is never stored on it — it is whether its key is one of
    /// <see cref="BuiltIns"/>' (<see cref="CustomPresets.IsBuiltIn{T}"/>).
    /// </remarks>
    public interface IPresetKind<T> where T : class
    {
        /// <summary>The presets fixed in code, listed first, never edited or deleted.</summary>
        IReadOnlyList<T> BuiltIns { get; }

        /// <summary>The user's own presets, in their order, nulls left out. A preset with an empty
        /// name is kept (menus and lists show it as "Untitled"), so a row being renamed in the
        /// settings list never vanishes mid-edit.</summary>
        IReadOnlyList<T> Custom { get; }

        /// <summary>Replaces the custom list wholesale, which raises the settings change.</summary>
        void SetCustom(List<T> presets);

        /// <summary>The preset's key: unique among built-ins and custom presets.</summary>
        string IdOf(T preset);

        /// <summary>The preset's name as stored, "" allowed.</summary>
        string NameOf(T preset);

        /// <summary>A fresh key for a new custom preset.</summary>
        string NewId();

        /// <summary>A copy of <paramref name="preset"/> under another key and name. Never mutates
        /// the original.</summary>
        T WithIdentity(T preset, string id, string name);

        /// <summary>What the settings list's "Add preset" starts from (its key is replaced).</summary>
        T CreateNew();

        /// <summary>One line on what the preset does, used by the menus' custom rows and the
        /// settings list alike.</summary>
        string Summarize(T preset);

        /// <summary>Whether two presets produce the same output: every field but the key, the
        /// name and the description (and any bookkeeping such as a creation time) equal.</summary>
        bool ValuesEqual(T a, T b);

        /// <summary>The key of the preset the editor last ran with, or
        /// <see cref="CustomPresets.MoreKey"/> when the last run came from the options dialog
        /// with values matching no preset. Backed by the editor's own settings.</summary>
        string LastUsedKey { get; set; }

        /// <summary>Clears whatever refers to the custom preset <paramref name="id"/>, which was
        /// just removed (a default that named it, the last-used key). Called once per removal by
        /// <see cref="CustomPresets.Delete{T}"/>, the only removal path.</summary>
        void OnRemoved(string id);
    }
}
