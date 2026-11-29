using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Prisc.Config;
using Prisc.UI.Dialogs;
using Prisc.UI.Dialogs.ColorPicker;

namespace Prisc.UI.Helpers
{
    public enum NiceDialogIcon
    {
        None = 0,
        Information = ushort.MaxValue - 2, // TD_INFORMATION_ICON
        Warning = ushort.MaxValue, // TD_WARNING_ICON
        Error = ushort.MaxValue - 1, // TD_ERROR_ICON
        Shield = ushort.MaxValue - 3, // TD_SHIELD_ICON
        ShieldBlueBar = ushort.MaxValue - 4,
        ShieldGrayBar = ushort.MaxValue - 8,
        ShieldWarningYellowBar = ushort.MaxValue - 5,
        ShieldErrorRedBar = ushort.MaxValue - 6,
        ShieldSuccessGreenBar = ushort.MaxValue - 7,
    }

    /// <summary>
    /// Cross-platform replacement for the WPF/WinForms dialog helpers. All prompts are backed by
    /// a single <see cref="MessageDialog"/> window, the font prompt by <see cref="FontDialog"/>,
    /// color prompts by the ColorPicker dialogs, and file pickers by Avalonia's StorageProvider
    /// (decision table #49).
    /// <para>
    /// Every one is something the user just asked for, so each comes up in front with the keyboard
    /// (<see cref="WindowNativeExtensions.ForceForeground"/>) even when what asked was a global hotkey
    /// or a capture finishing in another process — neither of which leaves this process the right to
    /// take the foreground, and a dialog that only flashes in the taskbar reads as nothing happening.
    /// </para>
    /// <para>
    /// A window dialog is owned by the caller's window when it has one and is otherwise a top level of
    /// its own. A native file picker cannot be: it needs an owner's StorageProvider, so without a
    /// caller's window it gets a <see cref="TransparentDialogHost"/> for the duration.
    /// </para>
    /// </summary>
    public static class NiceDialog
    {
        public static Task ShowNoticeAsync(Visual parent, NiceDialogIcon icon, string content, string mainInstruction = null)
        {
            return ShowDialogAsync(parent, icon, content, mainInstruction ?? icon.ToString());
        }

        public static Task<bool> ShowPromptAsync(Visual parent, NiceDialogIcon icon, string content, string mainInstruction, string promptTxt)
        {
            return ShowDialogAsync(parent, icon, content, mainInstruction, promptTxt, "Close");
        }

        public static Task<bool> ShowYesNoPromptAsync(Visual parent, NiceDialogIcon icon, string content, string mainInstruction = null)
        {
            return ShowDialogAsync(parent, icon, content, mainInstruction ?? icon.ToString(), "Yes", "No");
        }

        public static async Task<bool> ShowDialogAsync(
            Visual parent,
            NiceDialogIcon icon,
            string content,
            string mainInstruction = null,
            string trueTxt = "OK",
            string falseTxt = null,
            NiceDialogIcon footerIcon = NiceDialogIcon.None,
            string footerTxt = null)
        {
            var dialog = new MessageDialog(icon, content, mainInstruction, trueTxt, falseTxt, footerIcon, footerTxt);
            var result = await ShowWindowAsync(dialog, TryGetWindowFromVisual(parent), () => dialog.Result);
            return result == true;
        }

        /// <summary>
        /// A yes/no prompt carrying a verification checkbox (the "don't ask again" opt-out). The
        /// returned <c>Verified</c> is the state of that checkbox when the dialog closed; it is
        /// up to the caller to decide whether a cancel should still honour it.
        /// </summary>
        public static async Task<VerifiableResult> ShowVerifiableDialogAsync(
            Visual parent,
            NiceDialogIcon icon,
            string content,
            string mainInstruction,
            string trueTxt,
            string falseTxt,
            string verificationTxt)
        {
            var dialog = new MessageDialog(icon, content, mainInstruction, trueTxt, falseTxt, verificationTxt: verificationTxt);
            var result = await ShowWindowAsync(dialog, TryGetWindowFromVisual(parent), () => dialog.Result);
            return new VerifiableResult(result == true, dialog.IsVerificationChecked);
        }

        /// <summary>The outcome of a prompt that carried a verification checkbox.</summary>
        public readonly record struct VerifiableResult(bool Result, bool Verified);

