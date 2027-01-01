using Prisc.Drawing.Graphics;

namespace Prisc.Drawing.Effects
{
    /// <summary>One setting of an image's effect as a property the property bar can bind to. Effects
    /// are immutable, so there is no object with a settable property to bind to directly.</summary>
    internal sealed class EffectSettingSource : SimpleNotifyObject
    {
        private readonly DrawingCanvas _canvas;
        private readonly GraphicImage _image;
        private readonly string _effectId;
        private readonly EffectSetting _setting;
        private object _value;

        public EffectSettingSource(DrawingCanvas canvas, GraphicImage image, ImageEffect effect, EffectSetting setting)
        {
            _canvas = canvas;
            _image = image;
            _effectId = effect.Id;
            _setting = setting;
            _value = setting.Get(effect);
        }

        public object Value
        {
            get => _value;
            set
            {
                if (value == null || !Set(ref _value, value) || _image.FindEffect(_effectId) is not { } effect)
                    return;

                _image.ReplaceEffect(_setting.With(effect, value));
                _canvas.AddCommandToHistory(true);
            }
        }
    }
}
