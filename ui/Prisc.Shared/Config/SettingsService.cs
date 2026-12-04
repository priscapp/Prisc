using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Avalonia.Media;
using Microsoft.Extensions.Configuration;
using Prisc.Legacy;

namespace Prisc.Config
{
    /// <summary>
    /// Loads and saves <see cref="SettingsRoot"/> as JSON using the standard .NET configuration
    /// stack. <see cref="Load(string)"/> is a pure parse with no side effects: it returns a fully
    /// populated defaults instance when the file (or any section/value) is missing.
    /// <see cref="Load()"/> first copies the pre-rename settings file forward when this build has
    /// none yet (<see cref="LegacyClowd.MigrateSettingsFile"/>), and restores the backup
    /// <see cref="Save(SettingsRoot)"/> keeps when the file is unreadable. Persistence
    /// is explicit — nothing in the settings object graph saves itself; UI code calls
    /// <see cref="Save(SettingsRoot)"/> after a user-visible mutation.
    /// </summary>
    public static class SettingsService
    {
        /// <summary>Both paths (Microsoft.Extensions.Configuration in, System.Text.Json out) share
        /// one representation: enums by name, Color as "#AARRGGBB", a hotkey's GestureList as
        /// "Modifier+Key; Modifier+Key" (see <see cref="GestureList.ToSerializedString"/>).</summary>
        static SettingsService()
        {
            // the M.E.C binder converts string values via TypeDescriptor — register a converter
            // for the external Avalonia Color struct (GestureList carries its own
            // [TypeConverter] attribute).
            TypeDescriptor.AddAttributes(typeof(Color), new TypeConverterAttribute(typeof(ColorTypeConverter)));
        }

        public static string FilePath =>
#if DEBUG
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Prisc", "Prisc.DEBUG.Settings.json");
#else
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Prisc", "Prisc.Settings.json");
#endif

        /// <summary>
        /// Parses the settings file into a new <see cref="SettingsRoot"/>. Missing file, sections
        /// or values fall back to the compiled-in defaults, and defaults an older file was written
        /// with are brought forward where they no longer work (see
        /// <see cref="SettingsHotkey.MigrateDefaults"/>; nothing is written). Throws only when the file exists but
        /// cannot be parsed (malformed JSON / unconvertible value) and its backup cannot either —
        /// callers may then offer a reset.
        /// This overload reads <see cref="FilePath"/>, first copying the settings of a pre-rename install
        /// forward when there are none yet (<see cref="PrepareFile"/>; the Velopack update hook
        /// relies on it too), and restores the backup over an unreadable file
        /// (<see cref="LoadOrRecover"/>) — the only writes it ever makes.
        /// </summary>
        public static SettingsRoot Load() => Load(out _);

        /// <summary><see cref="Load()"/>; <paramref name="recoveredFrom"/> is non-null when the
        /// settings came from the backup (see <see cref="LoadOrRecover"/>), which the caller should
        /// report.</summary>
        public static SettingsRoot Load(out Exception recoveredFrom)
        {
            PrepareFile();
            return LoadOrRecover(FilePath, out recoveredFrom);
        }

        /// <summary>The last good settings file, kept beside <paramref name="path"/> by
        /// <see cref="Save(SettingsRoot, string)"/>.</summary>
        public static string BackupPathFor(string path) => path + ".bak";

        /// <summary>Where <see cref="LoadOrRecover"/> moves an unreadable settings file when it
        /// restores the backup — kept rather than deleted, since a hand edit with a typo reads the
        /// same as a torn write.</summary>
        public static string CorruptPathFor(string path) => path + ".corrupt";

        /// <summary>
        /// Copies the settings of a pre-rename install forward when this build has no settings yet,
        /// and returns whether any exist now (false: a first run). A backup without its main file
        /// counts as settings and blocks the copy-forward: that is a save cut off between the two
        /// renames of <see cref="File.Replace(string, string, string)"/>, which
        /// <see cref="LoadOrRecover"/> restores. Never throws.
        /// </summary>
        public static bool PrepareFile()
        {
            var path = FilePath;
            if (File.Exists(BackupPathFor(path)))
                return true;

            LegacyClowd.MigrateSettingsFile(path);
            return File.Exists(path);
        }