        /// <summary>
        /// A prompt with two ways to say yes and one to back out: the affirmative button (which is
        /// the default-focused one, so it should be the safer of the two), an alternate beside it,
        /// and a cancel. Escape and Cmd+W resolve to <see cref="MessageDialogChoice.Cancel"/>.
        /// </summary>
        public static async Task<MessageDialogChoice> ShowThreeWayPromptAsync(
            Visual parent, NiceDialogIcon icon, string content, string mainInstruction,
            string primaryTxt, string alternateTxt, string cancelTxt = "Cancel")
        {
            var dialog = new MessageDialog(icon, content, mainInstruction, primaryTxt, cancelTxt, altTxt: alternateTxt);
            await ShowWindowAsync(dialog, TryGetWindowFromVisual(parent), () => dialog.Result);
            return dialog.Choice;
        }

        public static async Task<Color> ShowColorPromptAsync(Visual parent, Color initial)
        {
            var dialog = new ColorDialog(initial, true);
            ComeForwardWhenOpened(dialog);
            var result = await dialog.ShowAsync(TryGetWindowFromVisual(parent));

            if (result == true)
                return dialog.SelectedColor;

            return initial;
        }

        public static void ShowColorViewer(Color? initial = null)
        {
            var dialog = new ColorDialog(initial, false);
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ComeForwardWhenOpened(dialog);
            dialog.Show();
            dialog.Activate();
        }

        public static async Task<SelectedFont> ShowFontDialogAsync(Visual parent, string family, double size, FontStyle style, FontWeight weight)
        {
            var dialog = new FontDialog(family, size, style, weight);
            var result = await ShowWindowAsync(dialog, TryGetWindowFromVisual(parent), () => dialog.SelectedFont != null);
            return result == true ? dialog.SelectedFont : null;
        }

        /// <summary>Picks a font face alone (no size or style); null when cancelled.</summary>
        public static async Task<string> ShowFontFamilyDialogAsync(Visual parent, string family)
        {
            var dialog = new FontDialog(family, familyOnly: true);
            var result = await ShowWindowAsync(dialog, TryGetWindowFromVisual(parent), () => dialog.SelectedFont != null);
            return result == true ? dialog.SelectedFont.TextFontFamilyName : null;
        }

        public class SelectedFont
        {
            public string TextFontFamilyName { get; init; }
            public double TextFontSize { get; init; }
            public FontStyle TextFontStyle { get; init; }
            public FontWeight TextFontWeight { get; init; }
        }

