using System;
using System.Collections.Generic;
using System.Linq;

namespace Prisc.Config.Presets
{
    /// <summary>
    /// The rules every preset list follows, whichever editor it belongs to (see
    /// <see cref="IPresetKind{T}"/>): built-ins first and fixed, the user's own after them, names
    /// unique (ignoring case), one way to save a new preset and one way to remove one.
    /// Platform-free. The list operations never mutate: they return a new custom list, which the
    /// caller hands to <see cref="IPresetKind{T}.SetCustom"/> — except <see cref="Delete{T}"/>,
    /// which also has references to clean up and so writes it itself.
    /// </summary>
    public static class CustomPresets
    {
        /// <summary>The "last used" key that means "More options…": the last run came from the
        /// options dialog with values that match no preset.</summary>
        public const string MoreKey = "more";

        /// <summary>What a preset with no name is shown as.</summary>
        public const string UntitledName = "Untitled";

        private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

        /// <summary>Every preset, as the menu lists them: the built-ins, then the custom presets
        /// (one whose key collides with a built-in's, or an earlier custom preset's, is skipped).</summary>
        public static IReadOnlyList<T> All<T>(IPresetKind<T> kind) where T : class
        {
            var all = new List<T>();
            var seen = new HashSet<string>(KeyComparer);
            foreach (var preset in kind.BuiltIns.Concat(kind.Custom))
            {
                if (preset != null && seen.Add(kind.IdOf(preset) ?? ""))
                    all.Add(preset);
            }

            return all;
        }

        /// <summary>The preset <paramref name="id"/> names, built-ins first, or null when none
        /// does (it was deleted, or the key is <see cref="MoreKey"/>).</summary>
        public static T Find<T>(IPresetKind<T> kind, string id) where T : class
        {
            if (String.IsNullOrEmpty(id))
                return null;

            return kind.BuiltIns.FirstOrDefault(p => p != null && KeyComparer.Equals(kind.IdOf(p), id))
                   ?? kind.Custom.FirstOrDefault(p => p != null && KeyComparer.Equals(kind.IdOf(p), id));
        }

        /// <summary>Whether <paramref name="id"/> is a built-in preset's key.</summary>
        public static bool IsBuiltIn<T>(IPresetKind<T> kind, string id) where T : class =>
            !String.IsNullOrEmpty(id) && kind.BuiltIns.Any(p => p != null && KeyComparer.Equals(kind.IdOf(p), id));

        /// <summary>The first preset (built-ins first) whose values equal <paramref name="values"/>
        /// (<see cref="IPresetKind{T}.ValuesEqual"/>), or null: what an options-dialog run amounts
        /// to, so the menu can check the preset the user effectively picked.</summary>
        public static T MatchValues<T>(IPresetKind<T> kind, T values) where T : class
        {
            if (values == null)
                return null;

            return All(kind).FirstOrDefault(p => kind.ValuesEqual(p, values));
        }

        /// <summary>Who already has a name.</summary>
        public enum NameClash
        {
            None,
            BuiltIn,
            Custom,
        }

        /// <summary>
        /// Whether <paramref name="name"/> (trimmed, ignoring case) is already a preset's name:
        /// a built-in's, or a custom preset's other than <paramref name="exceptId"/> (the one being
        /// renamed). An empty name clashes with nothing; several presets may be "Untitled".
        /// </summary>
        public static NameClash CheckName<T>(IPresetKind<T> kind, string name, string exceptId, out T clashing) where T : class
        {
            clashing = null;
            var clean = CleanName(name);
            if (clean == null)
                return NameClash.None;

            bool Same(T p) => p != null && String.Equals(CleanName(kind.NameOf(p)), clean, StringComparison.OrdinalIgnoreCase);

            clashing = kind.BuiltIns.FirstOrDefault(Same);
            if (clashing != null)
                return NameClash.BuiltIn;

            clashing = kind.Custom.FirstOrDefault(p => Same(p) && !KeyComparer.Equals(kind.IdOf(p), exceptId ?? ""));
            return clashing != null ? NameClash.Custom : NameClash.None;
        }