        /// <summary>
        /// <see cref="Load(string)"/>, falling back to the backup <see cref="Save(SettingsRoot, string)"/>
        /// keeps when <paramref name="path"/> cannot be read — typically a write torn by a power
        /// loss, which leaves the file zero-filled (NTFS commits the size before the data) — or is
        /// missing while the backup is not. The backup is then copied over the main file (the bad
        /// one moved to <see cref="CorruptPathFor"/>) and <paramref name="recoveredFrom"/> is the
        /// failure that forced it: settings changed since the backup are lost, which the caller
        /// should report. Throws the main file's error when the backup cannot be read either.
        /// </summary>
        public static SettingsRoot LoadOrRecover(string path, out Exception recoveredFrom)
        {
            recoveredFrom = null;
            var backupPath = BackupPathFor(path);

            Exception mainError;
            if (File.Exists(path))
            {
                try
                {
                    if (IsBlank(path))
                        throw new InvalidDataException($"The settings file '{path}' is empty or zero-filled.");
                    return Load(path);
                }
                catch (Exception ex) when (File.Exists(backupPath))
                {
                    mainError = ex;
                }
            }
            else if (File.Exists(backupPath))
            {
                mainError = new FileNotFoundException("The settings file is missing but its backup is not.", path);
            }
            else
            {
                // a first run: the defaults
                return Load(path);
            }

            SettingsRoot settings;
            try
            {
                if (IsBlank(backupPath))
                    throw new InvalidDataException($"The settings backup '{backupPath}' is empty or zero-filled.");
                settings = Load(backupPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("The settings backup could not be read either: " + ex);
                if (mainError is FileNotFoundException)
                    return Load(path); // nothing was lost that a reset would keep: the defaults
                ExceptionDispatchInfo.Capture(mainError).Throw();
                throw; // unreachable
            }

            try
            {
                RestoreFromBackup(path, backupPath);
            }
            catch (Exception ex)
            {
                // the settings are good in memory and the next save writes the main file; until
                // then this load simply repeats
                Debug.WriteLine("Could not restore the settings file from its backup: " + ex);
            }

            recoveredFrom = mainError;
            return settings;
        }

        /// <summary>A file with nothing but NULs and whitespace: what a torn write leaves. Checked
        /// explicitly because a zero-length file is not a parse error to every reader.</summary>
        private static bool IsBlank(string path)
        {
            var bytes = WithSharingVioRetry(() => File.ReadAllBytes(path));
            foreach (var b in bytes)
            {
                if (b != 0 && b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
                    return false;
            }
            return true;
        }

        /// <summary>Copies the backup's bytes over the main file, durably and without touching the
        /// backup: rotating it (as a save does) would make the unreadable file the backup.</summary>
        private static void RestoreFromBackup(string path, string backupPath)
        {
            var bytes = WithSharingVioRetry(() => File.ReadAllBytes(backupPath));
            var tempPath = path + "." + Path.GetRandomFileName() + ".~tmp";
            WithSharingVioRetry<object>(() =>
            {
                try
                {
                    WriteDurable(tempPath, bytes, FileMode.Create);
                    if (File.Exists(path))
                        File.Replace(tempPath, path, CorruptPathFor(path), ignoreMetadataErrors: true);
                    else
                        File.Move(tempPath, path, overwrite: true);
                }
                finally
                {
                    TryDelete(tempPath);
                }
                return null;
            });
        }

        public static SettingsRoot Load(string path) => Load(path, HotkeyGesture.CurrentPlatform);

        /// <summary><see cref="Load(string)"/> as it runs on <paramref name="platform"/>, whose
        /// default changes are carried into an older file (<see cref="SettingsHotkey.MigrateDefaults"/>),
        /// so each OS's can be tested on any one.</summary>
        public static SettingsRoot Load(string path, OSPlatform platform)
        {
            return WithSharingVioRetry(() =>
            {
                var config = new ConfigurationBuilder()
                             .AddJsonFile(path, optional: true)
                             .Build();

                var settings = config.Get<SettingsRoot>() ?? new SettingsRoot();

                // read from the file itself: the bound object always reports this build's version.
                // A file with no Hotkeys section got this OS's defaults from the binder already.
                var hotkeys = config.GetSection(nameof(SettingsRoot.Hotkeys));
                if (hotkeys.Exists())
                {
                    var writtenWith = hotkeys.GetValue(nameof(SettingsHotkey.DefaultsVersion), 0);
                    settings.Hotkeys.MigrateDefaults(writtenWith, platform);
                }

                // bound on its own so the setter's migration (dropping built-in ids) runs: files
                // from 17f73f7d stored the built-ins here, and the binder adds a file's list items
                // to the list the property already holds without going through the setter. The
                // key is literal: it is the file's, which the property's rename did not change.
                // A null (or empty) entry is skipped here: the binder reads it as an empty section
                // and would make it a default preset with a fresh id, past the setter's null filter.
                var presets = config.GetSection(nameof(SettingsRoot.Editor) + ":ImageSavePresets");
                if (presets.Exists())
                    settings.Editor.CustomImageSavePresets = presets.GetChildren()
                        .Where(entry => entry.GetChildren().Any())
                        .Select(entry => entry.Get<ImageSavePreset>())
                        .ToList();

                // a Copy default that names no preset is Maximum quality, which Copy falls back to
                // anyway: 17f73f7d kept the id of a preset deleted since, which would otherwise
                // stay in the file and keep the Saving group's Reset lit with nothing to reset
                var editor = settings.Editor;
                if (ImageSaveFormats.Find(editor.AllImageSavePresets(), editor.DefaultCopyPresetId) == null)
                    editor.DefaultCopyPresetId = ImageSavePreset.MaximumQualityId;

                Debug.WriteLine("Settings were loaded from " + path);
                return settings;
            });
        }

        /// <summary>Writes the settings as indented JSON, atomically and durably (flushed temp file
        /// swapped in), keeping the file it replaces as the backup <see cref="LoadOrRecover"/>
        /// falls back to.</summary>
        public static void Save(SettingsRoot settings) => Save(settings, FilePath);

        public static void Save(SettingsRoot settings, string path)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, CreateJsonOptions());

            // unique temp name: a fixed name races when two instances save concurrently
            var tempPath = path + "." + Path.GetRandomFileName() + ".~tmp";
            var backupPath = BackupPathFor(path);

            Directory.CreateDirectory(Path.GetDirectoryName(path));

            WithSharingVioRetry<object>(() =>
            {
                try
                {
                    // flushed to the disk before the swap: a rename is journaled, the data is not,
                    // so a power loss soon after an unflushed write leaves a zero-filled file under
                    // the new name (CLOWD-24 — a save at logoff, then power-off).
                    WriteDurable(tempPath, bytes, FileMode.Create);
                    try
                    {
                        // the replaced file becomes the backup only now that its successor is
                        // safely on disk, so the backup is always a complete earlier save
                        if (File.Exists(path))
                            File.Replace(tempPath, path, backupPath, ignoreMetadataErrors: true);
                        else
                            File.Move(tempPath, path, overwrite: true);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        // the swap is denied while another process (editor tab, file watcher, AV
                        // scan) holds the settings file open without delete sharing. Write in
                        // place instead — open handles normally share read/write — after making
                        // the new contents the backup, so a write torn here still leaves a
                        // complete copy of them.
                        try
                        {
                            File.Move(tempPath, backupPath, overwrite: true);
                        }
                        catch (Exception backupEx) when (backupEx is UnauthorizedAccessException or IOException)
                        {
                            Debug.WriteLine("Could not refresh the settings backup: " + backupEx);
                        }
                        WriteDurable(path, bytes, FileMode.OpenOrCreate);
                    }
                }
                finally
                {
                    TryDelete(tempPath);
                }

                return null;
            });
        }

