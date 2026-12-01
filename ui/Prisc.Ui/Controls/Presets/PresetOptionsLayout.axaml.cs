using Avalonia;
using Avalonia.Controls;

namespace Prisc.UI.Controls.Presets
{
    /// <summary>
    /// The layout both options dialogs share (see <see cref="PresetOptionsDialog"/>): the editor's
    /// <see cref="Fields"/>, the "Save to" row, the editor's <see cref="AfterFields"/>, the
    /// "save as a new preset" row, and the meta line with the primary and Cancel buttons. The
    /// dialog wires the shared rows (<see cref="PresetOptionsDialog.AttachLayout"/>); the editor
    /// fills the rest.
    /// </summary>
    public partial class PresetOptionsLayout : UserControl
    {
        public static readonly StyledProperty<object> FieldsProperty =
            AvaloniaProperty.Register<PresetOptionsLayout, object>(nameof(Fields));

        public static readonly StyledProperty<object> AfterFieldsProperty =
            AvaloniaProperty.Register<PresetOptionsLayout, object>(nameof(AfterFields));

        public static readonly StyledProperty<string> PrimaryTextProperty =
            AvaloniaProperty.Register<PresetOptionsLayout, string>(nameof(PrimaryText), "OK");

        public static readonly StyledProperty<string> PathTipProperty =
            AvaloniaProperty.Register<PresetOptionsLayout, string>(nameof(PathTip));

        public static readonly StyledProperty<string> SavePresetTextProperty =
            AvaloniaProperty.Register<PresetOptionsLayout, string>(nameof(SavePresetText), "Save these settings as a new preset");

        public PresetOptionsLayout()
        {
            InitializeComponent();
            primaryButton.Content = PrimaryText;
            savePresetCheck.Content = SavePresetText;
        }

        /// <summary>The editor's own rows, above "Save to".</summary>
        public object Fields
        {
            get => GetValue(FieldsProperty);
            set => SetValue(FieldsProperty, value);
        }

        /// <summary>The editor's rows between "Save to" and the preset row (the video dialog's
        /// "After render"); none by default.</summary>
        public object AfterFields
        {
            get => GetValue(AfterFieldsProperty);
            set => SetValue(AfterFieldsProperty, value);
        }

        /// <summary>The primary button's label ("Render", "Save").</summary>
        public string PrimaryText
        {
            get => GetValue(PrimaryTextProperty);
            set => SetValue(PrimaryTextProperty, value);
        }

        /// <summary>The "Save to" box's tooltip.</summary>
        public string PathTip
        {
            get => GetValue(PathTipProperty);
            set => SetValue(PathTipProperty, value);
        }

        /// <summary>The "save as a new preset" check box's label.</summary>
        public string SavePresetText
        {
            get => GetValue(SavePresetTextProperty);
            set => SetValue(SavePresetTextProperty, value);
        }

        public TextBox PathBox => pathBox;
        public Button BrowseButton => browseButton;
        public CheckBox SavePresetCheck => savePresetCheck;
        public TextBox PresetNameBox => presetNameBox;
        public TextBlock MetaText => metaText;
        public Button PrimaryButton => primaryButton;
        public Button CancelButton => cancelButton;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            // before InitializeComponent has run (a XAML attribute is applied after it, but the
            // defaults are not raised) the named parts do not exist yet
            if (primaryButton == null)
                return;

            if (change.Property == FieldsProperty)
                fieldsHost.Content = change.NewValue;
            else if (change.Property == AfterFieldsProperty)
                afterFieldsHost.Content = change.NewValue;
            else if (change.Property == PrimaryTextProperty)
                primaryButton.Content = change.NewValue;
            else if (change.Property == PathTipProperty)
                ToolTip.SetTip(pathBox, change.NewValue);
            else if (change.Property == SavePresetTextProperty)
                savePresetCheck.Content = change.NewValue;
        }
    }
}
