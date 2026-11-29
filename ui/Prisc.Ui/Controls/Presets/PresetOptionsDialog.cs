using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Prisc.Config.Presets;
using Prisc.UI.Helpers;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// The shell both editors' options dialogs are built on (the video editor's render options,
    /// the image editor's save options), around a <see cref="PresetOptionsLayout"/>: the "Save to"
    /// path and its Browse, "Save these settings as a new preset" with its name, and one accept
    /// pipeline, so the two dialogs check a preset name, a path and an overwrite the same way. The
    /// editor supplies its fields, the rules of its path, and the result it closes with, through
    /// the virtual hooks (all no-ops here, so this is a valid XAML root).
    /// </summary>
    /// <remarks>
    /// Accept, guarded against re-entry (Enter can arrive again while a prompt is up):
    /// <list type="number">
    /// <item><see cref="ValidateFieldsAsync"/>;</item>
    /// <item>with "save as a new preset" ticked: a name is required, a built-in's is refused, and a
    /// custom preset's asks whether to replace it (<see cref="CheckPresetName"/>);</item>
    /// <item><see cref="ResolveTypedPath"/>, whose problem is said in a notice;</item>
    /// <item>the folder must exist;</item>
    /// <item>an existing file is confirmed, unless it is <see cref="NoPromptPath"/> (the session's
    /// own file) or the file the picker has just confirmed itself;</item>
    /// <item><see cref="BuildResultAsync"/>, which the dialog closes with.</item>
    /// </list>
    /// </remarks>
    public class PresetOptionsDialog : Window
    {
        private PresetOptionsLayout _layout;
        private bool _accepting;

        // what Close() was handed. ShowDialog carries its own result, a standalone Show() does not,
        // so the ownerless branch of ShowCoreAsync reads the answer back from here instead of
        // taking every close for a cancel.
        private object _result;

        // the file the save picker confirmed replacing (ShowOverwritePrompt), and the exact text it
        // put in the box. TextChanged is dispatcher-posted in Avalonia, so a flag cannot tell the
        // shell's own write from an edit; Accept trusts the confirmation only while the box still
        // holds that text.
        private string _pickerConfirmedPath;
        private string _pickerConfirmedText;

        protected override Type StyleKeyOverride => typeof(Window);

        public PresetOptionsDialog()
        {
            Icon = AppStyles.AppIcon;

            // Cmd+W is the macOS close gesture — cancels, same as the Cancel button (issue #73)
            MacWindowShortcuts.AddCloseShortcut(this, () => Close(null));
        }

        /// <summary>The session's current destination: saving over it again needs no prompt.</summary>
        protected string NoPromptPath { get; set; }

        /// <summary>The title of the notice a path that cannot be used gets.</summary>
        protected string NoticeTitle { get; set; } = "Can't save there";

        /// <summary>The folder a bare file name in "Save to" means, and the picker's fallback.</summary>
        protected string DefaultDirectory { get; set; }

        /// <summary>The layout, once <see cref="AttachLayout"/> has run.</summary>
        protected PresetOptionsLayout Layout => _layout;

        /// <summary>Wires the layout's shared rows to this shell: Browse, the primary and Cancel
        /// buttons, and the preset name box that shows while its check box is ticked.</summary>
        protected void AttachLayout(PresetOptionsLayout layout)
        {
            ArgumentNullException.ThrowIfNull(layout);
            _layout = layout;

            layout.PresetNameBox.IsVisible = layout.SavePresetCheck.IsChecked == true;
            layout.SavePresetCheck.IsCheckedChanged += (_, _) =>
            {
                layout.PresetNameBox.IsVisible = layout.SavePresetCheck.IsChecked == true;
                if (layout.PresetNameBox.IsVisible)
                    layout.PresetNameBox.Focus();
            };

            layout.BrowseButton.Click += (_, _) => _ = BrowseAsync();
            layout.PrimaryButton.Click += (_, _) => _ = AcceptAsync();
            layout.CancelButton.Click += (_, _) => Close(null);
        }

        /// <summary>
        /// Shows <paramref name="dialog"/> over <paramref name="owner"/> and returns what it closed
        /// with, or null when the user backed out. Without a visible owner to be modal over (the dev
        /// harness can run without a main window) it is shown standalone and resolves when it closes.
        /// </summary>
        protected static async Task<TResult> ShowCoreAsync<TResult>(PresetOptionsDialog dialog, Window owner) where TResult : class
        {
            ArgumentNullException.ThrowIfNull(dialog);

            if (owner is { IsVisible: true })
                return await dialog.ShowDialog<TResult>(owner);

            var closed = new TaskCompletionSource<TResult>();
            dialog.Closed += (_, _) => closed.TrySetResult(dialog._result as TResult);
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Show();
            return await closed.Task;
        }

        // ---- the hooks ----------------------------------------------------------------------------

        /// <summary>Checks the editor's own fields; false (after saying why) keeps the dialog open.</summary>
        protected virtual Task<bool> ValidateFieldsAsync() => Task.FromResult(true);

        /// <summary>The full path the "Save to" box names, or null with the reason.</summary>
        protected virtual string ResolveTypedPath(out string problem)
        {
            problem = null;
            return null;
        }

        /// <summary>The save picker's options for Browse. The shell adds the overwrite prompt, the
        /// suggested name and the start folder when they are not set.</summary>
        protected virtual FilePickerSaveOptions CreateBrowseOptions(string currentPath) => new();

        /// <summary>What the picked file becomes in the "Save to" box (the editor's extension
        /// rules), and what the editor's fields follow from it (a picked extension switching the
        /// format). The picked path itself by default.</summary>
        protected virtual string OnBrowsed(string pickedPath) => pickedPath;

        /// <summary>The result the dialog closes with once everything has checked out;
        /// <paramref name="presetName"/> is the cleaned "new preset" name, or null.</summary>
        protected virtual Task<object> BuildResultAsync(string presetName, string path) => Task.FromResult<object>(null);

        /// <summary>Whether a "new preset" name is taken, by the editor's preset kind
        /// (<see cref="CustomPresets.CheckName{T}"/>); <paramref name="clashingName"/> is the name as
        /// the other preset has it.</summary>
        protected virtual CustomPresets.NameClash CheckPresetName(string name, out string clashingName)
        {
            clashingName = null;
            return CustomPresets.NameClash.None;
        }

        // ---- browse and accept ------------------------------------------------------------------

        private async Task BrowseAsync()
        {
            var current = ResolveTypedPath(out _);
            var options = CreateBrowseOptions(current) ?? new FilePickerSaveOptions();
            options.ShowOverwritePrompt = true;
            if (String.IsNullOrEmpty(options.SuggestedFileName) && !String.IsNullOrEmpty(current))
                options.SuggestedFileName = Path.GetFileName(current);

            if (options.SuggestedStartLocation == null)
            {
                var directory = String.IsNullOrEmpty(current) ? DefaultDirectory : Path.GetDirectoryName(current);
                if (!String.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    directory = DefaultDirectory;
                if (!String.IsNullOrEmpty(directory) && Directory.Exists(directory))
                    options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(directory);
            }

            var picked = await StorageProvider.SaveFilePickerAsync(options);
            var path = picked?.TryGetLocalPath();
            if (String.IsNullOrEmpty(path))
                return;

            var shown = OnBrowsed(path) ?? path;
            _layout.PathBox.Text = shown;
            // the picker asked about the file it returned; a name the editor then renamed (another
            // extension), or any later edit of the box, is a different file, which Accept still asks about
            _pickerConfirmedPath = path;
            _pickerConfirmedText = shown;
        }

        private async Task AcceptAsync()
        {
            if (_accepting || _layout == null)
                return;

            try
            {
                _accepting = true;
                await AcceptCoreAsync();
            }
            finally
            {
                _accepting = false;
            }
        }

        private async Task AcceptCoreAsync()
        {
            if (!await ValidateFieldsAsync())
                return;

            string presetName = null;
            if (_layout.SavePresetCheck.IsChecked == true)
            {
                presetName = CustomPresets.CleanName(_layout.PresetNameBox.Text);
                if (presetName == null)
                {
                    await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                        $"Give the preset a name, or untick \"{_layout.SavePresetText}\".",
                        "The preset needs a name");
                    _layout.PresetNameBox.Focus();
                    return;
                }

                switch (CheckPresetName(presetName, out var clashingName))
                {
                    case CustomPresets.NameClash.BuiltIn:
                        await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                            $"\"{clashingName ?? presetName}\" is one of the built-in presets, which can't be replaced. Choose another name.",
                            "That name belongs to a built-in preset.");
                        _layout.PresetNameBox.Focus();
                        return;

                    case CustomPresets.NameClash.Custom:
                        if (!await NiceDialog.ShowYesNoPromptAsync(this, NiceDialogIcon.Warning,
                                $"You already have a preset named \"{clashingName ?? presetName}\". Replace it with these settings?",
                                $"Replace the preset '{clashingName ?? presetName}'?"))
                        {
                            _layout.PresetNameBox.Focus();
                            return;
                        }
                        break;
                }
            }

            var path = ResolveTypedPath(out var problem);
            if (path == null)
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning, problem, NoticeTitle);
                _layout.PathBox.Focus();
                return;
            }

            var directory = Path.GetDirectoryName(path);
            if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                await NiceDialog.ShowNoticeAsync(this, NiceDialogIcon.Warning,
                    "This folder doesn't exist:" + Environment.NewLine + directory, NoticeTitle);
                _layout.PathBox.Focus();
                return;
            }

            // the session's own file is the one Save overwrites anyway, and the picker has asked
            // about the file it returned; a typed name has not been asked about
            if (File.Exists(path)
                && !SaveDestinations.PathsEqual(path, NoPromptPath)
                && !(SaveDestinations.PathsEqual(path, _pickerConfirmedPath) && _layout.PathBox.Text == _pickerConfirmedText)
                && !await NiceDialog.ShowYesNoPromptAsync(this, NiceDialogIcon.Warning,
                    Path.GetFileName(path) + " already exists in this folder. Replace it?",
                    "Replace the existing file?"))
                return;

            var result = await BuildResultAsync(presetName, path);
            if (result == null)
                return;

            _result = result;
            Close(result);
        }
    }
}