        /// <summary>Writes <paramref name="bytes"/> and flushes them through the OS cache to the
        /// disk. <see cref="FileMode.OpenOrCreate"/> overwrites in place: the old contents stay
        /// until the new ones are written over them (then the tail is cut), rather than being
        /// truncated away first.</summary>
        private static void WriteDurable(string path, byte[] bytes, FileMode mode)
        {
            using var fs = new FileStream(path, mode, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
            fs.SetLength(bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // a leftover temp file is harmless: the next save uses a new name
            }
        }

        public static JsonSerializerOptions CreateJsonOptions()
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                // local settings file read back by this app — keep '+' etc. human-readable
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            options.Converters.Add(new JsonStringEnumConverter());
            options.Converters.Add(new ColorJsonConverter());
            options.Converters.Add(new GestureListJsonConverter());
            return options;
        }

        /// <summary>Simple retry loop for sharing violations (another process holding the settings
        /// file).</summary>
        private static T WithSharingVioRetry<T>(Func<T> func)
        {
            const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);
            const int ERROR_LOCK_VIOLATION = unchecked((int)0x80070021);

            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    return func();
                }
                catch (IOException ex) when ((ex.HResult == ERROR_SHARING_VIOLATION || ex.HResult == ERROR_LOCK_VIOLATION)
                                             && sw.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Thread.Sleep(50);
                }
            }
        }

        /// <summary>Color ↔ "#AARRGGBB" for the M.E.C binder (load path).</summary>
        private sealed class ColorTypeConverter : TypeConverter
        {
            public override bool CanConvertFrom(ITypeDescriptorContext context, Type sourceType) =>
                sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

            public override object ConvertFrom(ITypeDescriptorContext context, CultureInfo culture, object value) =>
                value is string s ? Color.Parse(s) : base.ConvertFrom(context, culture, value);
        }

        /// <summary>GestureList ↔ "Control+Shift+S; Alt+F1" for System.Text.Json (save path; the
        /// load path uses the [TypeConverter] on GestureList). Always one JSON string, never an
        /// array, and an empty list is written as "None" rather than "" or null — see GestureList
        /// for what the configuration binder does with the alternatives.</summary>
        private sealed class GestureListJsonConverter : JsonConverter<GestureList>
        {
            public override bool HandleNull => true;

            public override GestureList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                GestureList.Parse(reader.GetString());

            public override void Write(Utf8JsonWriter writer, GestureList value, JsonSerializerOptions options) =>
                writer.WriteStringValue((value ?? GestureList.Empty).ToSerializedString());
        }
    }
}