        /// <summary>
        /// "Save these settings as a new preset": <paramref name="values"/> under
        /// <paramref name="name"/> (trimmed). The caller has already dealt with clashes (a
        /// built-in's name is refused, a custom one's confirmed): a custom preset with that name is
        /// replaced in place, keeping its key and position; otherwise the preset is appended under
        /// a new key. Returns the new custom list; <paramref name="saved"/> is the stored preset.
        /// </summary>
        public static List<T> Upsert<T>(IPresetKind<T> kind, T values, string name, out T saved) where T : class
        {
            ArgumentNullException.ThrowIfNull(values);

            var clean = CleanName(name) ?? "";
            var list = kind.Custom.Where(p => p != null).ToList();
            var index = clean.Length == 0
                ? -1
                : list.FindIndex(p => String.Equals(CleanName(kind.NameOf(p)), clean, StringComparison.OrdinalIgnoreCase));

            if (index >= 0)
            {
                saved = kind.WithIdentity(values, kind.IdOf(list[index]), clean);
                list[index] = saved;
            }
            else
            {
                saved = kind.WithIdentity(values, kind.NewId(), clean);
                list.Add(saved);
            }

            return list;
        }

        /// <summary>
        /// Removes the custom preset <paramref name="id"/> and clears what referred to it
        /// (<see cref="IPresetKind{T}.OnRemoved"/>). The only removal path: the menu's delete
        /// button and the settings list's Delete both come here. A built-in, or a key no custom
        /// preset has, changes nothing. Writes the list itself.
        /// </summary>
        public static void Delete<T>(IPresetKind<T> kind, string id) where T : class
        {
            if (String.IsNullOrEmpty(id) || IsBuiltIn(kind, id))
                return;

            var list = kind.Custom.Where(p => p != null).ToList();
            if (list.RemoveAll(p => KeyComparer.Equals(kind.IdOf(p), id)) == 0)
                return;

            kind.SetCustom(list);
            kind.OnRemoved(id);
        }

        /// <summary>
        /// Removes every custom preset, clearing what referred to each (the settings group's Reset).
        /// Writes the list itself, like <see cref="Delete{T}"/>, and calls
        /// <see cref="IPresetKind{T}.OnRemoved"/> once per preset removed.
        /// </summary>
        public static void Clear<T>(IPresetKind<T> kind) where T : class
        {
            var removed = kind.Custom.Where(p => p != null).Select(kind.IdOf).ToList();
            kind.SetCustom(new List<T>());
            foreach (var id in removed)
            {
                if (!String.IsNullOrEmpty(id))
                    kind.OnRemoved(id);
            }
        }

        /// <summary>
        /// The settings list's "Add preset": <see cref="IPresetKind{T}.CreateNew"/> under a new key
        /// and a name no preset has ("New preset", else "New preset 2", "New preset 3"…), appended.
        /// Returns the new custom list; <paramref name="added"/> is the new preset.
        /// </summary>
        public static List<T> AddNew<T>(IPresetKind<T> kind, out T added) where T : class
        {
            var list = kind.Custom.Where(p => p != null).ToList();
            var created = kind.CreateNew();
            var name = NumberedName(All(kind).Select(kind.NameOf), kind.NameOf(created));
            added = kind.WithIdentity(created, kind.NewId(), name);
            list.Add(added);
            return list;
        }

        /// <summary>
        /// Renames the custom preset <paramref name="id"/> to <paramref name="name"/> (trimmed; an
        /// empty name is allowed and shows as "Untitled"). A name another preset already has, a
        /// built-in's included, becomes the first free <see cref="CopyName"/> of it instead, so
        /// names stay unique. Returns the new custom list (unchanged for a key no custom preset
        /// has); <paramref name="applied"/> is the name the preset ends up with, or null.
        /// </summary>
        public static List<T> Rename<T>(IPresetKind<T> kind, string id, string name, out string applied) where T : class
        {
            var list = kind.Custom.Where(p => p != null).ToList();
            var index = list.FindIndex(p => KeyComparer.Equals(kind.IdOf(p), id ?? ""));
            if (index < 0)
            {
                applied = null;
                return list;
            }

            var clean = CleanName(name) ?? "";
            if (CheckName(kind, clean, id, out _) != NameClash.None)
            {
                var others = All(kind).Where(p => !KeyComparer.Equals(kind.IdOf(p), id)).Select(kind.NameOf);
                clean = CopyName(others, clean);
            }

            applied = clean;
            if (kind.NameOf(list[index]) != clean)
                list[index] = kind.WithIdentity(list[index], kind.IdOf(list[index]), clean);
            return list;
        }

