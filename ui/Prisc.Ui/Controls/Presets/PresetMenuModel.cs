using System;
using System.Collections.Generic;
using System.Linq;
using Prisc.Config.Presets;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>One preset row of a <see cref="PresetMenu"/>: its key, what it is shown as, the
    /// line under it, and whether it is built in (built-ins have no delete button).</summary>
    public sealed record PresetMenuItem(string Id, string Title, string Caption, bool IsBuiltIn);

    /// <summary>
    /// What a <see cref="PresetMenu"/> lists and what its rows do. Non-generic, so the one menu
    /// control serves every editor; <see cref="PresetMenuSource{T}"/> is the implementation both
    /// editors use, and differs between them only in its delegates.
    /// </summary>
    public interface IPresetMenuSource
    {
        /// <summary>The preset rows, built-ins first. Asked on every open and after every delete.</summary>
        IReadOnlyList<PresetMenuItem> GetItems();

        /// <summary>The row to check-mark (and focus on open), or null for none.</summary>
        string CheckedId { get; }

        /// <summary>Whether the check goes on "More options…" (the last run came from the options
        /// dialog with values matching no preset).</summary>
        bool CheckMore { get; }

        /// <summary>Whether the menu ends with a "More options…" row.</summary>
        bool ShowMore => true;

        /// <summary>A preset row was activated. The menu has already closed.</summary>
        void Pick(string id);

        /// <summary>"More options…" was activated. The menu has already closed.</summary>
        void More();

        /// <summary>A custom row's X was clicked. The menu stays open and rebuilds its rows.</summary>
        void Delete(string id);
    }

    /// <summary>
    /// The menu source over a preset kind (<see cref="IPresetKind{T}"/>): every preset
    /// (<see cref="CustomPresets.All{T}"/>), the check on the last-used one, and the delete that goes
    /// through <see cref="CustomPresets.Delete{T}"/>, the one removal path. The editor supplies only
    /// the captions, what "the checked preset" means for it, and what picking a row does.
    /// Avalonia-free, so it is tested without a UI.
    /// </summary>
    public sealed class PresetMenuSource<T> : IPresetMenuSource where T : class
    {
        private readonly IPresetKind<T> _kind;
        private readonly Func<T, string> _caption;
        private readonly Func<string> _checkedKey;
        private readonly Action<T> _pick;
        private readonly Action _more;
        private readonly Action _changed;
        private readonly bool _recordPick;

        /// <param name="kind">The presets.</param>
        /// <param name="caption">The line under a row's title; null for none.</param>
        /// <param name="checkedKey">The key to check: a preset's, <see cref="CustomPresets.MoreKey"/>,
        /// or null. Null here means <see cref="IPresetKind{T}.LastUsedKey"/>.</param>
        /// <param name="pick">Runs the preset (render it, save with it).</param>
        /// <param name="more">Opens the options dialog.</param>
        /// <param name="changed">Persists the settings after a pick was recorded or a preset deleted.</param>
        /// <param name="recordPick">Whether a pick becomes the last-used preset straight away (the
        /// video editor's render starts on the pick). The image editor passes false: a pick opens a
        /// save dialog that may be cancelled, and the save records the preset once it has landed.</param>
        public PresetMenuSource(IPresetKind<T> kind, Func<T, string> caption, Func<string> checkedKey,
            Action<T> pick, Action more, Action changed, bool recordPick = true)
        {
            _kind = kind ?? throw new ArgumentNullException(nameof(kind));
            _caption = caption;
            _checkedKey = checkedKey ?? (() => kind.LastUsedKey);
            _pick = pick;
            _more = more;
            _changed = changed;
            _recordPick = recordPick;
        }

        /// <summary>Whether the menu ends with "More options…" (false where there is no dialog to
        /// open, such as a place that renders without a built project).</summary>
        public bool ShowMore { get; init; } = true;

        public IReadOnlyList<PresetMenuItem> GetItems() =>
            CustomPresets.All(_kind)
                .Select(p =>
                {
                    var id = _kind.IdOf(p);
                    return new PresetMenuItem(id, CustomPresets.DisplayName(_kind.NameOf(p)), _caption?.Invoke(p) ?? "",
                        CustomPresets.IsBuiltIn(_kind, id));
                })
                .ToList();

        public string CheckedId
        {
            get
            {
                var key = _checkedKey();
                if (key == null || key == CustomPresets.MoreKey)
                    return null;

                // a key no preset has any more (deleted in another window) checks nothing
                var preset = CustomPresets.Find(_kind, key);
                return preset == null ? null : _kind.IdOf(preset);
            }
        }

        public bool CheckMore => ShowMore && _checkedKey() == CustomPresets.MoreKey;

        public void Pick(string id)
        {
            var preset = CustomPresets.Find(_kind, id);
            if (preset == null)
                return;

            if (_recordPick)
            {
                _kind.LastUsedKey = _kind.IdOf(preset);
                _changed?.Invoke();
            }

            _pick?.Invoke(preset);
        }

        public void More() => _more?.Invoke();

        public void Delete(string id)
        {
            CustomPresets.Delete(_kind, id);
            _changed?.Invoke();
        }
    }

    /// <summary>The menu's keyboard focus arithmetic, apart from the control so it is tested.</summary>
    public static class PresetMenuNavigation
    {
        /// <summary>The row <paramref name="delta"/> steps from <paramref name="current"/>, wrapping
        /// (a short menu is quicker to reach the end of by going up). From no row (-1), Down lands
        /// on the first and Up on the last. -1 for an empty menu.</summary>
        public static int Move(int current, int delta, int count)
        {
            if (count <= 0)
                return -1;

            if (current < 0 || current >= count)
                return delta >= 0 ? 0 : count - 1;

            return ((current + delta) % count + count) % count;
        }

        /// <summary>The row the menu opens focused on: the checked one ("More options…", whose key
        /// is <see cref="CustomPresets.MoreKey"/>, when <paramref name="checkMore"/>), else the first.
        /// -1 for an empty menu.</summary>
        public static int InitialFocus(IReadOnlyList<string> rowIds, string checkedId, bool checkMore)
        {
            if (rowIds == null || rowIds.Count == 0)
                return -1;

            var target = checkMore ? CustomPresets.MoreKey : checkedId;
            if (target != null)
            {
                for (int i = 0; i < rowIds.Count; i++)
                {
                    if (String.Equals(rowIds[i], target, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            return 0;
        }

        /// <summary>Where the keyboard goes after the custom row at
        /// <paramref name="customIndexDeleted"/> was deleted: the custom row that took its place (or
        /// the one before it, when it was the last), or the first row when no custom rows are left.
        /// Row indices count the built-ins first.</summary>
        public static int FocusAfterDelete(int builtInCount, int customIndexDeleted, int customCountAfter)
        {
            if (customCountAfter <= 0)
                return 0;

            return builtInCount + Math.Clamp(customIndexDeleted, 0, customCountAfter - 1);
        }
    }
}