        public static async Task<string[]> ShowSelectFilesDialog(Visual parent, string title = null, string initialDirectory = null,
                                                                 bool multiSelect = false, FilePickerFileType[] filter = null,
                                                                 string suggestedFileName = null)
        {
            using var storage = GetOrCreateWindowStorage(parent);
            var provider = storage.Provider;

            var options = new FilePickerOpenOptions { AllowMultiple = multiSelect };

            if (!String.IsNullOrWhiteSpace(title))
                options.Title = title;

            // pre-fills the name box — how the "locate a moved file" prompt says which file it is
            // after (the shell still lets the user pick anything).
            if (!String.IsNullOrWhiteSpace(suggestedFileName))
                options.SuggestedFileName = suggestedFileName;

            if (filter != null)
                options.FileTypeFilter = filter;

            if (!String.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                options.SuggestedStartLocation = await provider.TryGetFolderFromPathAsync(initialDirectory);

            var picked = await provider.OpenFilePickerAsync(options);
            var paths = picked?.Select(f => f.TryGetLocalPath()).Where(p => !String.IsNullOrEmpty(p)).ToArray();

            if (paths != null && paths.Length > 0)
                return paths;

            return null;
        }

        /// <summary>Where a save dialog said to save, and as which preset.</summary>
        public sealed record SaveImageChoice(string Path, ImageSavePreset Preset);

        /// <summary>
        /// The image editor's save dialog: one file type per save preset ("Maximum quality (PNG)"),
        /// opening on <paramref name="preselected"/> in <paramref name="directory"/> with
        /// <paramref name="fileName"/> (no extension) filled in. The type the user leaves picked is
        /// the preset; where the platform cannot say which that was (<see cref="SaveFilePickerResult.SelectedFileType"/>
        /// is null), it is inferred from the extension the file ended up with. Either way the
        /// returned path carries the preset's extension: a name typed with another one is renamed
        /// (and a file already there under the new name is confirmed, the OS having only asked about
        /// the name it saw). Writes nothing; null when cancelled.
        /// </summary>
        public static async Task<SaveImageChoice> ShowSaveImagePresetDialog(Visual parent, IReadOnlyList<ImageSavePreset> presets,
            ImageSavePreset preselected, string directory, string fileName)
        {
            if (presets == null || presets.Count == 0)
                throw new ArgumentException("There is no save preset to save with.", nameof(presets));

            using var storage = GetOrCreateWindowStorage(parent);
            var provider = storage.Provider;

            if (String.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                directory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

            var types = presets.Select(p => new FilePickerFileType(p.DisplayName)
            {
                Patterns = ImageSaveFormats.Extensions(p.Format).Select(e => "*." + e).ToArray(),
                MimeTypes = new[] { ImageSaveFormats.MimeType(p.Format) },
                AppleUniformTypeIdentifiers = new[] { ImageSaveFormats.AppleUniformTypeIdentifier(p.Format) },
            }).ToList();

            var offeredIndex = IndexOfPreset(presets, preselected);
            var offered = offeredIndex >= 0 ? presets[offeredIndex] : presets[0];
            var offeredType = types[Math.Max(0, offeredIndex)];

            var options = new FilePickerSaveOptions
            {
                Title = "Save Image",
                SuggestedFileName = fileName,
                DefaultExtension = ImageSaveFormats.Extension(offered.Format),
                ShowOverwritePrompt = true,
                FileTypeChoices = types,
                SuggestedFileType = offeredType,
            };

            if (Directory.Exists(directory))
                options.SuggestedStartLocation = await provider.TryGetFolderFromPathAsync(directory);

            var result = await provider.SaveFilePickerWithResultAsync(options);
            var file = result.File?.TryGetLocalPath();
            if (String.IsNullOrEmpty(file))
                return null; // canceled

            ImageSavePreset preset = null;
            if (result.SelectedFileType is { } selected)
            {
                var index = types.IndexOf(selected);
                if (index < 0)
                    index = types.FindIndex(t => t.Name == selected.Name);
                if (index >= 0)
                    preset = presets[index];
            }

            preset ??= ImageSaveFormats.InferFromSavedPath(presets, file, offered);

            var path = ImageSaveFormats.WithExtension(file, preset.Format);
            if (!String.Equals(path, file, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                && !await ShowYesNoPromptAsync(parent, NiceDialogIcon.Warning,
                    $"{Path.GetFileName(path)} already exists. Do you want to replace it?", "Confirm Save As"))
                return null;

            return new SaveImageChoice(path, preset);
        }

        private static int IndexOfPreset(IReadOnlyList<ImageSavePreset> presets, ImageSavePreset preset)
        {
            if (preset == null)
                return -1;

            for (int i = 0; i < presets.Count; i++)
            {
                if (ReferenceEquals(presets[i], preset))
                    return i;
            }

            for (int i = 0; i < presets.Count; i++)
            {
                if (presets[i]?.Id == preset.Id)
                    return i;
            }

            return -1;
        }

        /// <summary>The visible window <paramref name="parent"/> is in, or null: a window dialog without
        /// one is simply its own top level.</summary>
        private static Window TryGetWindowFromVisual(Visual parent) =>
            parent != null && TopLevel.GetTopLevel(parent) is Window window && window.IsVisible ? window : null;

        /// <summary>
        /// The owner a native file picker opens over, brought to the front first (the picker opens
        /// activated only over a foreground owner): the caller's window, or failing that a
        /// <see cref="TransparentDialogHost"/>, which takes the foreground itself and is closed when
        /// the returned value is disposed.
        /// </summary>
        private static WindowStorage GetOrCreateWindowStorage(Visual parent)
        {
            if (TryGetWindowFromVisual(parent) is { } window)
            {
                WindowNativeExtensions.ForceForeground(window);
                return new WindowStorage(window.StorageProvider, null);
            }

            var host = new TransparentDialogHost();
            host.Show();
            return new WindowStorage(host.StorageProvider, host);
        }

        /// <summary>A picker's storage provider, and the host window to close once the picker is done
        /// (null when the caller's own window owns it).</summary>
        private sealed class WindowStorage : IDisposable
        {
            private readonly Window _host;

            public WindowStorage(IStorageProvider provider, Window host)
            {
                Provider = provider;
                _host = host;
            }

            public IStorageProvider Provider { get; }

            public void Dispose() => _host?.Close();
        }

        /// <summary>Takes the foreground for <paramref name="dialog"/> once it has a handle. A no-op
        /// when it already has it, and a plain SetForegroundWindow when another Prisc window is in
        /// front; keys are only injected when another app is.</summary>
        private static void ComeForwardWhenOpened(Window dialog)
        {
            void OnOpened(object sender, EventArgs e)
            {
                dialog.Opened -= OnOpened;
                WindowNativeExtensions.ForceForeground(dialog);
            }

            dialog.Opened += OnOpened;
        }

        private static Task<bool?> ShowWindowAsync(Window dialog, Window owner, Func<bool?> resultFn)
        {
            ComeForwardWhenOpened(dialog);

            if (owner != null)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                return dialog.ShowDialog<bool?>(owner);
            }

            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var tcs = new TaskCompletionSource<bool?>();
            dialog.Closed += (_, _) => tcs.TrySetResult(resultFn());
            dialog.Show();
            dialog.Activate();
            return tcs.Task;
        }
    }
}