        /// <summary>
        /// A copy of the preset <paramref name="id"/> under a new key and a "copy" name that no
        /// preset has: right after its source for a custom preset, at the end for a built-in (the
        /// way to start an editable preset from one). Returns the new custom list, or the current
        /// one unchanged (and a null <paramref name="copy"/>) when no preset has that key.
        /// </summary>
        public static List<T> Duplicate<T>(IPresetKind<T> kind, string id, out T copy) where T : class
        {
            var list = kind.Custom.Where(p => p != null).ToList();
            var source = Find(kind, id);
            if (source == null)
            {
                copy = null;
                return list;
            }

            var names = All(kind).Select(kind.NameOf);
            copy = kind.WithIdentity(source, kind.NewId(), CopyName(names, kind.NameOf(source)));

            var index = list.FindIndex(p => KeyComparer.Equals(kind.IdOf(p), id));
            if (index >= 0)
                list.Insert(index + 1, copy);
            else
                list.Add(copy);

            return list;
        }

        /// <summary>The custom list with the preset <paramref name="id"/> moved
        /// <paramref name="delta"/> places (negative is up), clamped to the ends. Unchanged for a
        /// key no custom preset has.</summary>
        public static List<T> Move<T>(IPresetKind<T> kind, string id, int delta) where T : class
        {
            var list = kind.Custom.Where(p => p != null).ToList();
            var index = list.FindIndex(p => KeyComparer.Equals(kind.IdOf(p), id));
            if (index < 0 || delta == 0)
                return list;

            var target = Math.Clamp(index + delta, 0, list.Count - 1);
            var preset = list[index];
            list.RemoveAt(index);
            list.Insert(target, preset);
            return list;
        }

        /// <summary>"X copy", or "X copy 2", "X copy 3"… — the first that none of
        /// <paramref name="existingNames"/> is (trimmed, ignoring case). An empty name copies as
        /// "Untitled copy".</summary>
        public static string CopyName(IEnumerable<string> existingNames, string name)
        {
            var taken = new HashSet<string>((existingNames ?? Enumerable.Empty<string>()).Select(n => CleanName(n) ?? ""),
                StringComparer.OrdinalIgnoreCase);

            var stem = (CleanName(name) ?? UntitledName) + " copy";
            if (!taken.Contains(stem))
                return stem;

            for (var n = 2; ; n++)
            {
                var candidate = stem + " " + n;
                if (!taken.Contains(candidate))
                    return candidate;
            }
        }

        /// <summary><paramref name="name"/> (trimmed; "Untitled" when empty) when none of
        /// <paramref name="existingNames"/> is, else "X 2", "X 3"… — the first free one.</summary>
        public static string NumberedName(IEnumerable<string> existingNames, string name)
        {
            var taken = new HashSet<string>((existingNames ?? Enumerable.Empty<string>()).Select(n => CleanName(n) ?? ""),
                StringComparer.OrdinalIgnoreCase);

            var stem = CleanName(name) ?? UntitledName;
            if (!taken.Contains(stem))
                return stem;

            for (var n = 2; ; n++)
            {
                var candidate = stem + " " + n;
                if (!taken.Contains(candidate))
                    return candidate;
            }
        }

        /// <summary>The name trimmed, or null when nothing is left: what the options dialog's
        /// "save as a new preset" name box accepts.</summary>
        public static string CleanName(string name)
        {
            var trimmed = name?.Trim();
            return String.IsNullOrEmpty(trimmed) ? null : trimmed;
        }

        /// <summary>What a preset called <paramref name="name"/> is shown as: the name trimmed, or
        /// "Untitled" when it has none.</summary>
        public static string DisplayName(string name) => CleanName(name) ?? UntitledName;
    }
}
