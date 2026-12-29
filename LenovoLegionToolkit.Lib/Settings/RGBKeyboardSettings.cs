using System.Collections.Generic;

namespace LenovoLegionToolkit.Lib.Settings;

public class RGBKeyboardSettings() : AbstractSettings<RGBKeyboardSettings.RGBKeyboardSettingsStore>("rgb_keyboard.json")
{
    public class RGBKeyboardSettingsStore
    {
        public RGBKeyboardBacklightState State { get; set; }
    }

    protected override RGBKeyboardSettingsStore Default => new()
    {
        // Curated out-of-the-box themes: 3 static + 1 breathing, full brightness, preset One active.
        State = new(RGBKeyboardBacklightPreset.One, new Dictionary<RGBKeyboardBacklightPreset, RGBKeyboardBacklightBacklightPresetDescription> {
            // Aurora - cool flowing gradient across the four zones.
            { RGBKeyboardBacklightPreset.One, new(RGBKeyboardBacklightEffect.Static, RGBKeyboardBacklightSpeed.Slowest, RGBKeyboardBacklightBrightness.High, RGBColor.Blue, RGBColor.Teal, RGBColor.Purple, RGBColor.Pink) },
            // Sunset - warm gradient.
            { RGBKeyboardBacklightPreset.Two, new(RGBKeyboardBacklightEffect.Static, RGBKeyboardBacklightSpeed.Slowest, RGBKeyboardBacklightBrightness.High, RGBColor.Red, RGBColor.Orange, RGBColor.Amber, RGBColor.Yellow) },
            // Ice - clean solid cyan.
            { RGBKeyboardBacklightPreset.Three, new(RGBKeyboardBacklightEffect.Static, RGBKeyboardBacklightSpeed.Slowest, RGBKeyboardBacklightBrightness.High, RGBColor.Cyan, RGBColor.Cyan, RGBColor.Cyan, RGBColor.Cyan) },
            // Breathing cyan - calm pulse.
            { RGBKeyboardBacklightPreset.Four, new(RGBKeyboardBacklightEffect.Breath, RGBKeyboardBacklightSpeed.Slow, RGBKeyboardBacklightBrightness.High, RGBColor.Cyan, RGBColor.Cyan, RGBColor.Cyan, RGBColor.Cyan) },
        }),
    };
}
